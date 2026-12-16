using Picer.Core.People;
using Picer.Core.Data;
using Picer.Core.Vision;
using System.Net;
using System.Net.Http.Json;

namespace Picer.Tests;

public sealed class TrainingJobStateMachineTests
{
    [Theory]
    [InlineData("queued", "running")]
    [InlineData("running", "recoverable")]
    [InlineData("recoverable", "queued")]
    [InlineData("recoverable", "canceled")]
    [InlineData("running", "completed")]
    public void AllowsRecoveryAndTerminalTransitions(string from, string to) =>
        Assert.True(TrainingJobStateMachine.CanTransition(from, to));

    [Theory]
    [InlineData("completed", "running")]
    [InlineData("canceled", "completed")]
    [InlineData("failed", "completed")]
    public void RejectsInvalidTransitions(string from, string to) =>
        Assert.False(TrainingJobStateMachine.CanTransition(from, to));

    [Fact]
    public void ValidateProducesAuditableTransition()
    {
        var transition = TrainingJobStateMachine.Validate("job-1", "running", "recoverable");
        Assert.Equal("job-1", transition.JobId);
        Assert.Equal("running", transition.From);
        Assert.Equal("recoverable", transition.To);
        Assert.True(transition.OccurredUtc.Kind is DateTimeKind.Utc or DateTimeKind.Local);
    }

    [Fact]
    public async Task RecoveryKeepsOriginalJobAcrossHttpFailureAndSkipsAnotherEndpoint()
    {
        var root = Path.Combine(Path.GetTempPath(), "training-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var database = new PicerDatabase(Path.Combine(root, "training.db"));
            var repository = new VisionAnalysisRepository(database);
            repository.UpsertTrainingJob("original", "https://fixture.invalid", "running", "evaluating", 60);
            repository.UpsertTrainingJob("unrelated", "https://else.invalid", "queued", "queued", 0);
            var attempts = 0;
            var recovery = new TrainingJobRecoveryService(repository, () =>
                new FaceTrainingSubmissionService(new HttpClient(new Stub(request =>
                {
                    Assert.Equal("/api/face-training/jobs/original", request.RequestUri!.AbsolutePath);
                    if (++attempts == 1) return new(HttpStatusCode.ServiceUnavailable);
                    Assert.Contains(repository.GetActiveTrainingJobs(), job => job.JobId == "original" &&
                        job.Status == "recoverable" && job.Progress == 60);
                    return new(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new TrainingSubmissionResult("original", "completed", "artifact", null))
                    };
                })) { BaseAddress = new Uri("https://fixture.invalid/") }), "https://fixture.invalid");
            var job = Assert.Single(await recovery.ResumeAsync());
            await job.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(2, attempts);
            Assert.Equal("unrelated", Assert.Single(repository.GetActiveTrainingJobs()).JobId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(response(request));
    }
}
