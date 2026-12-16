using Picer.Core.Vision;

namespace Picer.Core.People;

/// <summary>Resumes monitoring of remote jobs that survived an application restart.</summary>
public sealed class TrainingJobRecoveryService(VisionAnalysisRepository repository,
    Func<FaceTrainingSubmissionService>? clientFactory = null, string? configuredEndpoint = null)
{
    public Task<IReadOnlyList<Task>> ResumeAsync(CancellationToken cancellationToken = default)
    {
        using var read = repository.Database.OpenIndependentConnection();
        var jobs = new VisionAnalysisRepository(read).GetActiveTrainingJobs()
            .Where(job => clientFactory is null || string.Equals(job.Endpoint.TrimEnd('/'),
                configuredEndpoint?.TrimEnd('/'), StringComparison.Ordinal));
        var tasks = jobs.Select(job => MonitorAsync(job, cancellationToken)).ToArray();
        return Task.FromResult<IReadOnlyList<Task>>(tasks);
    }

    private async Task MonitorAsync((string JobId, string Endpoint, string Status, string Stage, int Progress, string? ArtifactId) job, CancellationToken token)
    {
        try
        {
            using var client = clientFactory?.Invoke() ?? new FaceTrainingSubmissionService(job.Endpoint, Environment.GetEnvironmentVariable("PICER_MODEL_SERVER_API_KEY") ?? "");
            var monitor = new TrainingJobMonitor(client);
            var progress = job.Progress;
            var artifact = job.ArtifactId;
            await monitor.WaitAsync(job.JobId, cancellationToken: token, initialStatus: job.Status,
                onStatus: (result, cancellation) =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (result.Status != "recoverable") progress = result.Status == "completed" ? 100 : Math.Max(progress, result.Progress);
                    artifact = result.ArtifactId ?? artifact;
                    using var connection = repository.Database.OpenIndependentConnection();
                    new VisionAnalysisRepository(connection).UpsertTrainingJob(job.JobId, job.Endpoint, result.Status,
                        result.Stage ?? result.Status, progress, artifact, result.Error);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Picer.Core.Logging.AppLogger.Warn($"Training job monitoring deferred; errorType={exception.GetType().Name}");
        }
    }
}
