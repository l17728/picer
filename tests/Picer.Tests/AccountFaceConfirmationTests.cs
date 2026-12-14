using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using Picer.Core.Data;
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

            async Task<HttpResponseMessage> PostClassificationAsync<T>(DeviceAccountClient client, string route, T data)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "api/sync/v2/people/" + route)
                    { Content = JsonContent.Create(data) };
                request.Headers.Add("X-Picer-Mirror-Epoch", epoch);
                return await client.SpaceClient.SendAsync(request, token);
            }

            var ignore = new FaceClassificationChange([1], "ignore");
            using var noPermission = await PostClassificationAsync(reader, "classify", ignore);
            Assert.Equal(HttpStatusCode.Forbidden, noPermission.StatusCode);
            using var ignored = await PostClassificationAsync(editor, "classify", ignore);
            ignored.EnsureSuccessStatusCode();
            var result = await ignored.Content.ReadFromJsonAsync<FaceClassificationChangeResult>(cancellationToken: token);
            Assert.NotNull(result?.UndoToken);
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
