using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Windows.Threading;
using Picer.App;
using Picer.App.ViewModels;
using Picer.Core.Data;
using Picer.Core.Gateway;
using Picer.Core.Models;
using Picer.Core.People;
using Picer.Core.Vision;

namespace Picer.E2E;

public sealed class PeopleClassificationFocusTests
{
    [Fact]
    public async Task RemotePendingRefreshUsesOneSnapshotAndRetainsUnchangedFace()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-remote-people-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    using var database = new PicerDatabase(Path.Combine(root, "index.db"));
                    var people = new PeopleService(database);
                    var repository = new VisionAnalysisRepository(database);
                    using var handler = new PeopleSnapshotHandler();
                    using var client = new HttpClient(handler) { BaseAddress = new Uri("https://picer.test/") };
                    using var gateway = new HttpIndexGateway(client);
                    using var sync = new IndexSyncClient(client, accountMode: true);
                    database.SaveMirrorCheckpoint(new("photos", 0, 0));
                    using var viewModel = new PeopleViewModel(database, people, repository, null,
                        new FaceThumbnailService(Path.Combine(root, "thumbs")), new FaceSuggestionEngine(repository, people),
                        new UnknownFaceClusterer(repository), null,
                        services: new ClientServices { ServiceMode = true, Gateway = gateway, SyncClient = sync });
                    await viewModel.RefreshPageCommand.ExecuteAsync(null);
                    var first = Assert.Single(viewModel.DisplayedFaces);
                    viewModel.SelectedDisplayedFace = first;
                    Assert.Equal(1, handler.Requests);

                    await viewModel.RefreshPageCommand.ExecuteAsync(null);

                    Assert.Equal(2, handler.Requests);
                    Assert.Equal(new long[] { 1, 2 }, viewModel.DisplayedFaces.Select(face => face.FaceId));
                    Assert.Same(first, viewModel.DisplayedFaces[0]);
                    Assert.Same(first, viewModel.SelectedDisplayedFace);

