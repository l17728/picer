using System.Net;
using System.Net.Http.Json;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.People;
using Picer.Core.Search;

namespace Picer.Tests;

public sealed class MetadataAcknowledgmentUploadTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void VideoNamingCancellationTargetsOnlyAnUnsentOperation(bool import, bool attempted)
    {
        var root = Path.Combine(Path.GetTempPath(), "video-naming-cancel-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var database = new PicerDatabase(Path.Combine(root, "mirror.db"));
            const string epoch = "fixture";
            database.SaveMirrorCheckpoint(new(epoch, 0, 0));
            var video = database.StageFaceClassification(epoch, new([7], "create_video_person", NewPersonName: "测试人物"));
            var photo = database.StageFaceClassification(epoch, new([8], "ignore"));
            if (import)
                database.ImportStagedFaceClassifications(new(System.Text.Json.JsonSerializerDefaults.Web), CancellationToken.None);
            if (attempted) Assert.True(database.MarkFaceClassificationAttempted(video));
            Assert.False(database.CancelUnsentVideoNaming(epoch, photo));
            Assert.False(database.CancelUnsentVideoNaming("different-epoch", video));
            Assert.Equal(!attempted, database.CancelUnsentVideoNaming(epoch, video));
            Assert.Equal(attempted, database.GetQueuedVideoPersonFaceIds().Contains(7));
            Assert.Equal("pending", database.GetFaceClassificationState(photo));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void UndoSelectsEarlierAcknowledgedDecisionsAfterACompletedOrConflictedUndo()
    {
        var root = Path.Combine(Path.GetTempPath(), "face-multiple-undo-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var database = new PicerDatabase(Path.Combine(root, "mirror.db"));
            const string epoch = "epoch";
            for (var face = 1; face <= 3; face++)
            {
                var change = database.EnqueueFaceClassification(Guid.NewGuid().ToString("N"), epoch, "classify",
                    $$"""{"faceIds":[{{face}}],"action":"ignore"}""");
                database.CompleteFaceClassification(change, "undo-" + face, needsReview: false, changed: 1);
            }

            Assert.Equal("undo-3", database.GetLastFaceClassificationUndo(epoch));
            var undo = database.EnqueueFaceClassification(Guid.NewGuid().ToString("N"), epoch, "undo-classification",
                """{"token":"undo-3"}""");
            Assert.Null(database.GetLastFaceClassificationUndo(epoch));
            database.CompleteFaceClassification(undo, null, needsReview: false);
            Assert.Equal("undo-2", database.GetLastFaceClassificationUndo(epoch));

            var conflict = database.EnqueueFaceClassification(Guid.NewGuid().ToString("N"), epoch, "undo-classification",
                """{"token":"undo-2"}""");
            database.CompleteFaceClassification(conflict, null, needsReview: true);
            Assert.Equal("undo-1", database.GetLastFaceClassificationUndo(epoch));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void ClaimedPhotoDecisionPreventsUndoFromCancelingAnOlderDecision()
    {
        var root = Path.Combine(Path.GetTempPath(), "face-undo-order-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "mirror.db");
        try
        {
            using var database = new PicerDatabase(path);
            const string epoch = "photo-epoch";
            var previous = database.EnqueueFaceClassification(Guid.NewGuid().ToString("N"), epoch,
                "classify", """{"faceIds":[1],"action":"ignore"}""");
            var latest = database.StageFaceClassification(epoch, new([2], "ignore"));
            var journal = Assert.Single(Directory.EnumerateFiles(path + ".face-journal", "*.json"));
            File.Move(journal, Path.ChangeExtension(journal, ".sending"));

            Assert.False(database.CancelLastUnsentFaceClassification(epoch));
            Assert.Equal("pending", database.GetFaceClassificationState(previous));

            database.ImportStagedFaceClassifications(new(System.Text.Json.JsonSerializerDefaults.Web), CancellationToken.None);
            Assert.True(database.CancelLastUnsentFaceClassification(epoch));
            Assert.Equal("canceled", database.GetFaceClassificationState(latest));
            Assert.Equal("pending", database.GetFaceClassificationState(previous));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void PendingVideoNamingDoesNotBlockAnAcknowledgedPhotoUndo()
    {
        var root = Path.Combine(Path.GetTempPath(), "face-undo-video-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var database = new PicerDatabase(Path.Combine(root, "mirror.db"));
            const string epoch = "photo-epoch";
            var saved = database.EnqueueFaceClassification(Guid.NewGuid().ToString("N"), epoch,
                "classify", """{"faceIds":[1],"action":"ignore"}""");
            database.CompleteFaceClassification(saved, "photo-undo", needsReview: false, changed: 1);
            var video = database.StageFaceClassification(epoch, new([1], "create_video_person", NewPersonName: "测试人物"));

            Assert.False(database.CancelLastUnsentFaceClassification(epoch));
            Assert.Equal("pending", database.GetFaceClassificationState(video));
            Assert.Equal("photo-undo", database.GetLastFaceClassificationUndo(epoch));
            database.ImportStagedFaceClassifications(new(System.Text.Json.JsonSerializerDefaults.Web), CancellationToken.None);
            Assert.Equal("photo-undo", database.GetLastFaceClassificationUndo(epoch));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("ignore", null)]
    [InlineData("move", 17L)]
    [InlineData("unassign", null)]
    [InlineData("resolve_conflict", 17L)]
    [InlineData("reject", 17L)]
    [InlineData("create_person", null)]
    [InlineData("create_video_person", null)]
    public async Task QueuedFaceRemovalIsRecordedBeforeNetworkAndStoredReceiptResumesWithoutSendingAgain(string action, long? personId)
    {
        var root = Path.Combine(Path.GetTempPath(), "face-receipt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "mirror.db");
        try
        {
            using (var database = new PicerDatabase(path))
            using (var client = CreateClient())
            {
                database.SaveMirrorCheckpoint(new("epoch", 0, 0));
                string id;
                using (var writer = database.OpenIndependentConnection())
                using (var transaction = writer.BeginTransaction())
                {
                    using var command = writer.Command("UPDATE mirror_checkpoint SET metadata_revision=metadata_revision WHERE id=1");
                    command.Transaction = transaction;
                    command.ExecuteNonQuery();
                    var change = action == "resolve_conflict"
                        ? new FaceClassificationChange([7], action, personId, ExpectedManualPersonId: 17, ExpectedSuggestedPersonId: 18)
                        : new FaceClassificationChange([7, 8], action, personId,
                            NewPersonName: action is "create_person" or "create_video_person" ? "待同步人物" : null);
                    id = await client.QueueFaceClassificationAsync(database, change)
                        .WaitAsync(TimeSpan.FromSeconds(10));
                    Assert.Null(database.NextFaceClassification());
                    Assert.True(database.HasStagedFaceClassifications());
                }
                long[] expected = action == "resolve_conflict" ? [7] : [7, 8];
                var video = action == "create_video_person";
                HashSet<long> Pending() => video ? database.GetQueuedVideoPersonFaceIds() : database.GetQueuedFaceRemovalIds();
                Assert.Equal(expected, Pending().Order());
                if (video) Assert.Empty(database.GetQueuedFaceRemovalIds());
                Assert.Equal("pending", database.GetFaceClassificationState(id));
                database.ImportStagedFaceClassifications(new(System.Text.Json.JsonSerializerDefaults.Web), CancellationToken.None);
                Assert.True(database.MarkFaceClassificationAttempted(id));
                database.RecordFaceClassificationReceipt(id, "epoch", new(expected.Length, video ? null : "undo", [])
                {
                    Person = action is "create_person" or "create_video_person" ? new(17, "待同步人物", "", ["待同步人物"]) : null
                });
                Assert.Equal("received", database.GetFaceClassificationState(id));
                Assert.Equal(expected.Length, Pending().Count);
            }

            using var restarted = new PicerDatabase(path);
            using var resumed = CreateClient();
            await resumed.ResumeFaceClassificationAsync(restarted);
            Assert.Null(restarted.NextFaceClassification());
            Assert.Empty(restarted.GetQueuedFaceRemovalIds());
            Assert.Empty(restarted.GetQueuedVideoPersonFaceIds());
            Assert.Equal(action == "create_video_person" ? null : "undo", restarted.GetLastFaceClassificationUndo("epoch"));
            if (action is "create_person" or "create_video_person")
                Assert.Equal("待同步人物", new PeopleService(restarted).Get(17)?.DisplayName);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }

        static IndexSyncClient CreateClient() => new(new HttpClient(new Handler(_ =>
            throw new InvalidOperationException("unexpected_network_request"))) { BaseAddress = new Uri("https://fixture.invalid/") },
            accountMode: true, databaseWork: (_, _) => throw new InvalidOperationException("unexpected_shared_writer"));
    }

    [Fact]
    public void CatalogReceiptWithConflictingMirrorIdDoesNotOverwriteLocalCatalog()
    {
        using var db = new PicerDatabase(":memory:");
        db.UpsertMirroredTag(new Picer.Core.Search.Tag { Id = 7, Name = "legacy-local", CreatedUtc = DateTime.UtcNow });
        var result = new FaceClassificationChangeResult(0, null, [])
        {
            Tags = [new Picer.Core.Search.Tag { Id = 7, Name = "space-tag", CreatedUtc = DateTime.UtcNow }]
        };

        Assert.Throws<InvalidOperationException>(() => db.ApplyManualCatalogReceipt(result));
        Assert.Equal("legacy-local", Assert.Single(Picer.Core.Search.SemanticEngine.GetTags(db)).Name);
    }

    [Fact]
    public void CatalogReceiptReplacesLegacyDerivedAlbumWithTheServerIdentity()
    {
        using var db = new PicerDatabase(":memory:");
        var source = db.AddSource(Path.GetTempPath());
        var image = db.UpsertImage(new Picer.Core.Models.ImageRecord
        {
            SourceId = source.Id, Path = Path.Combine(Path.GetTempPath(), "legacy-album.jpg"),
            ModifiedUtc = DateTime.UnixEpoch, IndexedUtc = DateTime.UnixEpoch
        });
        var tag = SemanticEngine.AddTag(db, "legacy");
        SemanticEngine.AssignTag(db, image.Id, tag.Id);
        Assert.Equal(1, SemanticEngine.BackfillTagAlbums(db));
        var canonical = new Album { Id = 801, Name = tag.Name, CreatedUtc = DateTime.UtcNow,
            Description = SemanticEngine.TagAlbumDescription };

        db.ApplyManualCatalogReceipt(new(1, null, []) { Albums = [canonical] });

        Assert.Equal(canonical.Id, Assert.Single(SemanticEngine.GetAlbums(db)).Id);
        Assert.Equal(tag.Id, Assert.Single(SemanticEngine.GetImageTags(db, image.Id)).Id);
    }

    [Fact]
    public async Task FaceClassificationRestartResendsUnacknowledgedOperationWithSameId()
    {
        var root = Path.Combine(Path.GetTempPath(), "face-outbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "mirror.db");
        try
        {
            string? firstId = null;
            using (var db = new PicerDatabase(path))
            using (var sync = new IndexSyncClient(new HttpClient(new Handler(request =>
            {
                firstId = Assert.Single(request.Headers.GetValues("X-Picer-Face-Operation"));
                throw new HttpRequestException("lost_response");
            })) { BaseAddress = new Uri("https://fixture.invalid/") }, accountMode: true))
            {
                db.SaveMirrorCheckpoint(new("face-epoch", 0, 0));
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    sync.ClassifyFacesAsync(db, new FaceClassificationChange([1], "ignore")));
                Assert.NotNull(db.NextFaceClassification());
            }
            using var reopened = new PicerDatabase(path);
            using var resumed = new IndexSyncClient(new HttpClient(new Handler(async request =>
            {
                Assert.Equal(firstId, Assert.Single(request.Headers.GetValues("X-Picer-Face-Operation")));
                Assert.Equal("face-epoch", Assert.Single(request.Headers.GetValues("X-Picer-Mirror-Epoch")));
                Assert.EndsWith("/classify-durable", request.RequestUri!.AbsolutePath);
                var change = await request.Content!.ReadFromJsonAsync<FaceClassificationChange>();
                Assert.Equal(new long[] { 1 }, change!.FaceIds);
                return new(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new FaceClassificationChangeResult(1, "fixture-undo", []))
                };
            })) { BaseAddress = new Uri("https://fixture.invalid/") }, accountMode: true);
            await resumed.ResumeFaceClassificationAsync(reopened);
            Assert.Null(reopened.NextFaceClassification());
            Assert.Equal("fixture-undo", reopened.GetLastFaceClassificationUndo("face-epoch"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AccountRestartDoesNotUploadDurablyAcknowledgedEditsAgain()
    {
        var root = Path.Combine(Path.GetTempPath(), "metadata-ack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var db = new PicerDatabase(Path.Combine(root, "mirror.db"));
            db.SaveMirrorCheckpoint(new("fixture-epoch", 0, 0));
            db.UpsertMirroredPerson(new(1, "first", 0, 0));
            db.UpsertMirroredPerson(new(2, "second", 0, 0));
            var timestamp = DateTime.UtcNow.ToString("O");
            var acknowledged = new MetadataEdit("person", 1, "name", "first", timestamp, Guid.NewGuid().ToString("N")) { ServerVersion = 1 };
            var pending = new MetadataEdit("person", 2, "name", "changed", timestamp, Guid.NewGuid().ToString("N"));
            db.MergeMetadataEdits([acknowledged, pending]);
            var uploaded = new List<long>();
            var server = new List<MetadataEdit> { acknowledged };
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var handler = new Handler(async request =>
                {
                    if (request.Method == HttpMethod.Post)
                    {
                        Assert.Equal("fixture-epoch", Assert.Single(request.Headers.GetValues("X-Picer-Mirror-Epoch")));
                        var sent = await request.Content!.ReadFromJsonAsync<MetadataEdit[]>() ?? throw new InvalidDataException("missing_test_payload");
                        uploaded.AddRange(sent.Select(edit => edit.EntityId));
                        var accepted = sent.Select(edit => edit with { ServerVersion = 2 }).ToArray();
                        server.AddRange(accepted);
                        return new(HttpStatusCode.OK) { Content = JsonContent.Create(accepted) };
                    }
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(server) };
                });
                using var sync = new IndexSyncClient(new HttpClient(handler) { BaseAddress = new Uri("https://fixture.invalid/") }, accountMode: true);
                await sync.PushMetadataEditsAsync(db);
            }
            Assert.Equal(new long[] { 2 }, uploaded);
            Assert.All(db.GetMetadataEdits(), edit => Assert.True(edit.ServerVersion > 0));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request);
    }
}
