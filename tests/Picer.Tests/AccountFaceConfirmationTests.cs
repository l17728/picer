using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using Picer.Core.Data;
using Picer.Core.Classification;
using Picer.Core.Gateway;
using Picer.Core.Identity;
using Picer.Core.Models;
using Picer.Core.People;
using Picer.IndexService;
using Picer.IndexService.Identity;

namespace Picer.Tests;

public sealed class AccountFaceConfirmationTests
{
    [Fact]
    public async Task NamingFacesRequiresCurrentEditorAndUpdatesTheAuthoritativeIndexOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-face-account-" + Guid.NewGuid().ToString("N"));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var origin = $"https://127.0.0.1:{port}";
        var instance = AccountServiceHost.Build(root, origin, port);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var token = deadline.Token;
        try
        {
            await IndexServiceHost.StartAsync(instance.App);
            var account = instance.Accounts.Register("face-owner", "test-password-123!", "测试空间");
            var space = Assert.Single(instance.Accounts.ListSpaces(account));
            using var signing = IdentitySigningKey.LoadOrCreate(instance.Accounts.Root, instance.Accounts.ServiceId);
            var pin = Convert.ToBase64String(ServiceSecurity.ComputeSpkiPin(instance.Certificate));

            async Task<DeviceAccountClient> PairAsync(bool canEdit)
            {
                var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var id = Guid.NewGuid().ToString("N");
                var connection = new DeviceConnection(origin, instance.Accounts.ServiceId, pin,
                    DeviceAuthorization.ExportPublicKey(signing), "test", id, "GUI", "gui");
                var client = new DeviceAccountClient(connection, key, _ => { });
                try
                {
                    instance.Accounts.CreateEnrollment(new(id, DeviceAuthorization.ExportPublicKey(key), "GUI", "gui"));
                    var document = instance.Accounts.ApproveEnrollment(account, id, space.Id, origin, pin, signing, canEdit, false);
                    await client.ImportAsync(DeviceAuthorization.WriteFileDocument(document), token);
                    return client;
                }
                catch { client.Dispose(); throw; }
            }

            string epoch;
            var databasePath = Path.Combine(instance.Accounts.SpaceRoot(space.Id), "picer.db");
            using (var database = new PicerDatabase(databasePath))
            {
                var source = database.AddSource(root);
                var photo = database.UpsertImage(new ImageRecord
                {
                    SourceId = source.Id, Path = Path.Combine(root, "fixture.jpg"),
                    ModifiedUtc = DateTime.UtcNow, IndexedUtc = DateTime.UtcNow
                });
                database.UpsertMirroredFaces([new GatewayDetectedFace(1, photo.Id, "fixture-model", 0,
                    .1, .1, .2, .2, .99, null, null, DateTime.UtcNow.ToString("O"))], []);
                epoch = database.ReadMirrorChanges(new GatewayChangeRequest(After: 0, Through: null, PageSize: 1)).Epoch;
            }

            using var reader = await PairAsync(false);
            using var editor = await PairAsync(true);
            var naming = new FacePersonNamingRequest("新人物", [1]);
            async Task<HttpResponseMessage> PostAsync(DeviceAccountClient client, string baseline)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "api/sync/v2/people/confirm-new")
                    { Content = JsonContent.Create(naming) };
                request.Headers.Add("X-Picer-Mirror-Epoch", baseline);
                return await client.SpaceClient.SendAsync(request, token);
            }

            using var forbidden = await PostAsync(reader, epoch);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var stale = await PostAsync(editor, "stale-epoch");
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            using (var database = new PicerDatabase(databasePath))
                Assert.Empty(database.GetAllMirroredFaceAssignments());

            using var response = await PostAsync(editor, epoch);
            response.EnsureSuccessStatusCode();
            var confirmed = await response.Content.ReadFromJsonAsync<FacePersonNamingResult>(cancellationToken: token);
            Assert.NotNull(confirmed);
            using var responseAgain = await PostAsync(editor, epoch);
            responseAgain.EnsureSuccessStatusCode();
            var repeated = await responseAgain.Content.ReadFromJsonAsync<FacePersonNamingResult>(cancellationToken: token);
            Assert.Equal(confirmed.Person.Id, repeated?.Person.Id);
            var people = await reader.SpaceClient.GetFromJsonAsync<Picer.Core.People.PersonSummary[]>(
                "api/gateway/v1/people", token);
            var person = Assert.Single(people!);
            Assert.Equal(confirmed.Person.Id, person.Id);
            Assert.Equal(1, person.ConfirmedFaceCount);

            async Task<HttpResponseMessage> PostClassificationAsync<T>(DeviceAccountClient client, string route, T data,
                string? operationId = null)
            {
                var endpoint = route.StartsWith("catalog/", StringComparison.Ordinal) ? route : "people/" + route;
                using var request = new HttpRequestMessage(HttpMethod.Post, "api/sync/v2/" + endpoint)
                    { Content = JsonContent.Create(data) };
                request.Headers.Add("X-Picer-Mirror-Epoch", epoch);
                if (operationId is not null) request.Headers.Add("X-Picer-Face-Operation", operationId);
                return await client.SpaceClient.SendAsync(request, token);
            }

            var ignore = new FaceClassificationChange([1], "ignore");
            using var noPermission = await PostClassificationAsync(reader, "classify", ignore);
            Assert.Equal(HttpStatusCode.Forbidden, noPermission.StatusCode);
            var operationId = Guid.NewGuid().ToString("N");
            using var ignored = await PostClassificationAsync(editor, "classify-durable", ignore, operationId);
            ignored.EnsureSuccessStatusCode();
            var result = await ignored.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.NotNull(result?.UndoToken);
            using var replay = await PostClassificationAsync(editor, "classify-durable", ignore, operationId);
            var replayResult = await replay.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.Equal(result!.UndoToken, replayResult?.UndoToken);
            Assert.Equal(result.Changed, replayResult?.Changed);
            using var mismatchedReplay = await PostClassificationAsync(editor, "classify-durable",
                new FaceClassificationChange([1], "unassign"), operationId);
            Assert.Equal(HttpStatusCode.Conflict, mismatchedReplay.StatusCode);
            using (var database = new PicerDatabase(databasePath))
                Assert.Equal("ignored", Assert.Single(database.GetFaceReviewDecisions()).State);

            var undo = new FaceClassificationUndoRequest(result!.UndoToken!);
            using var anotherEditor = await PairAsync(true);
            using var wrongDevice = await PostClassificationAsync(anotherEditor, "undo-classification", undo);
            Assert.Equal(HttpStatusCode.Conflict, wrongDevice.StatusCode);
            using var restored = await PostClassificationAsync(editor, "undo-classification", undo);
            restored.EnsureSuccessStatusCode();
            using (var database = new PicerDatabase(databasePath))
                Assert.Equal(confirmed.Person.Id, Assert.Single(database.GetAllMirroredFaceAssignments()).PersonId);

            long suggestedPerson;
            using (var database = new PicerDatabase(databasePath))
            {
                var service = new PeopleService(database);
                suggestedPerson = service.Create("另一人物").Id;
                service.RecordAssignmentConflicts([(1, confirmed.Person.Id, suggestedPerson)], epoch);
            }
            var snapshot = await reader.SpaceClient.GetFromJsonAsync<GatewayPeopleBrowseSnapshot>(
                "api/gateway/v1/people?view=summary&modelVersion=fixture-model", token);
            var conflictingFace = Assert.Single(Assert.Single(snapshot!.SuggestedGroups).Faces);
            Assert.Equal(confirmed.Person.Id, conflictingFace.ManualPersonId);
            Assert.Equal(suggestedPerson, conflictingFace.SuggestedPersonId);
            var resolve = new FaceClassificationChange([1], "resolve_conflict", suggestedPerson, confirmed.Person.Id, suggestedPerson);
            using var resolution = await PostClassificationAsync(editor, "classify", resolve);
            resolution.EnsureSuccessStatusCode();
            var resolutionResult = await resolution.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.NotNull(resolutionResult?.UndoToken);
            Assert.True(PicerDatabase.ParseFaceManualState(Assert.Single(resolutionResult!.Edits, edit => edit.Kind == "face-state").Value).ConflictResolved);
            var resolvedSnapshot = await reader.SpaceClient.GetFromJsonAsync<GatewayPeopleBrowseSnapshot>(
                "api/gateway/v1/people?view=summary&modelVersion=fixture-model", token);
            Assert.Empty(resolvedSnapshot!.SuggestedGroups);
            using var conflictUndo = await PostClassificationAsync(editor, "undo-classification", new FaceClassificationUndoRequest(resolutionResult.UndoToken));
            conflictUndo.EnsureSuccessStatusCode();
            var reopened = await reader.SpaceClient.GetFromJsonAsync<GatewayPeopleBrowseSnapshot>(
                "api/gateway/v1/people?view=summary&modelVersion=fixture-model", token);
            Assert.Equal(confirmed.Person.Id, Assert.Single(Assert.Single(reopened!.SuggestedGroups).Faces).ManualPersonId);

            var catalogChange = new ManualCatalogChange("create-tag-album", "同步测试", [1]);
            var catalogId = Guid.NewGuid().ToString("N");
            using var catalogDenied = await PostClassificationAsync(reader, "catalog/edit-durable", catalogChange, catalogId);
            Assert.Equal(HttpStatusCode.Forbidden, catalogDenied.StatusCode);
            using var created = await PostClassificationAsync(editor, "catalog/edit-durable", catalogChange, catalogId);
            created.EnsureSuccessStatusCode();
            var catalog = await created.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            var tagId = Assert.Single(catalog!.Tags!).Id;
            var albumId = Assert.Single(catalog.Albums!).Id;
            using var catalogReplay = await PostClassificationAsync(editor, "catalog/edit-durable", catalogChange, catalogId);
            var replayedCatalog = await catalogReplay.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.Equal(tagId, Assert.Single(replayedCatalog!.Tags!).Id);
            Assert.Equal(albumId, Assert.Single(replayedCatalog.Albums!).Id);
            using (var database = new PicerDatabase(databasePath))
            {
                Assert.Equal(tagId, Assert.Single(Picer.Core.Search.SemanticEngine.GetImageTags(database, 1)).Id);
                Assert.Equal(albumId, Assert.Single(Picer.Core.Search.SemanticEngine.GetAlbums(database)).Id);
                Assert.Equal(1, Picer.Core.Search.SemanticEngine.GetAlbumImageCount(database, albumId));
                Assert.Equal(1, new ClassificationRepository(database).Browse(
                    new(new([new(ClassificationMatchMode.All, [$"user.tag.{tagId}"])], []))).Matched);
            }
            using var removedCatalog = await PostClassificationAsync(editor, "catalog/edit-durable",
                new ManualCatalogChange("photo-tags", null, [1], [new("同步测试", false)]), Guid.NewGuid().ToString("N"));
            removedCatalog.EnsureSuccessStatusCode();
            using (var database = new PicerDatabase(databasePath))
            {
                Assert.Empty(Picer.Core.Search.SemanticEngine.GetImageTags(database, 1));
                Assert.Equal(0, Picer.Core.Search.SemanticEngine.GetAlbumImageCount(database, albumId));
                Assert.Equal(0, new ClassificationRepository(database).Browse(
                    new(new([new(ClassificationMatchMode.All, [$"user.tag.{tagId}"])], []))).Matched);
            }

            using (var database = new PicerDatabase(databasePath))
                Picer.Core.Search.SemanticEngine.AddTag(database, "历史标签");
            using var legacyTagged = await PostClassificationAsync(editor, "catalog/edit-durable",
                new ManualCatalogChange("photo-tags", null, [1], [new("历史标签", true)]), Guid.NewGuid().ToString("N"));
            legacyTagged.EnsureSuccessStatusCode();
            var legacyReceipt = await legacyTagged.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            var legacyAlbum = Assert.Single(legacyReceipt!.Albums!);
            Assert.Contains(legacyReceipt.Edits, edit => edit.Kind == "album-link" && edit.EntityId == legacyAlbum.Id && edit.Value == "1");
            using (var database = new PicerDatabase(databasePath))
                Assert.Equal(1, Picer.Core.Search.SemanticEngine.GetAlbumImageCount(database, legacyAlbum.Id));

            using var staleRejection = await PostClassificationAsync(editor, "classify-durable",
                new FaceClassificationChange([1], "reject", confirmed.Person.Id), Guid.NewGuid().ToString("N"));
            Assert.Equal(HttpStatusCode.Conflict, staleRejection.StatusCode);
            using (var database = new PicerDatabase(databasePath))
            {
                Assert.Equal(confirmed.Person.Id, Assert.Single(database.GetAllMirroredFaceAssignments()).PersonId);
                database.UpsertMirroredFaces([new GatewayDetectedFace(2, 1, "fixture-model", 1,
                    .3, .3, .2, .2, .99, null, null, DateTime.UtcNow.ToString("O"))], []);
                Assert.True(new PeopleService(database).SuggestFace(2, suggestedPerson, .8));
            }
            var rejection = new FaceClassificationChange([2], "reject", suggestedPerson);
            var rejectionId = Guid.NewGuid().ToString("N");
            using var rejected = await PostClassificationAsync(editor, "classify-durable", rejection, rejectionId);
            rejected.EnsureSuccessStatusCode();
            var rejectionResult = await rejected.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.NotNull(rejectionResult?.UndoToken);
            Assert.Contains(rejectionResult!.Edits, edit => edit.Kind == "face-rejection");
            using var rejectionReplay = await PostClassificationAsync(editor, "classify-durable", rejection, rejectionId);
            var replayedRejection = await rejectionReplay.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.Equal(rejectionResult.UndoToken, replayedRejection?.UndoToken);
            using (var database = new PicerDatabase(databasePath))
                Assert.Equal(1, Assert.Single(database.GetAllMirroredFaceAssignments()).FaceId);
            using var undoRejection = await PostClassificationAsync(editor, "undo-classification-durable",
                new FaceClassificationUndoRequest(rejectionResult.UndoToken), Guid.NewGuid().ToString("N"));
            undoRejection.EnsureSuccessStatusCode();
            using (var database = new PicerDatabase(databasePath))
                Assert.Contains(database.GetAllMirroredFaceAssignments(),
                    assignment => assignment.FaceId == 2 && assignment.State == "suggested");

            var queuedNaming = new FaceClassificationChange([2], "create_person", NewPersonName: "队列新建人物");
            var namingId = Guid.NewGuid().ToString("N");
            using var named = await PostClassificationAsync(editor, "classify-durable", queuedNaming, namingId);
            named.EnsureSuccessStatusCode();
            var namingResult = await named.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.NotNull(namingResult?.Person);
            Assert.NotNull(namingResult.UndoToken);
            using var namingReplay = await PostClassificationAsync(editor, "classify-durable", queuedNaming, namingId);
            namingReplay.EnsureSuccessStatusCode();
            var replayedNaming = await namingReplay.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.Equal(namingResult.Person.Id, replayedNaming?.Person?.Id);
            Assert.Equal(namingResult.UndoToken, replayedNaming?.UndoToken);
            using var undoNaming = await PostClassificationAsync(editor, "undo-classification-durable",
                new FaceClassificationUndoRequest(namingResult.UndoToken), Guid.NewGuid().ToString("N"));
            undoNaming.EnsureSuccessStatusCode();
            using (var database = new PicerDatabase(databasePath))
            {
                var restoredSuggestion = Assert.Single(database.GetAllMirroredFaceAssignments().Where(face => face.FaceId == 2));
                Assert.Equal("suggested", restoredSuggestion.State);
                Assert.Equal(suggestedPerson, restoredSuggestion.PersonId);
                Assert.NotNull(new PeopleService(database).Get(namingResult.Person.Id));
            }

            using (var database = new PicerDatabase(databasePath))
            {
                var source = Assert.Single(database.GetSources());
                new Picer.Core.Video.VideoRepository(database).UpsertMirrored(
                    new(1, source.Id, Path.Combine(root, "fixture.mp4"), 10, DateTime.UnixEpoch, 10, 100, 100,
                        null, null, "active"), source.Id);
                database.UpsertMirroredVideoMetadata(new GatewayMetadata([], [], []) with
                {
                    VideoKeyframes = [new(10, 1, 0, "", 0)],
                    VideoFaces = [new(11, 1, 10, 0, 0, 0, 0, 10, 10, 1, null, null, null, null, null,
                        null, DateTime.UtcNow.ToString("O")) { ModelVersion = "fixture-model" }]
                });
            }
            var videoNaming = new FaceClassificationChange([11], "create_video_person", NewPersonName: "新建视频人物");
            const string videoNamingRoute = "confirm-new-video-durable";
            using var invalidVideo = await PostClassificationAsync(editor, videoNamingRoute,
                videoNaming with { FaceIds = [11, long.MaxValue] }, Guid.NewGuid().ToString("N"));
            Assert.Equal(HttpStatusCode.Conflict, invalidVideo.StatusCode);
            var videoNamingId = Guid.NewGuid().ToString("N");
            using var namedVideo = await PostClassificationAsync(editor, videoNamingRoute, videoNaming, videoNamingId);
            namedVideo.EnsureSuccessStatusCode();
            var videoResult = await namedVideo.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.NotNull(videoResult?.Person);
            Assert.NotNull(videoResult.UndoToken);
            Assert.Contains(videoResult.Edits, edit => edit.Kind == "video-face-state");
            using var videoReplay = await PostClassificationAsync(editor, videoNamingRoute, videoNaming, videoNamingId);
            videoReplay.EnsureSuccessStatusCode();
            var replayedVideo = await videoReplay.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.Equal(videoResult.Person.Id, replayedVideo?.Person?.Id);
            Assert.Equal(videoResult.UndoToken, replayedVideo?.UndoToken);
            using (var database = new PicerDatabase(databasePath))
                Assert.Equal(videoResult.Person.Id, Assert.Single(database.GetAllMirroredVideoFaces()).AssignedPersonId);
            var undoVideoRequest = new VideoNamingUndoRequest(videoResult.UndoToken, [11]);
            var undoVideoId = Guid.NewGuid().ToString("N");
            using var deniedUndoVideo = await PostClassificationAsync(anotherEditor, "undo-new-video-durable", undoVideoRequest, undoVideoId);
            Assert.Equal(HttpStatusCode.Conflict, deniedUndoVideo.StatusCode);
            using var undoVideo = await PostClassificationAsync(editor, "undo-new-video-durable", undoVideoRequest, undoVideoId);
            undoVideo.EnsureSuccessStatusCode();
            using var repeatUndoVideo = await PostClassificationAsync(editor, "undo-new-video-durable", undoVideoRequest, undoVideoId);
            repeatUndoVideo.EnsureSuccessStatusCode();
            using (var database = new PicerDatabase(databasePath))
            {
                Assert.Null(Assert.Single(database.GetAllMirroredVideoFaces()).AssignedPersonId);
                Assert.NotNull(new PeopleService(database).Get(videoResult.Person.Id));
            }
        }
        finally
        {
            await deadline.CancelAsync();
            await instance.App.StopAsync();
            await instance.App.DisposeAsync();
            instance.Certificate.Dispose();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