                    await viewModel.IgnoreFacesAsync([first]);
                    Assert.DoesNotContain(viewModel.DisplayedFaces, face => face.FaceId == first.FaceId);
                    await handler.FirstPublish.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    await sync.ResumeFaceClassificationAsync(database);
                    await WaitForFacesAsync(viewModel, 3);
                    Assert.Contains(viewModel.DisplayedFaces, face => face.FaceId == first.FaceId);
                    using var statusTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    while (!viewModel.StatusText.Contains("需要复核", StringComparison.Ordinal))
                        await Task.Delay(20, statusTimeout.Token);
                    Assert.Contains("需要复核", viewModel.StatusText);
                    completion.SetResult();
                }
                catch (Exception exception) { completion.SetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(45)); }
        finally
        {
            thread.Join(TimeSpan.FromSeconds(3));
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private sealed class PeopleSnapshotHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public TaskCompletionSource FirstPublish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _publishAttempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Assert.Equal("/api/sync/v2/people/classify-durable", request.RequestUri!.AbsolutePath);
                var firstAttempt = Interlocked.Increment(ref _publishAttempts) == 1;
                if (firstAttempt) FirstPublish.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(firstAttempt ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Conflict));
            }
            Assert.Equal("/api/gateway/v1/people?view=pending&limit=5000", request.RequestUri!.PathAndQuery);
            var faces = Enumerable.Range(1, ++Requests).Select(id => new UnassignedFaceRecord(id, id,
                $"{id}.jpg", null, 0, new NormalizedFaceBox(0, 0, 1, 1), 1)).ToArray();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new GatewayPeopleBrowseSnapshot([], faces, [], [],
                    new(faces.Length, 0, faces.Length), new(faces.Length, 0, 0, 0, 0, faces.Length), 0,
                    new(faces.Length, faces.Length, 0, faces.Length), []))
            });
        }
    }

    [Fact]
    public async Task ConfirmingFaces_PreservesTheSelectedSuggestionGroup()
    {
        var root = Path.Combine(Path.GetTempPath(), "picer-focus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    using var database = new PicerDatabase(Path.Combine(root, "index.db"));
                    var repository = new VisionAnalysisRepository(database);
                    var people = new PeopleService(database);
                    var person = people.Create("Fixture");
                    var source = database.AddSource(root);
                    for (var id = 1; id <= 3; id++)
                    {
                        var image = database.UpsertImage(new ImageRecord
                        {
                            SourceId = source.Id, Path = Path.Combine(root, $"{id}.jpg"),
                            FileSize = id, ModifiedUtc = DateTime.UtcNow, Sha256 = new string((char)('a' + id), 64),
                            Width = 100, Height = 100
                        });
                        using var insert = database.Command("""
                            INSERT INTO detected_faces(id,image_id,model_version,ordinal,box_x,box_y,box_width,box_height,confidence,embedding,created_utc)
                            VALUES($id,$image,'insightface-arcface',0,0,0,1,1,1,$embedding,$now)
                            """);
                        insert.Parameters.AddWithValue("$id", id);
                        insert.Parameters.AddWithValue("$image", image.Id);
                        insert.Parameters.AddWithValue("$embedding", BitConverter.GetBytes(1f));
                        insert.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                        insert.ExecuteNonQuery();
                        if (id < 3) Assert.True(people.SuggestFace(id, person.Id, .99));
                    }
                    using var viewModel = new PeopleViewModel(database, people, repository, null,
                        new FaceThumbnailService(Path.Combine(root, "thumbs")),
                        new FaceSuggestionEngine(repository, people), new UnknownFaceClusterer(repository), null);
                    await viewModel.RefreshPageCommand.ExecuteAsync(null);
                    var group = Assert.Single(viewModel.SuggestedPersonGroups, item => !item.Record.IsAssignmentConflict);
                    viewModel.SelectedSuggestedPersonGroup = group;
                    await WaitForFacesAsync(viewModel, 2);
                    var remaining = viewModel.DisplayedFaces[1];
                    await viewModel.ConfirmAutomaticSuggestionAsync(viewModel.DisplayedFaces[0]);
                    Assert.Same(group, viewModel.SelectedSuggestedPersonGroup);
                    Assert.Same(remaining, Assert.Single(viewModel.DisplayedFaces));
                    await viewModel.ConfirmSuggestedPersonGroupCommand.ExecuteAsync(null);
                    Assert.Same(group, viewModel.SelectedSuggestedPersonGroup);
                    Assert.Empty(viewModel.DisplayedFaces);
                    await viewModel.RefreshPageCommand.ExecuteAsync(null);
                    Assert.Equal(DisplayedFaceCollectionKind.SuggestedGroup, viewModel.DisplayedCollectionKind);
                    Assert.Equal(person.Id, viewModel.SelectedSuggestedPersonGroup?.Record.PersonId);
                    Assert.Empty(viewModel.DisplayedFaces);
                    Assert.Equal(2, Assert.Single(people.GetAll()).ConfirmedFaceCount);
                    await viewModel.UndoFaceClassificationAsync();
                    Assert.Equal(1, Assert.Single(people.GetAll()).ConfirmedFaceCount);
                    Assert.Equal(person.Id, viewModel.SelectedSuggestedPersonGroup?.Record.PersonId);
                    await WaitForFacesAsync(viewModel, 1);
                    await viewModel.IgnoreFacesAsync(viewModel.DisplayedFaces.ToArray());
                    Assert.Empty(viewModel.DisplayedFaces);
                    await viewModel.UndoFaceClassificationAsync();
                    Assert.Equal(person.Id, viewModel.SelectedSuggestedPersonGroup?.Record.PersonId);
                    await WaitForFacesAsync(viewModel, 1);
                    Assert.Equal(remaining.FaceId, viewModel.DisplayedFaces[0].FaceId);

                    var manuallyAssigned = Assert.Single(repository.GetPersonFaces(person.Id), item => item.AssignmentState == "confirmed");
                    var alternative = people.Create("Alternate fixture");
                    people.RecordAssignmentConflicts([(manuallyAssigned.FaceId, person.Id, alternative.Id)], expectedEpoch: null);
                    await viewModel.RefreshPageCommand.ExecuteAsync(null);
                    var conflictGroup = Assert.Single(viewModel.SuggestedPersonGroups, item => item.Record.IsAssignmentConflict);
                    Assert.Equal("冲突人脸", conflictGroup.GroupTitle);
                    Assert.False(conflictGroup.CanConfirmWholeGroup);
                    viewModel.SelectedSuggestedPersonGroup = conflictGroup;
                    await WaitForFacesAsync(viewModel, 1);
                    var conflict = Assert.Single(viewModel.DisplayedFaces);
                    Assert.True(conflict.HasAssignmentConflict);
                    Assert.False(conflict.IsAutomaticSuggestion);
                    await viewModel.ConfirmAssignmentConflictAsync(conflict, keepManual: true);
                    Assert.Empty(viewModel.DisplayedFaces);
                    Assert.Same(conflictGroup, viewModel.SelectedSuggestedPersonGroup);
                    await viewModel.UndoFaceClassificationAsync();
                    await WaitForFacesAsync(viewModel, 1);
                    Assert.Equal(conflict.FaceId, Assert.Single(viewModel.DisplayedFaces).FaceId);

                    await viewModel.MoveFacesToUnassignedAsync([conflict]);
                    await viewModel.IgnoreFacesAsync([conflict]);
                    Assert.Equal(1, repository.GetIgnoredFaceCount());
                    await viewModel.UndoFaceClassificationAsync();
                    Assert.Equal(0, repository.GetIgnoredFaceCount());
                    Assert.DoesNotContain(repository.GetPersonFaces(person.Id), face => face.FaceId == conflict.FaceId);
                    await viewModel.UndoFaceClassificationAsync();
                    Assert.Contains(repository.GetPersonFaces(person.Id),
                        face => face.FaceId == conflict.FaceId && face.AssignmentState == "confirmed");
                    completion.SetResult();
                }
                catch (Exception exception) { completion.SetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        try { await completion.Task.WaitAsync(TimeSpan.FromSeconds(90)); }
        finally
        {
            thread.Join(TimeSpan.FromSeconds(3));
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static async Task WaitForFacesAsync(PeopleViewModel viewModel, int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (viewModel.DisplayedFaces.Count != expected) await Task.Delay(20, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Assert.Equal(expected, viewModel.DisplayedFaces.Count);
        }
    }
}
