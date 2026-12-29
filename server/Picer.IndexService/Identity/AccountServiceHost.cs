using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Picer.Core.Identity;
using Picer.Core.Logging;

namespace Picer.IndexService.Identity;

public sealed record AccountServiceInstance(WebApplication App, AccountStore Accounts, X509Certificate2 Certificate);

public static class AccountServiceHost
{
    private sealed record ValidatedOrigin(string Value);

    internal static string Origin(HttpContext context) =>
        context.Features.Get<ValidatedOrigin>()?.Value ?? throw new InvalidOperationException("origin_not_validated");

    public static AccountServiceInstance Build(string root, string publicOrigin, int port = 8445,
        IPAddress? bindAddress = null, bool allowRegistration = true, bool enableRelayData = false,
        string? alternateOrigin = null)
    {
        publicOrigin = DeviceAuthorization.NormalizeOrigin(publicOrigin);
        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { publicOrigin };
        if (!string.IsNullOrWhiteSpace(alternateOrigin))
            origins.Add(DeviceAuthorization.NormalizeOrigin(alternateOrigin));
        Directory.CreateDirectory(root);
        AppLogger.Initialize(Path.Combine(root, "logs"));
        // v2 storage deliberately has a separate root: old executables cannot open it as a v1 service database.
        var accounts = new AccountStore(Path.Combine(root, "accounts-v2"));
        var guardRoot = Environment.GetEnvironmentVariable("PICER_RESTORE_GUARD_ROOT")
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(root))!, "picer-restore-guard", accounts.ServiceId);
        var guard = new RestoreGuard(guardRoot, accounts.ServiceId, allowCreate: !accounts.HasSpaces);
        accounts.InitializeSpaceGuard = guard.InitializeNewSpace;
        var certificate = AccountHttpsCertificate.Load(root, publicOrigin);
        var signingKey = IdentitySigningKey.LoadOrCreate(accounts.Root, accounts.ServiceId);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = 16 * 1024 * 1024;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
            options.Listen(bindAddress ?? IPAddress.Loopback, port, listener => listener.UseHttps(certificate));
        });
        AccountWebPortal.AddServices(builder, accounts);
        builder.Services.AddResponseCompression(options => { options.EnableForHttps = true; options.MimeTypes = ["application/json"]; });
        builder.Services.AddSingleton(guard);
        builder.Services.AddSingleton(_ => new AccountRuntimeLease(accounts.Root));
        builder.Services.AddSingleton<SpaceRuntimePool>();
        builder.Services.AddSingleton<SpaceSyncApi>();
        builder.Services.AddDataProtection();
        builder.Services.AddSingleton<SpacePurgeApi>();
        builder.Services.AddSingleton<SpaceReadSnapshots>();
        builder.Services.AddSingleton<SpaceWebSocketRelay>();
        builder.Services.AddSingleton<IndexRelayConnectorRegistry>();
        builder.Services.AddSingleton<IndexRelayDataSessions>();
        builder.Services.AddSingleton<SpaceRequestAdmission>();
        var app = builder.Build();
        _ = app.Services.GetRequiredService<AccountRuntimeLease>();
        var pool = app.Services.GetRequiredService<SpaceRuntimePool>();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.UseResponseCompression();
        app.Use(async (context, next) =>
        {
            if (!context.Request.IsHttps || !origins.TryGetValue("https://" + context.Request.Host, out var origin))
            { context.Response.StatusCode = 400; return; }
            context.Features.Set(new ValidatedOrigin(origin));
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers.CacheControl = "no-store";
            try { await next(); }
            catch (UnauthorizedAccessException)
            {
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.StatusCode = 401;
                context.Response.Headers.WWWAuthenticate = "DPoP";
                await context.Response.WriteAsJsonAsync(new { error = "authorization_required" });
            }
            catch (SpaceCapacityException)
            {
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.StatusCode = 503;
                context.Response.Headers.RetryAfter = "2";
                await context.Response.WriteAsJsonAsync(new { error = "space_capacity_busy" });
            }
            catch (InvalidOperationException exception) when (exception.Message is "read_snapshot_required" or "read_snapshot_expired")
            {
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.StatusCode = 409;
                await context.Response.WriteAsJsonAsync(new { error = exception.Message });
            }
            catch (Exception exception) when (exception is InvalidDataException or ArgumentException or System.Text.Json.JsonException or KeyNotFoundException)
            {
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.StatusCode = 400;
                await context.Response.WriteAsJsonAsync(new { error = "invalid_request" });
            }
        });
        AccountWebPortal.Map(app, accounts, Convert.ToBase64String(ServiceSecurity.ComputeSpkiPin(certificate)), signingKey, allowRegistration);
        AccountIdentityApi.Map(app, accounts, Convert.ToBase64String(ServiceSecurity.ComputeSpkiPin(certificate)), signingKey);
        var inbox = new GuiDiagnosticInbox(Path.Combine(root, "gui-diagnostics"));
        app.MapGet("/", () => Results.Redirect("/account"));
        app.MapGet("/health", () => Results.Json(new { status = "ok", protocol = 2 }));
        app.MapGet("/version", IndexServiceHost.Version);
        app.MapMethods("/spaces/{spaceId}/{**path}", ["GET", "HEAD", "POST", "PUT", "DELETE"], async (HttpContext context, string spaceId, string? path) =>
        {
            if (!Guid.TryParseExact(spaceId, "N", out _)) return Results.NotFound();
            var mediaTraceId = context.Request.Headers["X-Picer-Request-Id"].ToString();
            using var mediaTrace = Guid.TryParseExact(mediaTraceId, "N", out _) &&
                (path ?? "").StartsWith("api/gateway/v1/", StringComparison.Ordinal)
                ? new Picer.Core.Logging.MediaReadTrace("account-proxy", traceId: mediaTraceId) : null;
            mediaTrace?.Mark("received");
            context.Response.OnCompleted(() => { mediaTrace?.Mark("response_completed", status: context.Response.StatusCode); return Task.CompletedTask; });
            var (device, accessToken) = AccountIdentityApi.Authenticate(context, accounts, spaceId);
            mediaTrace?.Mark("authenticated");
            var relative = "/" + (path ?? "");
            if (context.Request.Method == "GET" && relative == "/health")
                return device.Allows("index.read") ? Results.Json(new { status = "ok", protocol = 2, descriptionDelta = 1 }) : Results.StatusCode(403);
            using var admission = app.Services.GetRequiredService<SpaceRequestAdmission>().TryEnter(device, relative);
            if (admission is null) { context.Response.Headers.RetryAfter = "2"; return Results.StatusCode(429); }
            if (context.Request.Method == "POST" && relative == "/api/diagnostics/v1/gui")
            {
                if (device.Kind != "gui" || !device.Allows("index.read")) return Results.StatusCode(403);
                return await inbox.ReceiveAsync(context, spaceId, device.DeviceId);
            }
            const string snapshotPrefix = "/api/sync/v2/read-snapshots/";
            const string sessionPrefix = "/api/index/v1/sessions/";
            if (context.Request.Method == "GET" && relative == "/api/index/v1/invitations")
            {
                if (!enableRelayData) return Results.NotFound();
                if (device.Kind != "index-service" || !device.Allows("relay.connect")) return Results.StatusCode(403);
                context.Response.Headers.CacheControl = "no-store";
                return Results.Json(app.Services.GetRequiredService<IndexRelayDataSessions>().Pending(device));
            }
            if (context.Request.Method == "GET" && relative.StartsWith(sessionPrefix, StringComparison.Ordinal))
            {
                if (!enableRelayData) return Results.NotFound();
                var parts = relative[sessionPrefix.Length..].Split('/');
                if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _) || !Guid.TryParseExact(parts[1], "N", out _))
                    return Results.NotFound();
                if (device.Kind is not ("gui" or "index-service")) return Results.StatusCode(403);
                if (accounts.ResolveRelayPeer(device, parts[1]) is null) return Results.NotFound();
                var serviceId = device.Kind == "gui" ? parts[1] : device.DeviceId;
                if (!app.Services.GetRequiredService<IndexRelayConnectorRegistry>().ConnectedDeviceIds(spaceId).Contains(serviceId))
                    return Results.NotFound();
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                var sessionObserver = ObserveRevocationAsync(accounts, device, lifetime);
                try { await app.Services.GetRequiredService<IndexRelayDataSessions>().ConnectAsync(context, device, parts[0], parts[1], lifetime.Token); }
                finally { await lifetime.CancelAsync(); await sessionObserver; }
                return Results.Empty;
            }
            const string relayPeerPrefix = "/api/index/v1/peers/";
            if (context.Request.Method == "GET" && relative == "/api/index/v1/peers")
            {
                context.Response.Headers.CacheControl = "no-store";
                if (device.Kind != "gui" || !device.Allows("index.read")) return Results.StatusCode(403);
                var registry = app.Services.GetRequiredService<IndexRelayConnectorRegistry>();
                var peers = registry.ConnectedDeviceIds(spaceId).Select(id => accounts.ResolveRelayPeer(device, id))
                    .OfType<RelayPeerIdentity>().ToArray();
                return Results.Json(peers);
            }
            if (context.Request.Method == "GET" && relative.StartsWith(relayPeerPrefix, StringComparison.Ordinal))
            {
                context.Response.Headers.CacheControl = "no-store";
                if (device.Kind is not ("gui" or "index-service")) return Results.StatusCode(403);
                var peer = accounts.ResolveRelayPeer(device, relative[relayPeerPrefix.Length..]);
                return peer is null ? Results.NotFound() : Results.Json(peer);
            }
            if (context.Request.Method == "POST" && relative == "/api/sync/v2/descriptions/changes")
            {
                if (!device.Allows("index.read") || device.Kind != "gui") return Results.StatusCode(403);
                await using var readLease = await pool.AcquireAsync(spaceId, context.RequestAborted);
                return await app.Services.GetRequiredService<SpaceSyncApi>().ReadDescriptionsAsync(context, readLease.Runtime, device, accessToken);
            }
            if (context.Request.Method == "POST" && relative == "/api/sync/v2/notifications")
            {
                if (!device.Allows("index.read") || device.Kind != "gui") return Results.StatusCode(403);
                await using var notificationLease = await pool.AcquireAsync(spaceId, context.RequestAborted);
                return await app.Services.GetRequiredService<SpaceSyncApi>().WaitForNotificationAsync(context,notificationLease.Runtime,device,accessToken);
            }
            if (context.Request.Method == "DELETE" && relative.StartsWith(snapshotPrefix, StringComparison.Ordinal))
            {
                if (!device.Allows("index.read")) return Results.StatusCode(403);
                app.Services.GetRequiredService<SpaceReadSnapshots>().Release(device, relative[snapshotPrefix.Length..]);
                return Results.NoContent();
            }
            if (context.Request.Method == "GET" && relative == "/api/sync/v2/metadata-changes")
            {
                if (!device.Allows("index.read")) return Results.StatusCode(403);
                await using var readLease = await pool.AcquireAsync(spaceId, context.RequestAborted);
                return await app.Services.GetRequiredService<SpaceSyncApi>().ReadMetadataChangesAsync(context, readLease.Runtime, device,accessToken);
            }
            if (context.Request.Method == "GET" && relative == "/api/sync/v2/metadata-edits")
            {
                if (!device.Allows("index.read")) return Results.StatusCode(403);
                await using var readLease = await pool.AcquireAsync(spaceId, context.RequestAborted);
                return await app.Services.GetRequiredService<SpaceSyncApi>().ReadMetadataEditsAsync(context, readLease.Runtime, device,accessToken);
            }
            if (context.Request.Method=="GET" && relative=="/api/sync/v2/metadata-edit-page")
            {
                if (!device.Allows("index.read")) return Results.StatusCode(403);
                await using var readLease=await pool.AcquireAsync(spaceId,context.RequestAborted);
                return await app.Services.GetRequiredService<SpaceSyncApi>().ReadMetadataEditPageAsync(context,readLease.Runtime,device,accessToken);
            }
            if (SpacePurgeApi.Target(context.Request.Method, relative) is { } purge)
            {
                if (!device.Allows("index.purge")) return Results.StatusCode(403);
                await using var purgeLease = await pool.AcquireAsync(spaceId, context.RequestAborted);
                return await app.Services.GetRequiredService<SpacePurgeApi>().InvokeAsync(context, purgeLease.Runtime, device, accessToken, purge.Kind, purge.Id);
            }
            if (context.Request.Method == "POST" && relative is "/api/sync/v2/publishers" or "/api/sync/v2/rebaseline" or "/api/sync/v2/batches" or "/api/sync/v2/source-bindings" or "/api/sync/v2/identity-offers" or "/api/sync/v2/identity-adoptions" or "/api/sync/v2/inspections" or "/api/sync/v2/inspections/read" or "/api/sync/v2/inspections/cancel" or "/api/sync/v2/inspections/receipt" or "/api/sync/v2/metadata-conflicts" or "/api/sync/v2/metadata-conflicts/resolve" or "/api/sync/v2/archived-operations" or "/api/sync/v2/conflict-resolutions" or "/api/sync/v2/metadata-operation-states" or "/api/sync/v2/video-ownership-reviews" or "/api/sync/v2/video-ownership-reviews/resolve" or "/api/sync/v1/metadata-edits" or "/api/sync/v1/face-review-decisions"
                or "/api/sync/v2/catalog-retirements/apply" or "/api/sync/v2/catalog-retirements/read"
                or "/api/sync/v2/catalog-conflicts" or "/api/sync/v2/catalog-conflicts/resolve"
                or "/api/sync/v2/catalog-retirements/compact"
                or "/api/sync/v2/media-reference"
                or "/api/sync/v2/people/confirm-new" or "/api/sync/v2/people/confirm-new-video-durable"
                or "/api/sync/v2/people/undo-new-video-durable"
                or "/api/sync/v2/people/classify" or "/api/sync/v2/people/undo-classification"
                or "/api/sync/v2/people/classify-durable" or "/api/sync/v2/people/undo-classification-durable"
                or "/api/sync/v2/catalog/edit-durable"
                or "/api/sync/v2/descriptions"
                or "/api/sync/v2/descriptions/batch"
                or "/api/sync/v2/classification-results" or "/api/sync/v2/classification-results/read"
                or "/api/sync/v2/training-applications"
                or "/api/sync/v2/catalog-retirements/acknowledge" or "/api/sync/v2/catalog-retirements/completions" or "/api/sync/v2/catalog-retirements/complete")
            {
                if (!device.Allows("index.write")) return Results.StatusCode(403);
                await using var writeLease = await pool.AcquireAsync(spaceId, context.RequestAborted);
                return await app.Services.GetRequiredService<SpaceSyncApi>().InvokeAsync(context, relative, writeLease.Runtime, device, accessToken);
            }
            var scope = SpaceRoutePermissions.RequiredScope(context.Request.Method, relative);
            if (scope is null || !device.Allows(scope)) return Results.StatusCode(403);
            if (scope == "relay.connect")
            {
                if (relative != "/api/index/v1/connect" || device.Kind != "index-service") return Results.StatusCode(403);
                using var connectorLifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                var revocationObserver = ObserveRevocationAsync(accounts, device, connectorLifetime);
                try
                {
                    await app.Services.GetRequiredService<IndexRelayConnectorRegistry>()
                        .ConnectAsync(context, device, connectorLifetime.Token, enableRelayData ? app.Services.GetRequiredService<IndexRelayDataSessions>() : null);
                    return Results.Empty;
                }
                finally
                {
                    await connectorLifetime.CancelAsync();
                    await revocationObserver;
                }
            }
            await using var lease = await pool.AcquireAsync(spaceId, context.RequestAborted);
            mediaTrace?.Mark("runtime_acquired");
            if (lease.Runtime.Purging) { context.Response.Headers.RetryAfter = "2"; return Results.StatusCode(503); }
            if (relative == "/api/gateway/v1/changes" || context.Request.Headers.ContainsKey("X-Picer-Read-Snapshot"))
            {
                using var database = lease.Runtime.OpenDatabase();
                var snapshots = app.Services.GetRequiredService<SpaceReadSnapshots>();
                if (relative == "/api/gateway/v1/changes")
                {
                    var change = await context.Request.ReadFromJsonAsync<Picer.Core.Gateway.GatewayChangeRequest>(context.RequestAborted) ?? throw new ArgumentException();
                    return Results.Json(snapshots.ReadChanges(database, device, change, () => lease.Runtime.Purging));
                }
                var catalog = snapshots.ReadCatalog(database, device, context.Request.Headers["X-Picer-Read-Snapshot"].ToString(), relative,
                    context.Request.Query);
                return catalog is Picer.Core.Gateway.GatewayMetadata metadata
                    ? MetadataTransferResults.Create(context, metadata) : Results.Json(catalog);
            }
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted,
                scope == "source.serve" ? CancellationToken.None : lease.Runtime.DataLifetime);
            if (scope != "source.serve") cancellation.CancelAfter(scope == "media.read" ? TimeSpan.FromMinutes(30) : TimeSpan.FromMinutes(5));
            var observer = ObserveRevocationAsync(accounts, device, cancellation);
            try
            {
                if (scope == "source.serve")
                {
                    if (device.Kind != "agent") return Results.StatusCode(403);
                    if (!context.WebSockets.IsWebSocketRequest) return Results.BadRequest();
                    await app.Services.GetRequiredService<SpaceWebSocketRelay>().RelayAsync(context, lease.Runtime, device, relative, cancellation.Token);
                    return Results.Empty;
                }
                var query = context.Request.QueryString;
                if (scope is "thumb.read" or "media.read")
                {
                    using var database = lease.Runtime.OpenDatabase();
                    var agent = SpaceSourceRouting.Resolve(database, relative);
                    query = QueryString.Create(context.Request.Query.Where(item => !item.Key.Equals("agentId", StringComparison.OrdinalIgnoreCase)))
                        .Add("agentId", agent ?? "unbound-source");
                }
                else if (relative.StartsWith("/api/service/v1/classification/process/", StringComparison.Ordinal) ||
                         relative.StartsWith("/api/service/v1/clip/", StringComparison.Ordinal))
                {
                    using var database = lease.Runtime.OpenDatabase();
                    var agent = SpaceSourceRouting.ResolveUniqueAgent(database);
                    if (agent is not null)
                        query = QueryString.Create(context.Request.Query.Where(item => !item.Key.Equals("agentId", StringComparison.OrdinalIgnoreCase)))
                            .Add("agentId", agent);
                }
                using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), relative + query);
                mediaTrace?.Mark("source_resolved");
                var analysisTrace = context.Request.Headers["X-Picer-Request-Id"].ToString();
                if (Guid.TryParseExact(analysisTrace, "N", out _)) request.Headers.Add("X-Picer-Request-Id", analysisTrace);
                if (relative.StartsWith("/api/service/v1/classification/v2/", StringComparison.Ordinal))
                    request.Headers.Add("X-Picer-Classification-Actor", Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(device)));
                if (context.Request.ContentLength > 0 || context.Request.Headers.TransferEncoding.Count > 0)
                {
                    request.Content = new StreamContent(context.Request.Body);
                    if (context.Request.ContentType is { } contentType) request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                }
                foreach (var name in new[] { "Range", "If-Range", "If-Match", "If-None-Match", "If-Modified-Since", "Accept", Picer.Core.Gateway.MetadataTransfer.RequestHeader })
                    if (context.Request.Headers.TryGetValue(name, out var value)) request.Headers.TryAddWithoutValidation(name, value.ToArray());
                using var response = await lease.Runtime.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                mediaTrace?.Mark("upstream_headers", response.Content.Headers.ContentLength ?? 0, (int)response.StatusCode);
                context.Response.StatusCode = (int)response.StatusCode;
                foreach (var name in new[] { "ETag", "Accept-Ranges", "Content-Range", "Content-Type", "Content-Length", "Last-Modified", "Retry-After", "X-Picer-Media-Streaming", "X-Picer-Analysis-Input", Picer.Core.Gateway.MetadataTransfer.ResponseHeader, "Server-Timing", "Cache-Control" })
                {
                    if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                        context.Response.Headers[name] = values.ToArray();
                }
                if (!HttpMethods.IsHead(context.Request.Method)) await response.Content.CopyToAsync(context.Response.Body, cancellation.Token);
                mediaTrace?.Mark("body_forwarded");
                return Results.Empty;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { context.Abort(); return Results.Empty; }
            finally { await cancellation.CancelAsync(); await observer; }
        });
        app.Lifetime.ApplicationStopped.Register(signingKey.Dispose);
        return new(app, accounts, certificate);
    }

    private static async Task ObserveRevocationAsync(AccountStore accounts, AuthorizedDevice device, CancellationTokenSource cancellation)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            while (await timer.WaitForNextTickAsync(cancellation.Token))
                if (!accounts.IsAuthorizationCurrent(device)) { await cancellation.CancelAsync(); return; }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch { await cancellation.CancelAsync(); }
    }
}

