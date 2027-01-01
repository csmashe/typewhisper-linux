using Avalonia;
using Avalonia.Logging;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using System.Net.Sockets;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Cli;
using TypeWhisper.Linux.Cli.Commands;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Plugins.TranscriptionWorkers;
using TypeWhisper.Linux.Services.UserData;

namespace TypeWhisper.Linux;

public static class Program
{
    // Boot-time profiling stopwatch. BootTrace.Stage(name) writes "+Xms: name";
    // lightweight enough to leave on in release builds.
    public static readonly Stopwatch BootStopwatch = Stopwatch.StartNew();
    /// <summary>Why the data in <c>~/TypeWhisper</c> stays there unused, if it does.</summary>
    internal static string? MisplacedProfileWarning { get; private set; }

    public static ServiceProvider Services { get; private set; } = null!;
    // Root the advisory lock through all teardown, including service disposal.
    // Linux releases it on process exit (also on a crash). It is close-on-exec.
    internal static GuiInstance? Instance { get; private set; }

    public static bool StartMinimized { get; private set; }

    /// <summary>The <c>--page</c> destination for this launch, when it starts the GUI itself.</summary>
    internal static SettingsPage? StartPage { get; private set; }

    /// <summary>The data file that canceled startup; <see cref="App" /> then only shows a message about it.</summary>
    internal static (string Path, string? UiLanguage)? UnreadableFile { get; private set; }

