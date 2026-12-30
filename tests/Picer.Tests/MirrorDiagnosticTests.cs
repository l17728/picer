using System.Net;
using System.Text.Json;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.Identity;

namespace Picer.Tests;

public class MirrorDiagnosticTests
{
    [Theory]
    [InlineData("read_snapshot_expired", MirrorIssue.SnapshotExpired)]
    [InlineData("read_snapshot_required", MirrorIssue.SnapshotRequired)]
    [InlineData("private-payload", MirrorIssue.Conflict)]
    public async Task SnapshotErrorsAreAllowlisted(string error, MirrorIssue expected)
    {
        using var http = new HttpClient(new Conflict(error)) { BaseAddress = new Uri("https://fixture.test/") };
        using var gateway = new HttpIndexGateway(http);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => gateway.ListTagsAsync());
        var failure = MirrorFailure.From(ex, MirrorStage.Tags, Guid.NewGuid(), 28);
        Assert.Equal(409, failure.HttpStatus);
        Assert.Equal(expected, failure.Issue);
        Assert.DoesNotContain("private-payload", JsonSerializer.Serialize(failure));
        Assert.DoesNotContain("private-payload", ex.Message);
    }

    private sealed class Conflict(string error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            { Content = System.Net.Http.Json.JsonContent.Create(new { error, detail = "private-payload" }) });
    }

    [Fact]
    public void MissingTargetsAndPendingEditsAreCountedWithoutAlteringLocalData()
    {
        var root = Path.Combine(Path.GetTempPath(), "mirror-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var db = new PicerDatabase(Path.Combine(root, "mirror.db"));
            db.SaveMirrorCheckpoint(new("epoch", 7, 8));
            using (var transaction = db.BeginTransaction())
            {
                db.RecordMetadataEdit("album-link", 12, "99", "1", transaction);
                db.RecordMetadataEdit("tag-link", 99, "5", "1", transaction);
                transaction.Commit();
            }
            db.EnqueueFaceClassification("history", "epoch", "classify", """{"action":"resolve_conflict","faceIds":[1]}""");
            db.CompleteFaceClassification("history", null, needsReview: true);
            db.EnqueueFaceClassification("catalog", "epoch", "catalog-edit", "{}");
            db.CompleteFaceClassification("catalog", null, needsReview: true);
            var before = MirrorCounts.Read(db);
            Assert.Equal(new FaceOperationAudit(1, 0, 0), before.FaceAudit);
            Assert.Equal(db.GetFaceClassificationQueueCounts().Review, before.FaceReviews);
            Assert.Equal(1, before.CatalogReviews);
            Assert.Equal(2, before.Pending);
            var missing = new HashSet<string>();
            var check = MirrorCounts.Compare(db, "epoch", 7, 9, [], [5], missing);
            Assert.Equal(db.GetPendingMetadataEdits().Single(e => e.Kind == "album-link").OperationId, Assert.Single(missing));
            var stale = new HashSet<string>();
            MirrorCounts.Compare(db, "different", 7, 9, [], [], stale);
            Assert.Empty(stale);
            Assert.True(check.EpochMatches);
            Assert.Equal(1, check.MissingAlbumLinks);
            Assert.Equal(0, check.MissingTagLinks);
            Assert.False(MirrorCounts.Compare(db, "another", 7, 8, [], []).EpochMatches);
            Assert.Equal(before, MirrorCounts.Read(db));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