public static class SpaceRoutePermissions
{
    public static string? RequiredScope(string method, string path)
    {
        if (method == "GET" && path == "/api/index/v1/connect") return "relay.connect";
        if (method == "GET" && (path == "/api/agent/v1/connect" ||
            path.StartsWith("/api/agent/v1/media/", StringComparison.Ordinal) && path[20..] is { Length: 64 } ticket && ticket.All(Uri.IsHexDigit)))
            return "source.serve";
        if (method == "GET" && path == "/health") return "index.read";
        if (method == "POST" && path == "/api/sync/v2/descriptions/changes") return "index.read";
        if (method == "GET" && path == "/api/sync/v1/metadata-edits") return "index.read";
        if (method == "POST" && path == "/api/ai/v1/chat/stream") return "analysis.run";
        if (method == "POST" && path == "/api/gateway/v1/analysis-input") return "analysis.run";
        if (method == "POST" && path is "/api/service/v1/clip/text" or "/api/service/v1/clip/image") return "analysis.run";
        if (method == "POST" && path == "/api/service/v1/classification/clustering/settings") return "index.write";
        if (method == "POST" && path == "/api/service/v1/scenes/edit") return "index.write";
        if (method == "POST" && path is "/api/sync/v2/descriptions" or "/api/sync/v2/descriptions/batch") return "index.write";
        if (method == "POST" && path is "/api/sync/v2/classification-results" or "/api/sync/v2/classification-results/read") return "index.write";
        if (method == "POST" && path == "/api/service/v1/faces/organize") return "index.write";
        if (method == "POST" && path == "/api/service/v1/faces/candidate/remove") return "index.write";
        if (method == "POST" && path == "/api/service/v1/faces/training/apply") return "index.write";
        if (method == "POST" && path == "/api/service/v1/faces/model-settings") return "index.write";
        if (method == "POST" && path == "/api/service/v1/faces/training/apply-learned") return "index.write";
        if (method == "POST" && path is "/api/service/v1/classification/confirm" or "/api/service/v1/classification/reject"
            or "/api/service/v1/classification/remove" or "/api/service/v1/classification/restore" or "/api/service/v1/classification/correct")
            return "index.write";
        if (path.StartsWith("/api/service/v1/classification/v2/", StringComparison.Ordinal))
        {
            if (method == "GET" || method == "POST" && path.EndsWith("/browse", StringComparison.Ordinal)) return "index.read taxonomy.read";
            if (method == "POST" && (path.EndsWith("/proposals/review", StringComparison.Ordinal) || path.EndsWith("/taxonomy/edit", StringComparison.Ordinal))) return "taxonomy.manage";
            if (method == "POST" && (path.EndsWith("/configuration", StringComparison.Ordinal) || path.EndsWith("/decisions", StringComparison.Ordinal))) return "index.write";
            if (method == "POST" && path.EndsWith("/proposals/accept-and-match", StringComparison.Ordinal)) return "analysis.run taxonomy.manage";
            if (method == "POST" && path.EndsWith("/clusters", StringComparison.Ordinal)) return "analysis.run taxonomy.propose";
            return method == "POST" ? "analysis.run" : null;
        }
        if (path.StartsWith("/api/service/v1/classification/", StringComparison.Ordinal))
            return method == "GET" ? "index.read" : method == "POST" ? "analysis.run" : null;
        var serviceParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (serviceParts.Length == 5 && serviceParts[0] == "api" && serviceParts[1] == "service" &&
            serviceParts[2] == "v1" && long.TryParse(serviceParts[4], out var serviceMediaId) && serviceMediaId > 0)
        {
            if (method == "GET" && serviceParts[3] is "video-probe" or "video-audio") return "media.read";
            if (method == "POST" && serviceParts[3] is "video-keyframes" or "video-transcribe" or "video-people") return "analysis.run";
        }
        // The standalone token-mode service always served these AI/model routes. Without an
        // explicit mapping every unmatched POST falls through to null and the account host
        // answers 403, which silently disabled video people analysis, voice, VL and the
        // training relay for account-mode deployments.
        if (method == "POST" && path is "/api/service/v1/asr" or "/api/service/v1/tts" or "/api/service/v1/tts/stream"
            or "/api/service/v1/vl" or "/api/service/v1/vl/stream") return "analysis.run";
        if (method == "POST" && path.StartsWith("/api/service/v1/face/", StringComparison.Ordinal)) return "analysis.run";
        if (path.StartsWith("/api/service/v1/training/api/face-training/", StringComparison.Ordinal)) return "analysis.run";
        if (method == "GET")
        {
            var videoKeyframeParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (videoKeyframeParts.Length == 6 && videoKeyframeParts[0] == "api" && videoKeyframeParts[1] == "gateway" &&
                videoKeyframeParts[2] == "v1" && videoKeyframeParts[3] == "videos" && videoKeyframeParts[5] == "details" &&
                long.TryParse(videoKeyframeParts[4], out var detailsVideoId) && detailsVideoId > 0) return "index.read";
            if (videoKeyframeParts.Length == 5 && videoKeyframeParts[0] == "api" && videoKeyframeParts[1] == "gateway" &&
                videoKeyframeParts[2] == "v1" && videoKeyframeParts[3] == "video-keyframes" &&
                long.TryParse(videoKeyframeParts[4], out var keyframeId) && keyframeId > 0) return "media.read";
            if (videoKeyframeParts.Length == 7 && videoKeyframeParts[0] == "api" && videoKeyframeParts[1] == "gateway" &&
                videoKeyframeParts[2] == "v1" && videoKeyframeParts[3] == "video-keyframes" && videoKeyframeParts[4] == "by-video" &&
                long.TryParse(videoKeyframeParts[5], out var videoId) && videoId > 0 &&
                int.TryParse(videoKeyframeParts[6], out var ordinal) && ordinal >= 0) return "media.read";
        }
        if (method == "POST" && path == "/api/gateway/v1/media-lease") return "media.read";
        var mediaParts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (method is "GET" or "HEAD" && mediaParts.Length == 6 && mediaParts[0] == "api" && mediaParts[1] == "gateway" &&
            mediaParts[2] == "v1" && mediaParts[3] == "assets" && mediaParts[4] is "images" or "videos" &&
            long.TryParse(mediaParts[5], out var mediaId) && mediaId > 0) return "media.read";
        if (method == "POST" && path is "/api/gateway/v1/search" or "/api/gateway/v1/changes" or "/api/gateway/v1/video-search") return "index.read";
        if (method != "GET") return null;
        var components = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (components.Length is < 4 or > 5 || components[0] != "api" || components[1] != "gateway" || components[2] != "v1") return null;
        if (components.Length == 5 && (!long.TryParse(components[4], out var id) || id <= 0)) return null;
        return components[3] switch
        {
            "images" or "videos" => "index.read",
            "directories" when components.Length == 4 => "index.read",
            "thumbs" or "face-thumbs" or "video-thumbs" when components.Length == 5 => "thumb.read",
            "previews" or "video-keyframes" when components.Length == 5 => "media.read",
            "sources" or "metadata" or "tags" or "albums" or "people" or "browser-metadata" or "directory-classification" when components.Length == 4 => "index.read",
            _ => null
        };
    }
}
