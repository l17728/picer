using System.IO;
using System.Net.Http;
using System.Text.Json;
using Picer.App;
using Picer.Core.Data;

namespace Picer.E2E;

public sealed class RemoteMirrorReconciliationTests
{
    [Fact]
    public void StartupDiscoversClaimedJournalAndUnappliedReceipt()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-startup-journal-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "index.db");
        try
        {
            string operationId;
            using (var original = new PicerDatabase(path))
            {
                original.SaveMirrorCheckpoint(new("fixture", 0, 0));
                operationId = original.StageFaceClassification("fixture", new([1], "ignore"));
                var journal = Assert.Single(Directory.EnumerateFiles(path + ".face-journal", "*.json"));
                File.Move(journal, Path.ChangeExtension(journal, ".sending"));
                Assert.Null(original.NextFaceClassification());
            }

            using var database = new PicerDatabase(path);
            Assert.True(AppServices.ReadPendingManualEdits(database).Metadata);
            database.ImportStagedFaceClassifications(new(JsonSerializerDefaults.Web), CancellationToken.None);
            Assert.Equal(operationId, database.NextFaceClassification()?.Id);
            database.RecordFaceClassificationReceipt(operationId, "fixture", new(1, null, []));
            Assert.True(AppServices.ReadPendingManualEdits(database).Metadata);
            database.CompleteFaceClassification(operationId, null, needsReview: false, changed: 1);
            Assert.False(AppServices.ReadPendingManualEdits(database).Metadata);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("face-state")]
    [InlineData("video-face-state")]
    public void StartupDiscoversUnacknowledgedFaceMetadata(string kind)
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-startup-metadata-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var database = new PicerDatabase(Path.Combine(root, "index.db"));
            using var transaction = database.BeginTransaction();
            database.RecordMetadataEdit(kind, 1, "state",
                JsonSerializer.Serialize(new FaceManualState(null, "ignored", "fixture")), transaction);
            transaction.Commit();
            Assert.True(AppServices.ReadPendingManualEdits(database).Metadata);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SuccessfulMirrorPassKeepsRetryingWhileManualEditsRemain()
    {
        var attempts = 0;
        var completed = 0;
        await AppServices.RetryRemoteMirrorUntilSuccessAsync(_ =>
        {
            attempts++;
            return Task.CompletedTask;
        }, CancellationToken.None, (_, _) => Task.CompletedTask,
            onSuccess: () => completed++, hasPending: () => attempts == 1);
        Assert.Equal(2, attempts);
        Assert.Equal(1, completed);
    }

    [Fact]
    public async Task RetryWorkerKeepsRetryingWithBoundedBackoffUntilSyncSucceeds()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var failures = new List<Type>();
        var successes = 0;

        await AppServices.RetryRemoteMirrorUntilSuccessAsync(_ =>
        {
            if (Interlocked.Increment(ref attempts) < 3)
                throw new HttpRequestException("temporary network failure");
            return Task.CompletedTask;
        }, CancellationToken.None,
            (delay, _) => { delays.Add(delay); return Task.CompletedTask; },
            exception => failures.Add(exception.GetType()),
            () => successes++);

        Assert.Equal(3, attempts);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)], delays);
        Assert.Equal([typeof(HttpRequestException), typeof(HttpRequestException)], failures);
        Assert.Equal(1, successes);
    }

    [Fact]
    public async Task RetryWorkerStopsWhenItsLifetimeIsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;

        await AppServices.RetryRemoteMirrorUntilSuccessAsync(_ =>
        {
            attempts++;
            throw new HttpRequestException("still offline");
        }, cancellation.Token,
            (_, token) =>
            {
                cancellation.Cancel();
                return Task.FromCanceled(token);
            });

        Assert.Equal(0, attempts);
    }
}
