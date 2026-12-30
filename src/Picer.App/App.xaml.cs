using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Picer.App.Infrastructure;
using Picer.App.Services;
using Picer.App.ViewModels;
using Picer.Core.Diagnostics;

namespace Picer.App;

public partial class App : Application
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    private MainViewModel? _mainViewModel;
    private readonly CancellationTokenSource _coldStartSyncCts = new();
    private Task? _coldStartSync;
    private int _coldStartSyncStarted;
    private int _legacyKeyframeMigrationStarted;
    private static readonly string LogPath = Path.Combine(AppPaths.DataRoot, "logs", "crash.log");
    private static readonly object CrashLogLock = new();
    private static string? _lastCrashFingerprint;
    private static DateTime _lastCrashUtc;

    protected override void OnStartup(StartupEventArgs e)
    {
        var startupTimestamp = Stopwatch.GetTimestamp();
        base.OnStartup(e);
        // Use one stable shell identity across unpacked builds and the installer.
        // Set it before the first window is shown so the taskbar can resolve
        // Picer.App.exe's embedded icon instead of retaining a stale path entry.
        _ = SetCurrentProcessExplicitAppUserModelID("Picer.Desktop");

        var waitIndex = Array.IndexOf(e.Args, "--wait-for-pid");
        if (waitIndex >= 0 && waitIndex + 1 < e.Args.Length && int.TryParse(e.Args[waitIndex + 1], out var previousProcessId))
        {
            try { using var previous = Process.GetProcessById(previousProcessId); previous.WaitForExit(30000); } catch (ArgumentException) { }
        }

        try { DataProtectionService.ApplyPendingMigrationIfAny(); DataProtectionService.ApplyPendingRestoreIfAny(); }
        catch (Exception ex)
        {
            MessageBox.Show($"应用待处理恢复失败：{ex.Message}\n原数据未被删除，可从恢复快照处理。", "Picer 恢复失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            LogCrash("AppDomain.UnhandledException", ex);
        };

        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash("TaskScheduler.UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        LogInfo("=== Picer 启动 ===");
        LogInfo($"工作目录: {Directory.GetCurrentDirectory()}");
        LogInfo($".NET 版本: {Environment.Version}");

        try
        {
            if (AppPaths.RequiresAccountSignIn())
            {
                // An unfinished/forgotten pairing is a recoverable startup state,
                // not a database initialization failure. No service is opened yet.
                LogInfo("启动等待照片空间连接");
                var previousShutdownMode = ShutdownMode;
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                bool connected;
                try
                {
                    var connection = new Views.AccountConnectionWindow(AppPaths.AccountCredentialPath, false)
                    { WindowStartupLocation = WindowStartupLocation.CenterScreen };
                    connected = connection.ShowDialog() == true;
                }
                finally { ShutdownMode = previousShutdownMode; }
                if (!connected) { Shutdown(0); return; }
            }
            LogInfo("正在初始化 AppServices...");
            AppServices.Initialize();
            LogInfo($"AppServices 初始化完成；serviceMode={AppServices.ServiceMode}; syncClient={(AppServices.SyncClient is null ? "未配置" : "已配置")}; gateway={AppServices.Gateway.GetType().Name}");
        }
        catch (Exception ex)
        {
            LogCrash("AppServices.Initialize 失败", ex);
            var detail = ex.Message switch
            {
                "database_upgrade_requires_closed_instances" or "database_upgrade_requires_closed_database_wal_shm" or "database_startup_busy_close_other_instances"
                    => "索引需要升级。请关闭其他 Picer 窗口和使用该索引的服务，再重新启动；程序会先自动备份索引。",
                "database_schema_newer_than_application" => "此索引由更新版本的 Picer 创建，请使用相同或更新版本打开。",
                "database_migration_integrity_failed" or "database_migration_foreign_keys_failed"
                    => "索引升级校验未通过，原索引和迁移前备份已保留。请查看日志后再处理。",
                _ => ex.Message
            };
            MessageBox.Show($"初始化失败：{detail}\n\n详见 {LogPath}", "Picer",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
            return;
        }

        try
        {
            LogInfo("正在创建 ViewModel...");
            if (AppServices.ServiceMode)
                LogInfo("service 模式：将在后台同步远程索引镜像");
            var peopleViewModel = new PeopleViewModel(
                AppServices.Db, AppServices.People, AppServices.VisionRepository,
                AppServices.VisionAnalysis, AppServices.FaceThumbnails, AppServices.FaceSuggestions,
                AppServices.UnknownFaceClusters, AppServices.VisionUnavailableReason,
                AppServices.Gateway as Picer.Core.Gateway.IMediaAssetGateway, AppServices.GetClientServices());
            _mainViewModel = new MainViewModel(AppServices.Db, AppServices.Index, AppServices.Geocoder, peopleViewModel, AppServices.GetClientServices());
            LogInfo("ViewModel 创建完成");

            LogInfo("正在创建 MainWindow...");
            var window = new MainWindow(_mainViewModel);
            window.Title = AppServices.ServiceMode
                ? $"Picer - 图片管理（远程：{AppServices.ServiceAddress ?? "服务"}）"
                : "Picer - 图片管理（本地）";
            MainWindow = window;
            window.Show();
            if (AppServices.ServiceMode)
            {
                // Resolving the source machine's allow-listed roots can open a
                // large local index database. Never perform that startup I/O
                // on the WPF dispatcher; the shell should remain interactive
                // while the resident agent refreshes its configuration.
                _ = Task.Run(StartConfiguredMediaAgent);
            }
            // A remote client is a read/mirror consumer. Publishing the local
            // evaluation snapshot here needlessly scans thousands of faces and
            // competes with mirror bootstrap, making the remote tree appear
            // empty. Only the authoritative local client publishes it.
            if (!AppServices.ServiceMode)
                _ = peopleViewModel.PublishEvaluationSnapshotForPlatformAsync();
            PicerEventSource.Log.StartupStage("shell-visible", Stopwatch.GetElapsedTime(startupTimestamp).TotalMilliseconds);
            LogInfo("MainWindow 已显示");
        }
        catch (Exception ex)
        {
            LogCrash("启动窗口失败", ex);
            MessageBox.Show($"启动失败：{ex.Message}\n\n详见 {LogPath}", "Picer",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    internal void StartColdStartSynchronizationAfterInitialLoad()
    {
        // First-page reads and cold mirror bootstrap use the same SQLite DB.
        // Starting both at once can starve the initial catalog reads for minutes.
        if (Interlocked.Exchange(ref _coldStartSyncStarted, 1) != 0) return;
        if (AppServices.TrainingServiceEndpoint is { Length: > 0 } endpoint)
            _ = Task.Run(async () =>
            {
                try
                {
                    var recovery = new Picer.Core.People.TrainingJobRecoveryService(AppServices.VisionRepository,
                        AppServices.CreateTrainingSubmissionService, endpoint);
                    var tasks = await recovery.ResumeAsync(_coldStartSyncCts.Token).ConfigureAwait(false);
                    LogInfo($"已恢复后台训练任务监控：{tasks.Count} 个");
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (Exception exception) { LogInfo($"训练任务监控暂未恢复，类型={exception.GetType().Name}"); }
            });
        if (AppServices.ContinuousSyncEnabled &&
            (AppServices.ServiceMode || AppServices.SyncClient is not null || AppServices.LocalSpaceSyncConfigured))
            _coldStartSync = Task.Run(() => ColdStartSynchronizationAsync(_coldStartSyncCts.Token));
    }

    internal void StartLegacyRemoteKeyframeMigrationAfterInitialLoad()
    {
        if (!AppServices.ServiceMode || Interlocked.Exchange(ref _legacyKeyframeMigrationStarted, 1) != 0)
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                var client = AppServices.GetClientServices();
                var metadata = await UiWork.ReadSnapshotAsync("RemoteKeyframeCache.StartupMigrationMetadata", AppServices.Db, database =>
                {
                    var repository = new Picer.Core.Video.VideoRepository(database);
                    return repository.GetAll().ToDictionary(video => video.Id,
                        video => (video, repository.GetKeyframes(video.Id, existingOnly: false).ToArray()));
                }, _coldStartSyncCts.Token).ConfigureAwait(false);

                if (metadata.Count == 0 || metadata.Values.All(entry => entry.Item2.Length == 0))
                {
                    LogInfo("Legacy remote keyframe cache migration deferred; reason=video metadata unavailable");
                    Interlocked.Exchange(ref _legacyKeyframeMigrationStarted, 0);
                    return;
                }

                LogInfo($"Legacy remote keyframe cache migration started; videos={metadata.Count}; frames={metadata.Values.Sum(entry => entry.Item2.Length)}");
                var result = await RemoteKeyframeAssets.MigrateLegacyCacheAsync(client, metadata, _coldStartSyncCts.Token).ConfigureAwait(false);
                LogInfo($"Legacy remote keyframe cache migration completed; migrated={result.Migrated}; discarded={result.Discarded}; failed={result.Failed}");
            }
            catch (Exception exception)
            {
                Interlocked.Exchange(ref _legacyKeyframeMigrationStarted, 0);
                LogCrash("Legacy remote keyframe cache migration failed", exception);
            }
        });
    }

    private static void StartConfiguredMediaAgent()
    {
        try
        {
            if (AppPaths.LoadIndexBackend().DeviceAuthentication)
            {
                StartBoundAccountMediaAgent();
                return;
            }
            LogInfo("正在后台同步 MediaAgent 授权源目录并刷新单实例代理");
            var settings = MediaAgentController.Load();
            if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.ServiceIp))
            {
                LogInfo($"远程模式未启用原图代理，跳过 MediaAgent 自动启动；enabled={settings.Enabled}; serviceIpConfigured={!string.IsNullOrWhiteSpace(settings.ServiceIp)}");
                return;
            }
            LogInfo("MediaAgent 启动：正在从镜像索引解析本机可代理源目录");
            var mirroredSources = UiWork.RunDatabaseAsync("MediaAgent.ResolveMirroredRoots", AppServices.Db.GetSources)
                .GetAwaiter().GetResult();
            var roots = mirroredSources.Select(source => source.Path).Where(Directory.Exists).ToArray();
            // A service-mode client normally owns only remote-mirror.db. If
            // this machine is also the source host, recover the real source
            // roots from its local index so the agent can serve media.
            if (roots.Length == 0 && File.Exists(AppPaths.DbPath))
            {
                LogInfo("MediaAgent 启动：镜像索引没有本机可用目录，检查本机权威索引");
                using var localDb = new Picer.Core.Data.PicerDatabase(AppPaths.DbPath);
                roots = localDb.GetSources().Select(source => source.Path).Where(Directory.Exists).ToArray();
            }
            roots = roots.Concat(MediaAgentController.LoadRepairRoots()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (roots.Length == 0)
            {
                LogInfo($"远程模式未找到可代理的本地源目录，跳过 MediaAgent 自动启动；mirroredSourceCount={mirroredSources.Count}; dataDbExists={File.Exists(AppPaths.DbPath)}");
                return;
            }
            LogInfo($"MediaAgent 启动：解析到本机授权根目录；count={roots.Length}");
            if (MediaAgentController.Start(settings.ServiceIp, MediaAgentController.ResolveToken(),
                    MediaAgentController.ResolveSpkiPin(), roots))
                LogInfo($"远程模式已自动启动 MediaAgent：service={settings.ServiceIp}; roots={roots.Length}");
            else
                LogInfo("远程模式无法启动 MediaAgent：程序不完整或启动后退出，请查看代理启动日志");
        }
        catch (Exception exception)
        {
            LogCrash("远程模式启动 MediaAgent 失败", exception);
        }
    }

    private static void StartBoundAccountMediaAgent()
    {
        var binding = MediaAgentController.LoadAccountBinding();
        if (binding is null || binding.Sources is null || binding.Sources.Count == 0 ||
            !File.Exists(AppPaths.AgentCredentialPath) || !File.Exists(AppPaths.AccountCredentialPath)) return;
        var owner = new Picer.Core.Identity.WindowsDeviceCredentialStore(AppPaths.AccountCredentialPath).Load();
        var agent = new Picer.Core.Identity.WindowsDeviceCredentialStore(AppPaths.AgentCredentialPath).Load();
        if (owner.Session is null || agent.Session is null ||
            owner.ServiceId != binding.ServiceId || agent.ServiceId != binding.ServiceId ||
            owner.Session.AccountId != binding.AccountId || agent.Session.AccountId != binding.AccountId ||
            owner.Session.SpaceId != binding.SpaceId || agent.Session.SpaceId != binding.SpaceId ||
            owner.Session.GrantId != binding.OwnerGrantId || agent.Session.GrantId != binding.AgentGrantId) return;
        var sources = UiWork.RunDatabaseAsync("MediaAgent.ResolveAccountRoots", AppServices.Db.GetSources)
            .GetAwaiter().GetResult().ToDictionary(source => source.Id, source => Path.GetFullPath(source.Path));
        if (binding.Sources.Any(entry => !sources.TryGetValue(entry.Key, out var current) ||
            !string.Equals(current, entry.Value, StringComparison.OrdinalIgnoreCase))) return;
        var roots = binding.Sources.Values.Where(Directory.Exists).ToArray();
        if (roots.Length != binding.Sources.Count) return;
        if (MediaAgentController.Start(agent.Origin, "", agent.SpkiPin, roots, AppPaths.AgentCredentialPath))
            LogInfo($"账户来源 MediaAgent 已恢复；roots={roots.Length}");
        else LogInfo("账户来源 MediaAgent 恢复失败；请检查代理组件和授权状态");
    }

    /// <summary>
    /// Keeps a service-mode client up to date after the initial bootstrap. The
    /// mirror is deliberately refreshed off the UI thread; a failed poll is
    /// isolated and retried on the next interval so a temporary network or
    /// SQLite lock never takes down the shell.
    /// </summary>
    private async Task ColdStartSynchronizationAsync(CancellationToken cancellationToken)
    {
        Picer.Core.Identity.SpaceNotification? notificationBaseline=null;
        LogInfo($"索引冷启动同步 pass 开始；mode={(AppServices.ServiceMode ? "remote" : "local")}");
        try
        {
            notificationBaseline=await AppServices.CaptureSpaceNotificationBaselineAsync(cancellationToken).ConfigureAwait(false);
            if (AppServices.ServiceMode)
            {
                var published = await SyncRemoteMirrorInBackgroundAsync(cancellationToken).ConfigureAwait(false);
                if (published)
                {
                    LogInfo("索引冷启动同步 pass 完成");
                    return;
                }
            }
            if (await SyncReplicationInBackgroundAsync(cancellationToken).ConfigureAwait(false))
                LogInfo("索引冷启动同步 pass 完成");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogInfo("索引冷启动同步已取消；checkpoint 已保留");
        }
        catch (Exception exception)
        {
            LogSyncFailure("ColdStart", exception);
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                AppServices.ResumeRemoteMirrorReconciliation();
                AppServices.StartSpaceNotifications(async () =>
                {
                    if (_mainViewModel is not null)
                        await _mainViewModel.RefreshFromRemoteMirrorAsync(localSourceUpdate: !AppServices.ServiceMode);
                },notificationBaseline);
            }
        }
    }

    private async Task<bool> SyncReplicationInBackgroundAsync(CancellationToken cancellationToken)
    {
        if (!AppServices.ContinuousSyncEnabled) return true;
        // Publish the local user's committed changes once. The publisher
        // checkpoint makes this idempotent; unchanged media/metadata produces
        // no network writes. Notification reconnect backoff never schedules a
        // periodic full-library scan.
        try
        {
            await AppServices.SyncLocalChangesToRemoteAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception exception)
        {
            LogSyncFailure(AppServices.ServiceMode ? "SpaceEdits" : "LocalPublication", exception);
            return false;
        }
        // Only the service-mode mirror represents the aggregate photo space.
        // A local database must use its publisher-scoped download channel;
        // pulling the legacy whole-space mirror here could import another
        // device's private source records.
    }

    private async Task<bool> SyncRemoteMirrorInBackgroundAsync(CancellationToken cancellationToken = default)
    {
        if (AppServices.IsDescriptionRunning)
        {
            LogInfo("Remote mirror sync deferred while directory description is running");
            return false;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // A cold pass includes network download and several bounded database
            // phases. Do not spend the whole pass budget on the large metadata body.
            var hadBaseline = AppServices.HasAccountMirrorBaseline();
            timeout.CancelAfter(TimeSpan.FromMinutes(30));
            await AppServices.SyncRemoteMirrorAsync(timeout.Token, requireMetadataSync: true);
            if (_mainViewModel is not null)
            {
                await _mainViewModel.RefreshFromRemoteMirrorAsync(refreshFaceSelectors: AppServices.ServiceMode);
                // SQLite readers can briefly retain the pre-commit snapshot when
                // the metadata batch finishes on a background connection. Re-read
                // once after the commit boundary so the tree never remains partial.
                await Task.Delay(250, timeout.Token);
                await _mainViewModel.RefreshFromRemoteMirrorAsync();
            }
            StartLegacyRemoteKeyframeMigrationAfterInitialLoad();
            LogInfo("远程索引镜像同步完成");
            return hadBaseline;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogInfo("远程索引镜像同步已取消，保留已同步内容");
        }
        catch (OperationCanceledException)
        {
            LogInfo("远程索引镜像同步超时，保留已同步内容");
            AppServices.QueueRemoteMirrorReconciliation("cold start mirror timeout");
        }
        catch (Exception exception)
        {
            LogSyncFailure("RemoteMirror", exception);
            AppServices.QueueRemoteMirrorReconciliation("cold start mirror failure");
        }
        return false;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogInfo("=== Picer 退出 ===");
        _coldStartSyncCts.Cancel();
        try { _coldStartSync?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _coldStartSyncCts.Dispose();
        _mainViewModel?.Dispose();
        AppServices.Shutdown();
        base.OnExit(e);
    }

    private static void LogSyncFailure(string operation, Exception error)
    {
        var issue = Picer.Core.Identity.MirrorFailure.From(error, Picer.Core.Identity.MirrorStage.Idle, Guid.Empty, 0).Issue;
        Picer.Core.Logging.AppLogger.Warn($"Background sync operation={operation}; issue={issue}; type={error.GetType().Name}");
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            var fingerprint = $"{source}|{ex?.GetType().FullName}|{ex?.StackTrace?.Split('\n').FirstOrDefault()}";
            lock (CrashLogLock)
            {
                var now = DateTime.UtcNow;
                if (fingerprint == _lastCrashFingerprint && now - _lastCrashUtc < TimeSpan.FromSeconds(10)) return;
                _lastCrashFingerprint = fingerprint;
                _lastCrashUtc = now;
                var dir = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                TrimOversizedCrashLog();
                var msg = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] CRASH: {source}\n{ex}\n\n";
                File.AppendAllText(LogPath, msg);
                Debug.Write(msg);
            }
        }
        catch { }
    }

    private static void LogInfo(string message)
    {
        var dir = Path.GetDirectoryName(LogPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        lock (CrashLogLock)
        {
            TrimOversizedCrashLog();
            var msg = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] INFO: {message}\n";
            File.AppendAllText(LogPath, msg);
            Debug.Write(msg);
        }
    }

    private static void TrimOversizedCrashLog()
    {
        if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 20 * 1024 * 1024)
            File.Delete(LogPath);
    }
}