    public static int Main(string[] args)
    {
        // A worker runs one local engine for the app that started it: no profile setup, no UI,
        // and its diagnostics go to stderr, which the app keeps for crash reports.
        if (TranscriptionWorkerServer.IsWorkerInvocation(args))
        {
            Trace.Listeners.Add(new ConsoleTraceListener(useErrorStream: true));
            return TranscriptionWorkerServer.Run(args);
        }

        var relaunched = AppRelauncher.WaitForPreviousInstance();

        if (!Path.IsPathRooted(TypeWhisperEnvironment.BasePath))
        {
            return ReportUnusableDataFolder("HOME is not an absolute path.");
        }

        // A profile that still has to move is moved below, once no running instance can be using it.
        // Until then the data folder must not be created, or the move would never happen.
        var misplacedProfile = MisplacedProfile.Find(TypeWhisperEnvironment.BasePath);
        var canMoveProfile = misplacedProfile is { Obstacle: null };
        if (canMoveProfile)
        {
            SocketPathResolver.UnmovedProfileFolder = misplacedProfile!.Folder;
        }
        else if (!TryCreateDataFolder())
        {
            return 1;
        }

        var action = CommandLineParser.Parse(args, relaunched);
        StartMinimized = action.StartMinimized;
        StartPage = action.Page;

        // ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
        switch (action.Kind)
        {
            case CliActionKind.PrintHelp:
                Console.Write(CommandLineParser.UsageText);
                return 0;

            case CliActionKind.Invalid:
                Console.Error.WriteLine($"typewhisper: {action.ErrorMessage}");
                Console.Error.Write(CommandLineParser.UsageText);
                return 2;

            case CliActionKind.Record:
                return RecordCommand.Run(action.RecordVerb!); // RecordVerb is always non-null here

            case CliActionKind.Status:
                return StatusCommand.Run();

            case CliActionKind.BareToggle:
            case CliActionKind.LaunchGui:
                break; // fall through to single-instance handling + GUI startup
        }

        // CLI commands never wait for a GUI startup or shutdown.
        // A launcher that hands off to an existing process must leave its boot log intact.
        Trace.Listeners.Add(new ConsoleTraceListener(useErrorStream: true));

        BootTrace.Stage($"CommandLineParser.Parse (kind={action.Kind})");
        try
        {
            // The lock file moves with the profile, so launches from before and after the move share it.
            var socketPath = SocketPathResolver.ResolveControlSocketPath();
            Instance = new GuiInstance(
                socketPath,
                canMoveProfile ? misplacedProfile!.Folder : TypeWhisperEnvironment.BasePath
            );
            if (Instance.ForwardOrStart(action) is { } exitCode)
            {
                LinuxStartupNotification.NotifyComplete();
                return exitCode;
            }

            if (canMoveProfile)
            {
                // An older instance may have started without our XDG_RUNTIME_DIR.
                var olderSocket = Path.Join(misplacedProfile!.Folder, "Runtime", "control.sock");
                if (olderSocket != socketPath && GuiInstance.TryForward(olderSocket, action) is { } olderExitCode)
                {
                    LinuxStartupNotification.NotifyComplete();
                    return olderExitCode;
                }

                // A socket that survived the stale-socket probe may still be in use.
                if (File.Exists(olderSocket))
                {
                    StartupCancellation.NotifyUnverifiedInstance();
                    return 1;
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Program] Control socket probe failed: {ex.Message}");
            BootTrace.Stage($"control socket probe threw: {ex.GetType().Name}");
            StartupCancellation.NotifyUnverifiedInstance();
            return 1;
        }

        if (misplacedProfile is not null)
        {
            SocketPathResolver.UnmovedProfileFolder = null;
            MisplacedProfileWarning = misplacedProfile.Move();
            if (canMoveProfile && !TryCreateDataFolder())
            {
                return 1;
            }

            if (canMoveProfile && MisplacedProfileWarning is not null)
            {
                // The profile and its lock stayed behind; later launches lock the new data folder.
                try
                {
                    var unmoved = Instance;
                    Instance = new GuiInstance(
                        SocketPathResolver.ResolveControlSocketPath(),
                        TypeWhisperEnvironment.BasePath
                    );
                    unmoved.Dispose();
                    if (Instance.ForwardOrStart(action) is { } exitCode)
                    {
                        LinuxStartupNotification.NotifyComplete();
                        return exitCode;
                    }
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Program] Could not lock the data folder: {ex.Message}");
                    StartupCancellation.NotifyUnverifiedInstance();
                    return 1;
                }
            }
        }

        BootTrace.Initialize();
        BootTrace.Stage("Starting desktop instance");
        if (!TypeWhisperEnvironment.AudioDirectoryIsOwnerOnly)
        {
            BootTrace.Stage(
                $"WARNING: '{TypeWhisperEnvironment.AudioPath}' is not owner-only; "
                + "recordings stored there may be readable by other local users"
            );
        }

        // GNOME launches menu apps at nice 6 / ionice idle, which throttles cold start ~60×
        // for a CPU+IO-heavy .NET app. Restore defaults so menu launch matches terminal launch.
        var priorityResult = ProcessPriority.ResetToDefaults(new ProcessRunner());
        BootTrace.Stage($"ProcessPriority reset ({priorityResult})");

        if (misplacedProfile is not null)
        {
            BootTrace.Stage(
                MisplacedProfileWarning is { } warning
                    ? $"WARNING: {warning}"
                    : $"'{misplacedProfile.Folder}' is now '{misplacedProfile.DataFolder}'"
            );
        }

        if (!ApplyPendingReset())
        {
            LinuxStartupNotification.NotifyComplete();
            return 1;
        }

        var restoreResult = SettingsBackupService.ApplyPendingRestoreAtStartup(
            TypeWhisperEnvironment.BasePath
        );
        switch (restoreResult.Status)
        {
            case StartupRestoreStatus.None:
                break;

            case StartupRestoreStatus.Applied:
                Console.WriteLine("Applied the staged settings restore.");
                Trace.WriteLine("[Program] Applied the staged settings restore.");
                BootTrace.Stage("staged settings restore applied");
                break;

            case StartupRestoreStatus.PriorGenerationRestored:
                Console.Error.WriteLine(
                    "The staged settings restore could not be applied. The prior settings generation was restored."
                );
                if (restoreResult.Error is not null)
                {
                    Trace.WriteLine(
                        $"[Program] Settings restore rolled back: {restoreResult.Error}"
                    );
                }

                BootTrace.Stage("staged settings restore rolled back");
                break;

            case StartupRestoreStatus.LockUnavailable:
                Console.Error.WriteLine(
                    "Another TypeWhisper startup is applying a staged settings restore. Startup was canceled."
                );
                Trace.WriteLine($"[Program] Restore lock unavailable: {restoreResult.Error}");
                LinuxStartupNotification.NotifyComplete();
                return 1;

            case StartupRestoreStatus.UnresolvedFailure:
                Console.Error.WriteLine(
                    "TypeWhisper could not safely recover the staged settings restore. Startup was canceled."
                );
                Trace.WriteLine($"[Program] Settings restore recovery failed: {restoreResult.Error}");
                LinuxStartupNotification.NotifyComplete();
                return 1;

            default:
                Console.Error.WriteLine(
                    "TypeWhisper encountered an unknown staged restore state. Startup was canceled."
                );
                LinuxStartupNotification.NotifyComplete();
                return 1;
        }

        string? uiLanguage = null;
        try
        {
            Services = BuildServices();
            BootTrace.Stage("BuildServices");
            uiLanguage = Services.GetRequiredService<ISettingsService>().Current.UiLanguage;
            LoadRequiredDataFiles(Services);
        }
        catch (Exception ex) when (UnreadableDataFile.GetPath(ex) is { } path)
        {
            return ReportUnreadableFile(path, ex.Message, uiLanguage);
        }

        try
        {
            BootTrace.Stage("StartWithClassicDesktopLifetime begin");
            return RunUi(args);
        }
        catch (Exception ex)
            when (ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
        {
            // Startup raced another instance to the bind; same outcome as a probe finding a live peer.
            Console.Error.WriteLine("TypeWhisper is already running.");
            return 0;
        }
        finally
        {
            // A timed-out HTTP handler may still be using DI-owned services. The process is
            // exiting, so skipping provider disposal here cannot leak anything beyond its life.
            try
            {
                if (!App.SkipProviderDisposal)
                {
                    // DisposeAsync: some DI services are IAsyncDisposable-only (e.g. XdgPortalGlobalShortcutsBackend);
                    // sync Dispose() throws InvalidOperationException for those.
                    Services.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                else
                {
                    // Disposing the plugin manager would have saved these.
                    Services.GetService<PluginManager>()?.StopSwitching();
                }
            }
            finally
            {
                // The user asked to restart; a failed disposal must not leave the app closed.
                if (App.RestartRequested)
                {
                    AppRelauncher.Relaunch();
                }
            }
        }
    }

    private static int RunUi(string[] args)
    {
        XConnectionLoss.Install();
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            XConnectionLoss.EndCleanUp();
        }
    }

    // Like settings.json, these decide what happens to a recording: its provider, its prompts and its
    // text. Without one of them the app would dictate differently and could not save changes to it.
    private static void LoadRequiredDataFiles(ServiceProvider services)
    {
        _ = services.GetRequiredService<IProfileService>().Profiles;
        _ = services.GetRequiredService<ISnippetService>().Snippets;
        _ = services.GetRequiredService<IPromptActionService>().Actions;
    }

    // Only a window tells the user: a desktop or autostart launch has no terminal.
    private static int ReportUnreadableFile(string path, string reason, string? uiLanguage)
    {
        Console.Error.WriteLine(
            $"TypeWhisper could not read '{path}': {reason} "
            + "The file was not changed. Startup was canceled."
        );
        BootTrace.Stage($"unreadable data file: {path}");
        UnreadableFile = (path, uiLanguage);
        try
        {
            RunUi([]);
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Program] Could not show the unreadable file message: {ex.Message}");
        }

        LinuxStartupNotification.NotifyComplete();
        return 1;
    }

    // A reset requested in the previous session runs here: after the single-instance check, before
    // a staged restore and before anything opens the data folder. False cancels startup.
    private static bool ApplyPendingReset()
    {
        var result = LocalDataResetService.ApplyPendingResetAtStartup(TypeWhisperEnvironment.BasePath);
        switch (result.Status)
        {
            case StartupResetStatus.None:
                return true;

            case StartupResetStatus.LockUnavailable:
                Console.Error.WriteLine(
                    "Another TypeWhisper startup is deleting its data. Startup was canceled."
                );
                Trace.WriteLine($"[Program] Reset lock unavailable: {result.Error?.GetType().Name}");
                return false;

            case StartupResetStatus.RequesterRunning:
                Console.Error.WriteLine(
                    "The TypeWhisper that asked to delete its data is still closing. Startup was canceled; try again in a moment."
                );
                return false;

            case StartupResetStatus.Failed:
                Console.Error.WriteLine(
                    "TypeWhisper could not delete its data. Startup was canceled; it is retried at the next launch. "
                    + $"To cancel the reset, delete {Path.Join(TypeWhisperEnvironment.BasePath, LocalDataResetService.PendingMarkerName)}"
                );
                Trace.WriteLine($"[Program] Reset failed: {result.Error}");
                return false;

            case StartupResetStatus.Incomplete:
                Console.Error.WriteLine(
                    $"Deleted all TypeWhisper data except {result.RemainingCount} item(s) in "
                    + $"{TypeWhisperEnvironment.BasePath}: {string.Join(", ", result.Remaining)}"
                );
                break;

            case StartupResetStatus.Completed:
            default:
                Console.WriteLine("Deleted all TypeWhisper data.");
                break;
        }

        // The deletion took the standard folders and this launch's boot trace with it.
        TypeWhisperEnvironment.EnsureDirectories();
        BootTrace.Initialize();
        BootTrace.Stage($"local data reset ({result.Status}, {result.RemainingCount} left)");
        return true;
    }

    private static int ReportUnusableDataFolder(string reason)
    {
        Console.Error.WriteLine(
            $"TypeWhisper could not create its data folder '{TypeWhisperEnvironment.BasePath}': "
            + $"{reason} Startup was canceled."
        );
        LinuxStartupNotification.NotifyComplete();
        return 1;
    }

    private static bool TryCreateDataFolder()
    {
        try
        {
            TypeWhisperEnvironment.EnsureDirectories();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportUnusableDataFolder(ex.Message);
            return false;
        }

        return true;
    }

    // Public so the Avalonia XAML previewer / design-time tooling can discover and invoke it reflectively.
    // ReSharper disable once MemberCanBePrivate.Global
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .With(CreateX11PlatformOptions())
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();

        // Wrap the logger sink to suppress two harmless Avalonia log lines:
        // the XSMP SESSION_MANAGER startup warning and the per-frame GLX
        // SynchronizationLockException on Mesa+NVIDIA-hybrid/XWayland.
        if (Logger.Sink is { } sink)
        {
            Logger.Sink = new SuppressGlxRenderExceptionLogSink(
                new SuppressXsmpWarningLogSink(sink)
            );
        }

        return builder;
    }

    private static ServiceProvider BuildServices()
    {
        var services = new ServiceCollection();
        BootTrace.Stage("ServiceCollection created");
        ServiceRegistrations.Register(services);
        BootTrace.Stage("ServiceRegistrations.Register");
        var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = false, ValidateScopes = false }
        );
        BootTrace.Stage("ServiceProvider built");
        return provider;
    }

    internal static X11PlatformOptions CreateX11PlatformOptions() =>
        new()
        {
            // Set TYPEWHISPER_DISABLE_IME=1 to suppress noisy IBus DBus errors.
            EnableIme = !IsImeDisabled(),
            // GLX first: it's the only X11 backend that reliably picks an ARGB framebuffer
            // for the transparent overlay window. EGL on X11/Mesa typically returns RGB-only
            // (giving a black box behind the overlay). GLX on Mesa/XWayland and NVIDIA hybrid
            // throws a per-frame SynchronizationLockException from GlxContext.RestoreContext.Dispose,
            // but only after rendering — transparency works and the log noise is filtered by
            // SuppressGlxRenderExceptionLogSink. EGL is the fallback if GLX init fails.
            RenderingMode = [X11RenderingMode.Glx, X11RenderingMode.Egl, X11RenderingMode.Software],
            // Avalonia turns a logout into a window close, and the main window cancels closes,
            // which cancels the logout (KDE: "Logout canceled by ''"). The session's SIGTERM
            // runs the normal quit; if X goes away first, XConnectionLoss cleans up.
            EnableSessionManagement = false,
        };

    private static bool IsImeDisabled()
    {
        return Environment.GetEnvironmentVariable("TYPEWHISPER_DISABLE_IME") is { } value
               && (
                   value.Equals("1", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                   || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
               );
    }
}
