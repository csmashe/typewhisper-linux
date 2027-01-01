// ReSharper disable ArrangeObjectCreationWhenTypeNotEvident -- target-typed `new(...)` inside collection
// expressions and record construction is the prevailing style across this codebase.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using System.Diagnostics;
using System.Net.Sockets;
using TypeWhisper.Core;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Linux.Cli.Commands;
using TypeWhisper.Linux.Controls;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Hotkey.DeSetup;
using TypeWhisper.Linux.Services.Hotkey.Evdev;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Services.Telemetry;
using TypeWhisper.Linux.Services.UserData;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;

namespace TypeWhisper.Linux;

public class App : Application
{
    private static readonly TimeSpan s_shutdownQuiesceBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_historySearchStopBudget = TimeSpan.FromSeconds(5);
    private static int s_skipProviderDisposal;

    // Held so the signal registration is not finalized away.
    private static SigtermShutdown? s_sigtermShutdown;
    private static readonly TimeSpan s_forcedExitTraceBudget = TimeSpan.FromMilliseconds(200);

    /// <summary>
    ///     Tray-menu Exit flips this; Close-button handler checks it to decide
    ///     whether to actually quit or hide to the tray. Socket handlers also
    ///     read it to reject a legacy toggle already in flight at shutdown.
    /// </summary>
    internal static bool ShuttingDown
    {
        get => Volatile.Read(ref field);
        private set
        {
            // Launchers must see the closing marker before a socket request can be refused.
            if (value)
                Program.Instance?.SetAccepting(false);
            Volatile.Write(ref field, value);
        }
    }

    /// <summary>
    ///     While teardown runs, the Closing handler cancels closes (see the race
    ///     note there); ShutdownAndExitAsync sets this just before its final
    ///     desktop.Shutdown(). Only the UI thread sets it.
    /// </summary>
    private static bool ClosePermitted { get; set; }

    // A manual reopen supersedes a close-time tray probe that is still in flight.
    private static int s_windowRequest;

    /// <summary>Set by <see cref="RequestRestart" />; Program starts the app again once it has exited.</summary>
    internal static bool RestartRequested { get; private set; }

    /// <summary>
    ///     Quits through the normal shutdown, which finishes or stops active work, and starts the app
    ///     again afterwards. False when the app is already quitting. Call on the UI thread.
    /// </summary>
    internal static bool RequestRestart()
    {
        if (ShuttingDown
            || Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return false;
        }

        ShuttingDown = true;
        RestartRequested = true;
        _ = ShutdownAndExitAsync(Program.Services, desktop);
        return true;
    }

    // ReSharper disable once UnusedAutoPropertyAccessor.Global -- diagnostic seam, kept for degraded-startup inspection.
    internal BootstrapReport? LastBootstrapReport { get; private set; }

    public override void Initialize()
    {
        BootTrace.Stage("App.Initialize begin");
        AvaloniaXamlLoader.Load(this);
        ScrollBarAccessibleNames.Register();
        DropDownWheel.Register();
        X11OpenWindows.Register();
        BootTrace.Stage("App.Initialize end");
    }

    private static void InitializeLanguage(string? uiLanguage)
    {
        Loc.SystemLanguage = Loc.CatalogLanguageFor(System.Globalization.CultureInfo.CurrentUICulture);
        Loc.Instance.Initialize();
        Loc.Instance.CurrentLanguage = Loc.Instance.ResolveLanguage(uiLanguage);
    }

    // A null uiLanguage means the system's language.
    internal static MessageDialogWindow ShowUnreadableFile(string path, string? uiLanguage)
    {
        InitializeLanguage(uiLanguage);
        var dialog = new MessageDialogWindow
        {
            ShowInTaskbar = true, WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        dialog.Opened += (_, _) => LinuxStartupNotification.NotifyComplete();
        _ = dialog.ShowMessageAsync(
            Loc.Instance["Startup.FileUnreadableTitle"],
            Loc.Instance.GetString("Startup.FileUnreadable", path)
        );
        return dialog;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        BootTrace.Stage("OnFrameworkInitializationCompleted begin");
        if (Program.UnreadableFile is { } unreadableFile)
        {
            // Closing the message is closing the last window, which ends the app.
            ShowUnreadableFile(unreadableFile.Path, unreadableFile.UiLanguage);
            base.OnFrameworkInitializationCompleted();
            return;
        }

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = Program.Services;
            var settings = services.GetRequiredService<ISettingsService>();
            try
            {
                services.GetRequiredService<SentryTelemetryService>().Start();
                BootTrace.Stage("telemetry.Start");
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[Telemetry] Startup failed: {ex.Message}");
            }

            StartLocalDiagnosticLog(services.GetRequiredService<LocalDiagnosticLogService>());

            // Interface language: snapshot the real OS locale BEFORE any
            // override (so "Auto (System)" can restore it), load the JSON
            // catalogs, then apply the saved preference. Must run before
            // MainWindow is built so the first render is in the right language.
            InitializeLanguage(settings.Current.UiLanguage);
            BootTrace.Stage("Loc.Initialize");

            // Before any window exists, so the first render already uses the saved theme.
            services.GetRequiredService<InterfaceThemeService>().Start(this);

            var secretMigration = services.GetRequiredService<SecretProtectionMigrationService>();
            var secretMigrationResult = secretMigration.MigrateAllAtStartup();
            if (secretMigrationResult.RootSettingsChanged)
            {
                settings.Load();
            }

            string? secretMigrationWarning = null;
            if (secretMigrationResult.HasUnresolvedSecrets)
            {
                secretMigrationWarning = Loc.Instance.GetString(
                    "Security.SecretMigrationWarning",
                    secretMigrationResult.UnresolvedSecretCount
                );
                var startupErrorLog = services.GetRequiredService<IErrorLogService>();
                if (
                    startupErrorLog.Entries.All(
                        entry => entry.Message != secretMigrationWarning
                    )
                )
                {
                    startupErrorLog.AddEntry(secretMigrationWarning);
                }
            }

            BootTrace.Stage("secret protection migration");

            var uiOperations = services.GetRequiredService<UiOperationGuard>();
            Dispatcher.UIThread.UnhandledException += (sender, args) =>
            {
                args.Handled = true;
                try
                {
                    services.GetRequiredService<IDiagnosticsReporter>()
                        .CaptureException(args.Exception, "ui-dispatcher");
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Telemetry] Dispatcher capture failed: {ex.Message}");
                }
                _ = uiOperations.ReportDispatcherFailureAsync(args.Exception, "TypeWhisper");
            };

            // Reconcile configured state and infer native ownership from the persisted spec before
            // DictationOrchestrator starts HotkeyService. A matching deferred KDE entry is treated
            // as desktop-owned even before KGlobalAccel loads it.
            var hotkey = services.GetRequiredService<HotkeyService>();
            ReconcileHotkeyOnStartup(hotkey, settings);
            var shortcuts = services.GetRequiredService<ShortcutsSectionViewModel>();
            using (var nativeBindingProbeCts = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
            {
                try
                {
                    shortcuts
                        .RefreshNativeDictationBindingStateAsync(nativeBindingProbeCts.Token)
                        .GetAwaiter()
                        .GetResult();
                }
                catch (OperationCanceledException ex)
                {
                    hotkey.SetNativeDictationBindingActive(false);
                    Trace.WriteLine($"[App] Native dictation binding probe timed out: {ex.Message}");
                }
                catch (Exception ex)
                {
                    hotkey.SetNativeDictationBindingActive(false);
                    Trace.WriteLine($"[App] Native dictation binding probe failed: {ex}");
                }
            }

            BootTrace.Stage("native dictation binding reconciled");

            // Set the initial availability before General binds to the close-to-tray switch.
            var tray = services.GetRequiredService<TrayIconService>();
            tray.Initialize();
            services.GetRequiredService<RecorderIndicatorService>().Initialize();
            BootTrace.Stage("tray.Initialize");

            var main = services.GetRequiredService<MainWindow>();
            desktop.MainWindow = main;
            BootTrace.Stage("MainWindow constructed");
            if (secretMigrationWarning is not null)
            {
                var warningShown = false;
                main.Opened += async (_, _) =>
                {
                    if (warningShown)
                    {
                        return;
                    }

                    warningShown = true;
                    var dialog = new MessageDialogWindow();
                    await dialog.ShowMessageAsync(
                        Loc.Instance["Security.SecretMigrationWarningTitle"],
                        secretMigrationWarning
                    );
                };
            }

            if (services.GetRequiredService<LocalDataResetService>().TakeIncompleteReport() is { } resetReport)
            {
                var resetReportShown = false;
                main.Opened += async (_, _) =>
                {
                    if (resetReportShown)
                    {
                        return;
                    }

                    resetReportShown = true;
                    await new MessageDialogWindow().ShowMessageAsync(
                        Loc.Instance["About.ResetIncompleteTitle"],
                        Loc.Instance.GetString(
                            "About.ResetIncomplete",
                            resetReport.RemainingCount,
                            TypeWhisperEnvironment.BasePath,
                            string.Join("\n", resetReport.Remaining)
                        )
                    );
                };
            }

            main.Opened += (_, _) =>
            {
                BootTrace.Stage("MainWindow.Opened fired");
                try
                {
                    services.GetRequiredService<SentryTelemetryService>().MarkStartupWindowShown();
                    services.GetRequiredService<LocalDiagnosticLogService>()
                        .MarkStartupWindowShown(Program.BootStopwatch.ElapsedMilliseconds);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[Telemetry] Startup timing failed: {ex.Message}");
                }
            };
            // We're up and on screen — end the desktop's "launching" busy
            // cursor. Avalonia never completes the startup-notification
            // sequence itself, so without this it spins until Mutter's timeout.
            main.Opened += (_, _) => LinuxStartupNotification.NotifyComplete();

            var prefs = services.GetRequiredService<LinuxPreferencesService>();

            // Close-button: CloseToTray+tray-available → hide; otherwise quit.
            // Hiding with no tray (stock GNOME) would strand the user with no UI,
            // so the host is re-probed at close time — it can vanish after startup.
            var liveTextPreview = services.GetRequiredService<LiveTextPreviewService>();
            main.Closing += (sender, e) =>
            {
                // The preview belongs to Appearance; it ends when the settings window goes away.
                liveTextPreview.Stop();

                if (ShuttingDown)
                {
                    // Teardown underway: keep canceling closes until ShutdownAndExitAsync
                    // sets ClosePermitted — on a tiling WM (overlay suppressed) this is the
                    // last window, so an early close would trip OnLastWindowClose and
                    // dispose DI while TearDownAsync is still running.
                    if (!ClosePermitted)
                    {
                        e.Cancel = true;
                    }

                    return;
                }

                e.Cancel = true;
                if (prefs.Current.CloseToTray)
                {
                    FireAndForget(HideToTrayOrQuitAsync(main, tray, services, desktop));
                }
                else
                {
                    ShuttingDown = true;
                    _ = ShutdownAndExitAsync(services, desktop);
                }
            };

            tray.ShowSettingsRequested += (_, _) =>
            {
                BringMainWindowToFront(main);
                (
                    main.DataContext as MainWindowViewModel
                )?.Navigate<GeneralSectionViewModel>();
            };
            tray.ExitRequested += (_, _) =>
            {
                if (ShuttingDown)
                {
                    return;
                }

                ShuttingDown = true;
                _ = ShutdownAndExitAsync(services, desktop);
            };
            RegisterSigtermShutdown(services, desktop);
            XConnectionLoss.SetCleanUp(() => CleanUpAfterXConnectionLoss(services));

            var dictation = services.GetRequiredService<DictationOrchestrator>();
            dictation.Initialize();
            tray.DictationToggleRequested += (_, _) => _ = dictation.ToggleAsync();
            BootTrace.Stage("dictation.Initialize");

            var sessionResults = services.GetRequiredService<DictationSessionResultStore>();
            dictation.SessionCompleted += sessionResults.Record;

            // Construction resolves the socket path. Failing here means we cannot tell
            // whether another instance already owns it, and ownership uncertainty fails
            // closed (ControlSocketServer.Start does the same) — a second instance would
            // share settings, hotkeys, and runtime state with the first.
            ControlSocketServer controlSocket;
            try
            {
                controlSocket = services.GetRequiredService<ControlSocketServer>();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[App] Control socket path unavailable: {ex}");
                StartupCancellation.NotifyUnverifiedInstance();
                ShuttingDown = true;
                // Nonzero, matching Program's preflight probe failure: this is a
                // canceled startup, not the "already running" success path below.
                _ = ShutdownAndExitAsync(services, desktop, 1);
                return;
            }

            // A plugin page waits for plugins to load; the bootstrap fallback covers a skipped
            // plugin stage, which never completes Initialization, and first-run installs.
            var bootstrapFinished = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            var pluginsReady = Task.WhenAny(
                services.GetRequiredService<PluginManager>().Initialization,
                bootstrapFinished.Task
            );

            // A second `typewhisper --page` lands here; a first launch takes the same path below.
            // Acknowledge only after the UI has accepted the request. If shutdown
            // won the race, the launcher sees the closed gate and retries instead.
            controlSocket.SettingsPageRequested += page =>
                Dispatcher.UIThread.Invoke(() =>
                {
                    if (ShuttingDown)
                    {
                        return;
                    }

                    BringMainWindowToFront(main);
                    FireAndForget(
                        OpenSettingsPageAsync(main, page, pluginsReady, bootstrapFinished.Task)
                    );
                }, DispatcherPriority.Send, CancellationToken.None, TimeSpan.FromMilliseconds(1500));

            // The bind doubles as the single-instance guard; AddressAlreadyInUse means
            // a live peer got here first — shut this instance down cleanly.
            try
            {
                controlSocket.Start();
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                // Program's probe missed the peer that won the bind; hand it the page instead.
                var exitCode = 0;
                if (Program.StartPage is { } lostPage)
                {
                    exitCode = SettingsPageCommand.HandOffToStartingInstance(
                        SocketPathResolver.ResolveControlSocketPath(),
                        lostPage,
                        TimeSpan.FromSeconds(3)
                    );
                }
                else
                {
                    Console.Error.WriteLine("TypeWhisper is already running.");
                }

                ShuttingDown = true;
                // Window never opens on this path, so notify startup complete to clear
                // the GNOME launch cursor (main.Opened won't fire).
                LinuxStartupNotification.NotifyComplete();
                _ = ShutdownAndExitAsync(services, desktop, exitCode);
                return;
            }
            catch (Exception ex)
            {
                // Non-fatal: continue without remote-toggle IPC.
                Debug.WriteLine($"[App] Control socket start failed: {ex.Message}");
            }

            // Wait for the UI to start accepting page requests. Even a non-fatal
            // socket failure ends startup: subsequent launches can report it promptly.
            Dispatcher.UIThread.Post(() =>
            {
                if (!ShuttingDown)
                    Program.Instance?.SetAccepting(true, controlSocket.SocketPath);
            });
            BootTrace.Stage("controlSocket.Start");

            if (Program.StartPage is { } startPage)
            {
                FireAndForget(
                    OpenSettingsPageAsync(main, startPage, pluginsReady, bootstrapFinished.Task)
                );
            }

            var overlay = services.GetRequiredService<DictationOverlayWindow>();
            overlay.Initialize();
            BootTrace.Stage("overlay.Initialize");

            services.GetRequiredService<LiveTextWindow>().Initialize();
            BootTrace.Stage("liveTextWindow.Initialize");

            // Surface silently-learned target-app corrections with an Undo. On desktop
            // environments this is a dedicated toast window placed beside the corrected element;
            // on tiling WMs the overlay/toast is the wrong primitive, so it goes out as a desktop
            // notification instead — each surface subscribes only in its own environment, so
            // exactly one owns CorrectionsLearned and it's never double-shown. Both marshal the
            // background commit event onto the UI thread internally. When the feature is off the
            // event never fires — neither starts anything on its own.
            if (DesktopDetector.UsesNotificationRecordingIndicator())
            {
                services.GetRequiredService<LearnedCorrectionsNotificationService>().Initialize();
            }
            else
            {
                services.GetRequiredService<LearnedCorrectionsToastController>().Initialize();
            }

            // On tiling window managers the overlay is suppressed (it's the wrong
            // primitive there); recording is surfaced via a desktop notification
            // instead. No-op on desktop environments, which keep the overlay.
            services.GetRequiredService<RecordingNotificationService>().Initialize();
            BootTrace.Stage("recordingNotification.Initialize");

            var errorLog = services.GetRequiredService<IErrorLogService>();
            var promptActions = services.GetRequiredService<IPromptActionService>();
            // Seed the disabled auto-cleanup prompt + profile on a first install,
            // before dynamic reconciliation reads them (both are disabled, so
            // their Ctrl+Alt+E binding stays inert until the user enables them).
            try
            {
                promptActions.SeedFirstRunDefaultsIfMissing();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[App] Failed to seed first-run prompt actions: {ex}");
                errorLog.AddEntry(
                    $"Could not seed first-run prompt actions: {ex.Message}",
                    ErrorCategory.Prompt
                );
            }

            var profileService = services.GetRequiredService<IProfileService>();
            // Best-effort seed: a failure here must not abort startup.
            try
            {
                profileService.SeedFirstRunDefaultsIfMissing();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[App] Failed to seed first-run profiles: {ex}");
                errorLog.AddEntry($"Could not seed first-run profiles: {ex.Message}");
            }

            // Seeded names the user never renamed follow the UI language, including a system
            // language that changed while the app was closed.
            void LocalizeDefaultNames()
            {
                try
                {
                    promptActions.LocalizeDefaultNames();
                    profileService.LocalizeDefaultNames();
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"[App] Failed to localize seeded names: {ex}");
                }
            }

            LocalizeDefaultNames();
            Loc.Instance.LanguageChanged += (_, _) => LocalizeDefaultNames();

            // ActionsChanged fires on the UI thread while ProfilesChanged can fire off the
            // HTTP worker thread (e.g. /v1/profiles/toggle), so the two subscriptions can enter
            // this reconcile concurrently. Both services are read AND applied under reconcileLock
            // so a callback that snapshots first and is then preempted can't overwrite a newer
            // reconciliation with its stale lists.
            // Lock order is reconcileLock -> service gate, one direction only: neither service
            // raises its change event while holding its own gate.
            var reconcileLock = new object();
            var reconcileRevision = 0L;
            IReadOnlySet<DynamicHotkeyRejection> activeRejections =
                new HashSet<DynamicHotkeyRejection>();

            void ReconcileDynamicHotkeys()
            {
                var revision = Interlocked.Increment(ref reconcileRevision);
                IReadOnlyList<DynamicHotkeyRejection> newlyActiveRejections;
                lock (reconcileLock)
                {
                    // A reconcile that started later snapshotted at least as fresh a state,
                    // so applying this one behind it would reinstate what it superseded.
                    if (revision != Interlocked.Read(ref reconcileRevision))
                    {
                        return;
                    }

                    var rejections = hotkey.SetDynamicHotkeysDetailed(
                        HotkeyService.ParsePromptActionHotkeyCandidates(
                            promptActions.Actions
                        ),
                        HotkeyService.ParseProfileHotkeyCandidates(
                            profileService.Profiles
                        )
                    );
                    var transition = TransitionDynamicHotkeyRejections(
                        activeRejections,
                        rejections
                    );
                    newlyActiveRejections = transition.NewlyActive;
                    activeRejections = transition.Active;
                }

                foreach (var rejection in newlyActiveRejections)
                {
                    errorLog.AddEntry(FormatDynamicHotkeyRejection(rejection));
                }
            }

            ReconcileDynamicHotkeys();
            promptActions.ActionsChanged += ReconcileDynamicHotkeys;
            profileService.ProfilesChanged += ReconcileDynamicHotkeys;
            var lastApplied = hotkey.CurrentHotkeyString;
            var lastPromptPaletteApplied = hotkey.CurrentPromptPaletteHotkeyString;
            var lastRecentTranscriptionsApplied = hotkey.CurrentRecentTranscriptionsHotkeyString;
            var lastCopyLastTranscriptionApplied = hotkey.CurrentCopyLastTranscriptionHotkeyString;
            var lastReadLastTranscriptionApplied = hotkey.CurrentReadLastTranscriptionHotkeyString;
            var lastPasteLastTranscriptionApplied = hotkey.CurrentPasteLastTranscriptionHotkeyString;
            var lastTransformSelectionApplied = hotkey.CurrentTransformSelectionHotkeyString;
            settings.SettingsChanged += s =>
            {
                hotkey.Mode = s.Mode;
                var toggleHotkeyChanged = false;
                var promptPaletteHotkeyChanged = false;
                var recentTranscriptionsHotkeyChanged = false;
                var copyLastTranscriptionHotkeyChanged = false;
                var readLastTranscriptionHotkeyChanged = false;
                var pasteLastTranscriptionHotkeyChanged = false;
                var transformSelectionHotkeyChanged = false;
                if (
                    !string.IsNullOrWhiteSpace(s.ToggleHotkey)
                    && s.ToggleHotkey != lastApplied
                    && hotkey.TrySetHotkeyFromString(s.ToggleHotkey)
                )
                {
                    lastApplied = hotkey.CurrentHotkeyString;
                    toggleHotkeyChanged = true;
                }

                if (
                    s.PromptPaletteHotkey != lastPromptPaletteApplied
                    && hotkey.TrySetPromptPaletteHotkeyFromString(s.PromptPaletteHotkey)
                )
                {
                    lastPromptPaletteApplied = hotkey.CurrentPromptPaletteHotkeyString;
                    promptPaletteHotkeyChanged = true;
                }

                if (
                    s.RecentTranscriptionsHotkey != lastRecentTranscriptionsApplied
                    && hotkey.TrySetRecentTranscriptionsHotkeyFromString(
                        s.RecentTranscriptionsHotkey
                    )
                )
                {
                    lastRecentTranscriptionsApplied =
                        hotkey.CurrentRecentTranscriptionsHotkeyString;
                    recentTranscriptionsHotkeyChanged = true;
                }

                if (
                    s.CopyLastTranscriptionHotkey != lastCopyLastTranscriptionApplied
                    && hotkey.TrySetCopyLastTranscriptionHotkeyFromString(
                        s.CopyLastTranscriptionHotkey
                    )
                )
                {
                    lastCopyLastTranscriptionApplied =
                        hotkey.CurrentCopyLastTranscriptionHotkeyString;
                    copyLastTranscriptionHotkeyChanged = true;
                }

                if (
                    s.ReadLastTranscriptionHotkey != lastReadLastTranscriptionApplied
                    && hotkey.TrySetReadLastTranscriptionHotkeyFromString(
                        s.ReadLastTranscriptionHotkey
                    )
                )
                {
                    lastReadLastTranscriptionApplied =
                        hotkey.CurrentReadLastTranscriptionHotkeyString;
                    readLastTranscriptionHotkeyChanged = true;
                }

                if (
                    s.PasteLastTranscriptionHotkey != lastPasteLastTranscriptionApplied
                    && hotkey.TrySetPasteLastTranscriptionHotkeyFromString(
                        s.PasteLastTranscriptionHotkey
                    )
                )
                {
                    lastPasteLastTranscriptionApplied =
                        hotkey.CurrentPasteLastTranscriptionHotkeyString;
                    pasteLastTranscriptionHotkeyChanged = true;
                }

                if (
                    s.TransformSelectionHotkey != lastTransformSelectionApplied
                    && hotkey.TrySetTransformSelectionHotkeyFromString(s.TransformSelectionHotkey)
                )
                {
                    lastTransformSelectionApplied = hotkey.CurrentTransformSelectionHotkeyString;
                    transformSelectionHotkeyChanged = true;
                }

                if (
                    ShouldReconcileDynamicHotkeys(
                        toggleHotkeyChanged,
                        promptPaletteHotkeyChanged,
                        recentTranscriptionsHotkeyChanged,
                        copyLastTranscriptionHotkeyChanged,
                        transformSelectionHotkeyChanged,
                        readLastTranscriptionHotkeyChanged,
                        pasteLastTranscriptionHotkeyChanged
                    )
                )
                {
                    ReconcileDynamicHotkeys();
                }
            };

            var api = services.GetRequiredService<HttpApiService>();
            api.ApplySettings();
            settings.SettingsChanged += _ => api.ApplySettingsInBackground();

            var promptPalette = services.GetRequiredService<PromptPaletteService>();
            hotkey.PromptPaletteRequested += (_, _) => _ = promptPalette.TogglePaletteAsync();
            hotkey.PromptActionHotkeyTriggered += (_, actionId) =>
                FireAndForget(promptPalette.ExecuteActionDirectAsync(actionId));

            // Per-profile hotkeys. ProcessSelectedText runs the profile's
            // linked prompt action against the current selection; the dictation
            // variants force this profile through DictationOrchestrator's match.
            hotkey.ProfileTextProcessingRequested += (_, profileId) =>
            {
                var profile = profileService.Profiles.FirstOrDefault(p => p.Id == profileId);
                if (profile?.HotkeyBehavior != ProfileHotkeyBehavior.ProcessSelectedText)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(profile.PromptActionId))
                {
                    FireAndForget(
                        promptPalette.ExecuteActionDirectAsync(
                            profile.PromptActionId,
                            profile.MemorySourceId
                        )
                    );
                }
                // else: nothing linked — no-op.
            };
            hotkey.ProfileDictationToggleRequested += (_, profileId) =>
                FireAndForget(dictation.ToggleAsync(profileId));
            hotkey.ProfileDictationStartRequested += (_, profileId) =>
                FireAndForget(dictation.StartAsync(profileId));
            hotkey.ProfileDictationStopRequested += (_, _) =>
                FireAndForget(dictation.StopAsync());

            var recentTranscriptions = services.GetRequiredService<RecentTranscriptionsService>();
            recentTranscriptions.FeedbackRequested += (message, isError) =>
                RouteRecentTranscriptionFeedback(
                    dictation.TryPublishTransientFeedback,
                    errorLog,
                    message,
                    isError
                );
            hotkey.RecentTranscriptionsRequested += (_, _) => recentTranscriptions.TogglePalette();
            hotkey.CopyLastTranscriptionRequested += (_, _) =>
                _ = recentTranscriptions.CopyLastTranscriptionToClipboardAsync();
            var audio = services.GetRequiredService<AudioRecordingService>();
            var transformSelection = services.GetRequiredService<TransformSelectionService>();
            // Refused while a dictation, transform or prompt action is capturing or delivering text
            // (its clipboard snapshot and restore would race this paste) or the recorder holds capture.
            var pasteLastBusy = () =>
                dictation.HasDictationInFlight
                || transformSelection.IsActive
                || promptPalette.IsActive
                || audio.IsCaptureReserved;
            // Off the key-reader and UI threads: the paste waits on focus checks and clipboard restore.
            hotkey.PasteLastTranscriptionRequested += (_, _) =>
                FireAndForget(
                    Task.Run(() =>
                        recentTranscriptions.PasteLastTranscriptionAsync(
                            LastTranscriptionPasteTrigger.Shortcut,
                            pasteLastBusy
                        )
                    )
                );
            tray.PasteLastTranscriptionRequested += (_, _) =>
                FireAndForget(
                    Task.Run(() =>
                        recentTranscriptions.PasteLastTranscriptionAsync(
                            LastTranscriptionPasteTrigger.Tray,
                            pasteLastBusy
                        )
                    )
                );
            tray.CopyLastTranscriptionRequested += (_, _) =>
                FireAndForget(recentTranscriptions.CopyLastTranscriptionToClipboardAsync());
            var readback = services.GetRequiredService<LastTranscriptionReadbackService>();
            // Toggle reaches the TTS provider inline and synthesis can block for
            // seconds; the shortcut backend raises this on its key-reader thread,
            // which must stay free for the remaining shortcuts (including Cancel).
            hotkey.ReadLastTranscriptionRequested += (_, _) => _ = Task.Run(readback.Toggle);
            readback.FeedbackRequested += (message, isError) =>
                RouteRecentTranscriptionFeedback(
                    dictation.TryPublishTransientFeedback,
                    errorLog,
                    message,
                    isError
                );
            hotkey.TransformSelectionRequested += (_, _) => _ = transformSelection.ToggleAsync();

            // One-shot: restoring a hidden wlroots window raises Opened again.
            void OnFirstOpen(object? sender, EventArgs e)
            {
                main.Opened -= OnFirstOpen;
                WatchTrayWindow(main, tray, services.GetRequiredService<ISessionActivityMonitor>(),
                    TrayHideUsesWindowHide(), () => ShuttingDown, token => WaitForHostAsync(tray, token));
                tray.StartMonitoring();
                if (Program.StartMinimized)
                    HideToTray(main);
            }

            main.Opened += OnFirstOpen;

            BootTrace.Stage("synchronous init complete; starting BootstrapDeferredAsync");
            var bootstrapTask = BootstrapDeferredAsync(services);
            // BootstrapDeferredAsync never faults.
            _ = bootstrapTask.ContinueWith(
                _ => bootstrapFinished.TrySetResult(),
                TaskScheduler.Default
            );

            // Detached from bootstrapTask so a slow update check can't delay
            // first-run onboarding (which awaits bootstrap below).
            _ = RunStartupUpdateCheckAsync(services);

            // First-run onboarding wizard. Wait for bootstrap so bundled
            // plugins are deployed and initialized before the model picker loads.
            if (!settings.Current.HasCompletedOnboarding)
            {
                // --minimized hides the owner on wlroots (ShowDialog rejects it) and minimizes it on
                // Mutter. Restore raises Opened on wlroots, only a WindowState change on Mutter.
                var wizardOpened = false;
                // X11 reports Minimized only once the WM applies the iconify request.
                var minimizePending = Program.StartMinimized && !TrayHideUsesWindowHide();

                void OpenWizardWhenVisible(object? sender, EventArgs e) =>
                    FireAndForget(OpenWizardWhenVisibleAsync());

                void OpenWizardWhenRestored(object? sender, AvaloniaPropertyChangedEventArgs e)
                {
                    if (e.Property != Window.WindowStateProperty)
                    {
                        return;
                    }

                    if (main.WindowState == WindowState.Minimized)
                    {
                        minimizePending = false;
                    }

                    FireAndForget(OpenWizardWhenVisibleAsync());
                }

                async Task OpenWizardWhenVisibleAsync()
                {
                    await bootstrapTask;
                    if (wizardOpened || !IsOnScreen(main.IsVisible, main.WindowState, minimizePending))
                    {
                        return;
                    }

                    wizardOpened = true;
                    main.Opened -= OpenWizardWhenVisible;
                    main.PropertyChanged -= OpenWizardWhenRestored;
                    (main.DataContext as MainWindowViewModel)?.OpenWizard();
                }

                main.Opened += OpenWizardWhenVisible;
                main.PropertyChanged += OpenWizardWhenRestored;
            }
        }

        BootTrace.Stage("OnFrameworkInitializationCompleted end (about to call base)");
        base.OnFrameworkInitializationCompleted();
        BootTrace.Stage("base.OnFrameworkInitializationCompleted returned");
    }

    internal sealed record DynamicHotkeyRejectionTransition(
        IReadOnlyList<DynamicHotkeyRejection> NewlyActive,
        IReadOnlySet<DynamicHotkeyRejection> Active
    );

    internal static DynamicHotkeyRejectionTransition TransitionDynamicHotkeyRejections(
        IReadOnlySet<DynamicHotkeyRejection> previous,
        IEnumerable<DynamicHotkeyRejection> current
    )
    {
        var active = new HashSet<DynamicHotkeyRejection>();
        var newlyActive = new List<DynamicHotkeyRejection>();
        // ReSharper disable once LoopCanBeConvertedToQuery -- one pass feeds both the active set and the newly-active list; a query would need two.
        foreach (var rejection in current)
        {
            if (!active.Add(rejection))
            {
                continue;
            }

            if (!previous.Contains(rejection))
            {
                newlyActive.Add(rejection);
            }
        }

        return new(newlyActive, active);
    }

    internal static bool ShouldReconcileDynamicHotkeys(
        bool toggleHotkeyChanged,
        bool promptPaletteHotkeyChanged,
        bool recentTranscriptionsHotkeyChanged,
        bool copyLastTranscriptionHotkeyChanged,
        bool transformSelectionHotkeyChanged,
        bool readLastTranscriptionHotkeyChanged,
        bool pasteLastTranscriptionHotkeyChanged
    )
    {
        return toggleHotkeyChanged
            || promptPaletteHotkeyChanged
            || recentTranscriptionsHotkeyChanged
            || copyLastTranscriptionHotkeyChanged
            || transformSelectionHotkeyChanged
            || readLastTranscriptionHotkeyChanged
            || pasteLastTranscriptionHotkeyChanged;
    }

    private static string FormatDynamicHotkeyRejection(
        DynamicHotkeyRejection rejection
    )
    {
        var key = (rejection.Kind, rejection.Reason) switch
        {
            (
                DynamicHotkeyBindingKind.PromptAction,
                DynamicHotkeyRejectionReason.BlankId
            ) => "Shortcuts.PromptActionHotkeyInactiveBlankId",
            (
                DynamicHotkeyBindingKind.PromptAction,
                DynamicHotkeyRejectionReason.Conflict
            ) => "Shortcuts.PromptActionHotkeyInactiveConflict",
            (
                DynamicHotkeyBindingKind.Profile,
                DynamicHotkeyRejectionReason.BlankId
            ) => "Shortcuts.ProfileHotkeyInactiveBlankId",
            (
                DynamicHotkeyBindingKind.Profile,
                DynamicHotkeyRejectionReason.Conflict
            ) => "Shortcuts.ProfileHotkeyInactiveConflict",
            _ => null,
        };

        if (key is null)
        {
            // A kind/reason this formatter does not know yet must still produce a log
            // entry — throwing here would abort the whole hotkey-apply pass over a
            // diagnostic string. No localization key covers the combination, so the
            // fallback stays English.
            return $"Hotkey binding rejected ({rejection.Kind}/{rejection.Reason}): "
                   + $"'{rejection.DisplayName}' {rejection.NormalizedChord}";
        }

        return rejection.Reason == DynamicHotkeyRejectionReason.BlankId
            ? Loc.Instance.GetString(key, rejection.NormalizedChord)
            : Loc.Instance.GetString(
                key,
                rejection.DisplayName,
                rejection.NormalizedChord
            );
    }

    internal static void ReconcileHotkeyOnStartup(HotkeyService hotkey, ISettingsService settings)
    {
        var s = settings.Current;
        hotkey.Mode = s.Mode;

        // Dictation first: every other binding is checked for collisions against it, so applying
        // them before the saved chord would test them against the default (Ctrl+Shift+Space).
        // A saved Ctrl+Shift+F9 is a user choice: every Linux release has rewritten the old
        // upstream default on first start, so it can no longer be a leftover.
        var linuxDefault = hotkey.CurrentHotkeyString;
        var persisted = s.ToggleHotkey;

        if (string.IsNullOrWhiteSpace(persisted))
        {
            settings.Update(current => current with { ToggleHotkey = linuxDefault });
        }
        else if (!hotkey.TrySetHotkeyFromString(persisted))
        {
            // User-set but unparseable — keep the service default and fix
            // settings so UI/state agree.
            settings.Update(current => current with { ToggleHotkey = linuxDefault });
        }

        hotkey.TrySetPromptPaletteHotkeyFromString(s.PromptPaletteHotkey);
        hotkey.TrySetRecentTranscriptionsHotkeyFromString(s.RecentTranscriptionsHotkey);
        hotkey.TrySetCopyLastTranscriptionHotkeyFromString(s.CopyLastTranscriptionHotkey);
        hotkey.TrySetReadLastTranscriptionHotkeyFromString(s.ReadLastTranscriptionHotkey);
        hotkey.TrySetPasteLastTranscriptionHotkeyFromString(s.PasteLastTranscriptionHotkey);
        hotkey.TrySetTransformSelectionHotkeyFromString(s.TransformSelectionHotkey);
    }

    /// <summary>
    ///     True on wlroots compositors (Hyprland, Sway) where there is no minimize concept —
    ///     an iconify request is a no-op there, so Window.Hide()/Show() is used instead.
    ///     The unpainted-surface-on-Show() bug (backlog #3/#16) is Mutter-specific.
    /// </summary>
    private static bool TrayHideUsesWindowHide()
    {
        return DesktopDetector.DetectId() is "hyprland" or "sway";
    }

    /// <summary>
    ///     Hide the window to the tray. Compositor-dependent:
    ///     GNOME Mutter — minimize FIRST, then ShowInTaskbar=false (order matters: Mutter ignores
    ///     iconify on a window that already has SKIP_TASKBAR set). Keeps the surface mapped,
    ///     dodging the Hide()/Show() repaint bug (backlog #3/#16).
    ///     wlroots (Hyprland/Sway) — no minimize concept; use Window.Hide(), which repaints correctly.
    /// </summary>
    private static void HideToTray(MainWindow window)
    {
        if (TrayHideUsesWindowHide())
        {
            window.Hide();
            return;
        }

        window.WindowState = WindowState.Minimized;
        window.ShowInTaskbar = false;
    }

    private static async Task HideToTrayOrQuitAsync(
        MainWindow window,
        TrayIconService tray,
        IServiceProvider services,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var request = ++s_windowRequest;
        var trayAvailable = await Task.Run(tray.RecheckAvailability);
        if (ShuttingDown || request != s_windowRequest)
        {
            return;
        }

        if (trayAvailable)
        {
            HideToTray(window);
            return;
        }

        ShuttingDown = true;
        await ShutdownAndExitAsync(services, desktop);
    }

    // A host can disappear at login, on a panel restart or while GNOME extensions
    // are suspended at lock. Require a full unlocked grace period for each loss.
    internal static void WatchTrayWindow(Window window, TrayIconService tray, ISessionActivityMonitor session,
        bool useHide, Func<bool> shuttingDown, Func<CancellationToken, Task<bool>> waitForHost)
    {
        CancellationTokenSource? pending = null;
        var closed = false;
        tray.AvailabilityChanged += OnChanged;
        session.InputAllowedChanged += OnChanged;
        window.PropertyChanged += OnWindowChanged;
        window.Closed += (_, _) =>
        {
            closed = true;
            pending?.Cancel();
            tray.AvailabilityChanged -= OnChanged;
            session.InputAllowedChanged -= OnChanged;
            window.PropertyChanged -= OnWindowChanged;
        };
        return;

        void OnChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Recheck);

        void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == (useHide ? Visual.IsVisibleProperty : Window.ShowInTaskbarProperty))
                Recheck();
        }

        bool NeedsRecovery() => !closed && !shuttingDown() && session.IsInputAllowed
            && !tray.IsTrayAvailable && (useHide ? !window.IsVisible : !window.ShowInTaskbar);

        void Recheck()
        {
            pending?.Cancel();
            pending = null;
            if (NeedsRecovery())
                FireAndForget(RecoverAsync());
        }

        async Task RecoverAsync()
        {
            using var attempt = new CancellationTokenSource();
            pending = attempt;
            try
            {
                if (await waitForHost(attempt.Token) || attempt.IsCancellationRequested || !NeedsRecovery())
                    return;

                if (useHide)
                    ShowMainWindow(window);
                else
                    window.ShowInTaskbar = true; // Stay minimized without stealing focus.
            }
            finally
            {
                if (ReferenceEquals(pending, attempt))
                    pending = null;
            }
        }
    }

    internal static bool IsOnScreen(bool isVisible, WindowState windowState, bool minimizePending)
    {
        return isVisible && windowState != WindowState.Minimized && !minimizePending;
    }

    private static async Task<bool> WaitForHostAsync(TrayIconService tray, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(s_lateTrayHostTimeout);
        return await WaitForTrayHostAsync(
            () => Task.Run(tray.TryConfirmLateHost, deadline.Token),
            s_lateTrayHostInterval,
            Task.Delay,
            deadline.Token
        );
    }

    private static readonly TimeSpan s_lateTrayHostTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan s_lateTrayHostInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     Probes until a host appears or <paramref name="deadline" /> fires; a probe still
    ///     running then is abandoned so it can't stretch the wait.
    /// </summary>
    internal static async Task<bool> WaitForTrayHostAsync(
        Func<Task<bool>> probe,
        TimeSpan interval,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken deadline
    )
    {
        try
        {
            while (true)
            {
                await delay(interval, deadline);
                if (await probe().WaitAsync(deadline))
                {
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return false;
        }
    }

    private static void ShowMainWindow(Window window)
    {
        s_windowRequest++;
        // Reverse HideToTray: ShowInTaskbar=true first (Mutter won't un-iconify a skip-taskbar
        // window), then un-minimize or Show() depending on which path was used to hide.
        window.ShowInTaskbar = true;

        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        // wlroots hide-to-tray uses a real Hide(); bring the surface back.
        if (!window.IsVisible)
        {
            window.Show();
        }

        window.Activate();
        // GNOME Wayland may ignore an Activate() issued in the same UI turn
        // as the state change; re-issue it once the change has been applied.
        Dispatcher.UIThread.Post(window.Activate);
    }

    /// <summary>For direct user actions only: may take the focus from another app.</summary>
    private static void BringMainWindowToFront(MainWindow window)
    {
        ShowMainWindow(window);
        // Posted after ShowMainWindow's own Activate(), whose stale time GNOME can refuse.
        Dispatcher.UIThread.Post(() =>
        {
            if (window.TryGetPlatformHandle() is { Handle: var xid } && xid != IntPtr.Zero)
            {
                X11WindowActivation.BringToFront((nuint)xid);
            }
        });
    }

    private static async Task OpenSettingsPageAsync(
        MainWindow window,
        SettingsPage page,
        Task pluginsReady,
        Task pluginsSettled
    )
    {
        if (window.DataContext is not MainWindowViewModel viewModel)
        {
            return;
        }

        var result = await viewModel.OpenPageAsync(page, pluginsReady, pluginsSettled);
        if (result != PluginRevealResult.NotInstalled || ShuttingDown)
        {
            return;
        }

        // The wait may outlast the window: a hidden owner cannot host the dialog.
        ShowMainWindow(window);
        await new MessageDialogWindow().ShowMessageAsync(
            Loc.Instance["Plugins.PageNotFoundTitle"],
            Loc.Instance.GetString("Plugins.PageNotFound", page.PluginId ?? "")
        );
    }

    /// <summary>
    ///     Fire-and-forget a hotkey-triggered async action: starts the task and
    ///     never blocks the handler. Failures are logged rather than crashing the
    ///     app or vanishing as an unobserved task exception.
    /// </summary>
    private static void FireAndForget(Task task) =>
        task.ContinueWith(
            static t => Debug.WriteLine($"[App] Background hotkey action failed: {t.Exception}"),
            TaskContinuationOptions.OnlyOnFaulted);

    private static void RegisterSigtermShutdown(
        IServiceProvider services,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            X11OpenWindows.WarmUp();
            s_sigtermShutdown ??= SigtermShutdown.Register(
                () =>
                {
                    X11OpenWindows.UnmapAll();
                    X11OpenWindows.KeepUnmapping(() => ClosePermitted);
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (ShuttingDown)
                        {
                            return;
                        }

                        ShuttingDown = true;
                        _ = ShutdownAndExitAsync(services, desktop);
                    });
                },
                () => ForceExitAfterSigterm(services));
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[App] Failed to register SIGTERM handler: {ex.Message}");
        }
    }

    // The normal quit hung before restoring what dictation changed, so restore it directly.
    // Nothing is traced until then: the stdout listener blocks while its pipe is full.
    private static void ForceExitAfterSigterm(IServiceProvider services)
    {
        var failures = TryRestoreAudioAndMedia(services);
        // Bounded like the trace: a failed save is traced too.
        Task.WaitAny(
            [Task.Run(() => services.GetService<PluginManager>()?.StopSwitching())],
            s_forcedExitTraceBudget
        );
        TraceWithin(
            s_forcedExitTraceBudget,
            ["[App] Quit after SIGTERM did not finish in time; forcing exit.", .. failures]
        );

        XConnectionLoss.ClaimExit();
        // 128 + SIGTERM, the status of a process the signal ended.
        SigtermShutdown.ExitImmediately(143);
    }

    // The parts of TearDownAsync whose effects outlast the process, most important first. A normal quit can
    // be running at the same time.
    private static void CleanUpAfterXConnectionLoss(IServiceProvider services)
    {
        // New launches then wait for this process to end instead of handing off to it.
        ShuttingDown = true;
        List<string> failures = [];
        Try("History", () => services.GetService<HistoryRetentionCoordinator>()?.HandleShutdown());
        // After History, so the text it dropped leaves the index too.
        Try("History search", () => services.GetService<HistorySearchIndexer>()?.StopAsync().Wait());
        Try(
            "Session audio",
            () => services.GetService<SessionAudioFileService>()
                ?.ApplyRetention(services.GetRequiredService<ISettingsService>().Current)
        );
        // Their pactl children would outlive the process.
        Try("pactl", PactlDefaultDeviceWatcher.DisposeAll);
        failures.AddRange(TryRestoreAudioAndMedia(services));
        // Saves the choice for a plugin that is still switching. Last, since a hanging plugin can block it.
        Try("Plugin switches", () => services.GetService<PluginManager>()?.StopSwitching());
        TraceWithin(s_forcedExitTraceBudget, ["[App] The X connection was lost; exiting.", .. failures]);
        return;

        void Try(string part, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failures.Add($"[App] {part} clean-up after losing X failed: {ex.Message}");
            }
        }
    }

    // _exit drops whatever is still unwritten, so a blocked listener cannot hold the process.
    private static void TraceWithin(TimeSpan budget, IReadOnlyList<string> messages)
    {
        Task.Run(() =>
            {
                foreach (var message in messages)
                {
                    SafeTrace(message);
                }
            })
            .Wait(budget);
    }

    // Normally DictationOrchestrator.Dispose does this; teardown paths that skip it call this instead.
    private static void RestoreAudioAndMedia(IServiceProvider services)
    {
        foreach (var failure in TryRestoreAudioAndMedia(services))
        {
            Trace.WriteLine(failure);
        }
    }

    // Both services are idempotent and run pactl/playerctl outside their locks. Each blocks for
    // a bounded wait on a duck or pause still in flight, which needs no UI thread to finish.
    // Failures are returned rather than traced, so the caller decides whether tracing is safe.
    private static List<string> TryRestoreAudioAndMedia(IServiceProvider services)
    {
        List<string> failures = [];
        try
        {
            services.GetService<IAudioDuckingService>()
                ?.RestoreAudioForShutdown(DictationOrchestrator.s_systemAudioSettleTimeout);
        }
        catch (Exception ex)
        {
            failures.Add($"[App] RestoreAudio during shutdown failed: {ex.Message}");
        }

        try
        {
            services.GetService<IMediaPauseService>()
                ?.ResumeMediaForShutdown(DictationOrchestrator.s_systemAudioSettleTimeout);
        }
        catch (Exception ex)
        {
            failures.Add($"[App] ResumeMedia during shutdown failed: {ex.Message}");
        }

        return failures;
    }

    private static async Task ShutdownAndExitAsync(
        IServiceProvider services,
        IClassicDesktopStyleApplicationLifetime desktop,
        int exitCode = 0)
    {
        try
        {
            await TearDownAsync(services);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Teardown failed during shutdown: {ex.Message}");
        }
        finally
        {
            ClosePermitted = true;
            // Must call Shutdown explicitly: DictationOverlayWindow is always-shown
            // (backlog #16 Opacity workaround) so OnLastWindowClose never fires.
            desktop.Shutdown(exitCode);
        }
    }

    private static void StartLocalDiagnosticLog(LocalDiagnosticLogService log)
    {
        try
        {
            log.Start();
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                if (args.ExceptionObject is Exception error)
                {
                    log.CaptureCrash(error, "app.crash");
                }
            };
            // The scheduler wraps the fault; its type and stack are on the inner exception.
            TaskScheduler.UnobservedTaskException += (_, args) => log.CaptureException(
                args.Exception.InnerExceptions is [var single] ? single : args.Exception,
                "task.unobserved-exception");
            BootTrace.Stage("diagnosticLog.Start");
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Diagnostics] Startup failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    ///     Best-effort ordered shutdown of services that own native threads.
    ///     Runs before desktop.Shutdown() so the Host isn't left racing
    ///     libuiohook / PortAudio on exit.
    /// </summary>
    internal static async Task TearDownAsync(IServiceProvider services)
    {
        try
        {
            if (services.GetService<LocalDataExportService>() is { } exports)
            {
                await exports.StopAsync().WaitAsync(s_shutdownQuiesceBudget);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when shutdown interrupted an export.
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[App] Data export shutdown failed: {ex.GetType().Name}");
        }

        try
        {
            services.GetRequiredService<SentryTelemetryService>().Shutdown();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Telemetry] Shutdown failed: {ex.Message}");
        }

        try
        {
            services.GetService<LocalDiagnosticLogService>()?.Dispose();
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[Diagnostics] Shutdown failed: {ex.GetType().Name}");
        }


        try
        {
            var retention = services.GetService<HistoryRetentionCoordinator>();
            retention?.HandleShutdown();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] History retention shutdown failed: {ex.Message}");
        }

        try
        {
            var tray = services.GetService<TrayIconService>();
            tray?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Tray dispose failed: {ex.Message}");
        }

        // A native decoder may still hold the model lease after cancellation.
        var watchFolderDrained = true;
        try
        {
            if (services.GetService<WatchFolderService>() is { } watcher)
            {
                watchFolderDrained = await Task.Run(watcher.QuiesceAsync)
                    .WaitAsync(s_shutdownQuiesceBudget)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            watchFolderDrained = false;
            Debug.WriteLine($"[App] Watch folder shutdown failed: {ex.GetType().Name}");
        }

        var recorder = services.GetService<RecorderSectionViewModel>();
        var recorderDrained = true;
        try
        {
            if (recorder is not null)
            {
                recorderDrained = await recorder
                    .QuiesceAsync(s_shutdownQuiesceBudget)
                    .WaitAsync(s_shutdownQuiesceBudget + TimeSpan.FromSeconds(1))
                    .ConfigureAwait(false);
                if (!recorderDrained)
                {
                    Debug.WriteLine(
                        "[App] Recorder quiesce did not settle within the shutdown budget."
                    );
                }
            }
        }
        catch (TimeoutException ex)
        {
            recorderDrained = false;
            Debug.WriteLine($"[App] Recorder quiesce timed out: {ex.Message}");
        }
        catch (Exception ex)
        {
            recorderDrained = false;
            Debug.WriteLine($"[App] Recorder quiesce failed: {ex.Message}");
        }

        var httpApi = services.GetService<HttpApiService>();
        var httpApiDrained = true;
        try
        {
            if (httpApi is not null)
            {
                httpApiDrained = await httpApi
                    .QuiesceAsync(s_shutdownQuiesceBudget)
                    .WaitAsync(s_shutdownQuiesceBudget + TimeSpan.FromSeconds(1))
                    .ConfigureAwait(false);
            }
        }
        catch (TimeoutException ex)
        {
            httpApiDrained = false;
            Debug.WriteLine($"[App] HTTP API quiesce timed out: {ex.Message}");
        }
        catch (Exception ex)
        {
            httpApiDrained = false;
            Debug.WriteLine($"[App] HTTP API quiesce failed: {ex.Message}");
        }

        try
        {
            // After the recorder and HTTP API drains, so the last sweep also removes what an admitted
            // DELETE /v1/history dropped. A drain that failed still gets it, within its own budget.
            // A batch in progress finishes first; SQLite waits at most a few seconds for its file.
            var historySearch = services.GetService<HistorySearchIndexer>();
            if (historySearch is not null)
            {
                await historySearch.StopAsync().WaitAsync(s_historySearchStopBudget).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] History search shutdown failed: {ex.GetType().Name}");
        }

        // Recorder quiesce leaves an active capture alone. Once API starts have drained,
        // give even a late notification ID a bounded chance to be withdrawn before exit.
        try
        {
            if (services.GetService<RecorderIndicatorService>() is { } indicator)
            {
                indicator.Dispose();
                await indicator.PendingCloses.WaitAsync(s_shutdownQuiesceBudget).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Dismissing recorder notices failed: {ex.Message}");
        }

        // After the HTTP quiesce: an admitted PUT /v1/profiles/toggle handler calls
        // into HotkeyService, so disposing it (or the control socket) before the
        // drain completes would let a live request touch a disposed service. Still
        // unconditional — even on a failed drain the libuiohook threads must not
        // race process exit, and a handler that outlived its budget is already lost.
        try
        {
            var hotkey = services.GetService<HotkeyService>();
            hotkey?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Hotkey dispose failed: {ex.Message}");
        }

        try
        {
            var controlSocket = services.GetService<ControlSocketServer>();
            controlSocket?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Control socket dispose failed: {ex.Message}");
        }

        try
        {
            // Reap the pactl subscribe child even when an HTTP handler outlives the drain budget.
            // Audio disposal also stops it when follow-default is active; disposing the singleton
            // here covers every configuration and prevents the child from being orphaned to init.
            var deviceWatcher = services.GetService<IDefaultDeviceChangeWatcher>();
            deviceWatcher?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Default-device watcher dispose failed: {ex.Message}");
        }

        try
        {
            // Ducking watches for new streams with its own pactl subscribe child.
            (services.GetService<IAudioDuckingService>() as IDisposable)?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Audio ducking dispose failed: {ex.Message}");
        }

        try
        {
            var playback = services.GetService<AudioPlaybackService>();
            playback?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Playback dispose failed: {ex.Message}");
        }

        var shutdownDecision = ApplyHttpApiDrainResult(httpApiDrained, recorderDrained, watchFolderDrained);
        if (!shutdownDecision.DisposeDependencies)
        {
            // Fail fast into process exit after a worker drain failure and after
            // reaping the default-device watcher and playback. Deliberately skip dictation,
            // audio, and model cleanup; Program observes SkipProviderDisposal and skips the
            // provider too, so those DI-owned dependencies are not disposed underneath the
            // recorder, watch folder or HTTP handler that outlived its drain budget.
            // Audio and media are still restored: nothing else will.
            Debug.WriteLine(
                "[App] Recorder, watch folder or HTTP API drain failed; skipping dependent and provider disposal before process exit."
            );
            RestoreAudioAndMedia(services);
            return;
        }

        var dictation = services.GetService<DictationOrchestrator>();
        try
        {
            if (dictation is not null
                && !await dictation.CloseToggleGateAsync().ConfigureAwait(false))
            {
                Debug.WriteLine(
                    "[App] Dictation toggle gate did not go idle within the close budget."
                );
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Dictation toggle-gate close failed: {ex.Message}");
        }

        var recoveryDrained = dictation is null || await dictation.CancelRecoveryAndDrainAsync().ConfigureAwait(false);
        if (!ApplyRecoveryDrainResult(recoveryDrained))
        {
            Debug.WriteLine("[App] Recovery is still running; skipping dictation, audio, model and provider disposal.");
            RestoreAudioAndMedia(services);
            return;
        }

        DisposeDictationBeforeAudio(
            dictation,
            services.GetService<AudioRecordingService>()
        );

        try
        {
            services.GetService<SessionAudioFileService>()?.ApplyRetention(services.GetRequiredService<ISettingsService>().Current);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Session audio cleanup failed: {ex.Message}");
        }

        try
        {
            var models = services.GetService<ModelManagerService>();
            if (models is not null)
            {
                await models.UnloadModelAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Model unload failed: {ex.Message}");
        }

        try
        {
            httpApi?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] HTTP API dispose failed: {ex.Message}");
        }

        try
        {
            var sessionResults = services.GetService<DictationSessionResultStore>();
            sessionResults?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Dictation session result store dispose failed: {ex.Message}");
        }
    }

    internal static bool SkipProviderDisposal =>
        Volatile.Read(ref s_skipProviderDisposal) != 0;

    internal static bool ApplyRecoveryDrainResult(bool recoveryDrained)
    {
        if (recoveryDrained)
            return true;

        Volatile.Write(ref s_skipProviderDisposal, 1);
        return false;
    }

    internal static ShutdownDisposalDecision ApplyHttpApiDrainResult(
        bool httpApiDrained,
        bool recorderDrained,
        bool watchFolderDrained = true
    )
    {
        var drainsSettled = httpApiDrained && recorderDrained && watchFolderDrained;
        var decision = new ShutdownDisposalDecision(
            DisposeDependencies: drainsSettled,
            SkipProviderDisposal: !drainsSettled
        );
        Volatile.Write(
            ref s_skipProviderDisposal,
            decision.SkipProviderDisposal ? 1 : 0
        );
        return decision;
    }

    internal static void ResetShutdownDisposalDecisionForTests()
    {
        Volatile.Write(ref s_skipProviderDisposal, 0);
    }

    internal readonly record struct ShutdownDisposalDecision(
        bool DisposeDependencies,
        // ReSharper disable once MemberHidesStaticFromOuterClass -- deliberately mirrors the
        // App.SkipProviderDisposal flag this decision component feeds.
        bool SkipProviderDisposal
    );

    internal static void DisposeDictationBeforeAudio(
        IDisposable? dictation,
        IDisposable? audio
    )
    {
        try
        {
            dictation?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Dictation dispose failed: {ex.Message}");
        }

        try
        {
            audio?.Dispose();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Audio dispose failed: {ex.Message}");
        }
    }

    internal static bool RouteRecentTranscriptionFeedback(
        Func<string, bool, bool> publishFeedback,
        IErrorLogService errorLog,
        string message,
        bool isError
    )
    {
        Debug.WriteLine(
            $"[RecentTranscriptions] {(isError ? "Error" : "Info")}: {message}"
        );
        var published = publishFeedback(message, isError);
        if (isError)
        {
            errorLog.AddEntry(
                "Recent transcription insertion failed. Install wl-clipboard on Wayland or xclip on X11 for clipboard access. For automatic paste, set up ydotool on GNOME/KDE Wayland, install wtype or ydotool on other Wayland compositors, or install xdotool on X11.",
                ErrorCategory.Insertion
            );
        }

        return published;
    }

    private static Task<BootstrapReport> BootstrapAsync(IServiceProvider services)
    {
        BootTrace.Stage("BootstrapAsync begin");
        var stages = CreateBootstrapStages(services);
        var errorLog = services.GetService<IErrorLogService>();
        return new BootstrapRunner(stages, errorLog).RunAsync();
    }

    internal static IReadOnlyList<BootstrapStage> CreateBootstrapStages(
        IServiceProvider services
    )
    {
        return
        [
            new(
                BootstrapStageNames.AppImageAutostartRepair,
                [],
                StartupService.RepairAppImageEntryAsync,
                Required: false
            ),
            new(
                BootstrapStageNames.HistoryLoad,
                [],
                async () =>
                {
                    var history = services.GetRequiredService<IHistoryService>();
                    await history.EnsureLoadedAsync();
                    BootTrace.Stage("history.EnsureLoadedAsync");
                },
                Required: false
            ),
            new(
                BootstrapStageNames.HistorySearchIndex,
                [],
                () =>
                {
                    // Background work after a startup delay; it loads History itself, so it needs no History load stage.
                    services.GetRequiredService<HistorySearchIndexer>().Start();
                    return Task.CompletedTask;
                },
                Required: false
            ),
            new(
                BootstrapStageNames.SessionCleanup,
                [],
                () =>
                {
                    var sessionAudio = services.GetRequiredService<SessionAudioFileService>();
                    var settings = services.GetRequiredService<ISettingsService>().Current;
                    sessionAudio.RecoverInterrupted(settings);
                    sessionAudio.ApplyRetention(settings);
                    return Task.CompletedTask;
                },
                Required: false
            ),
            new(
                BootstrapStageNames.AudioConfiguration,
                [],
                () =>
                {
                    var settings = services.GetRequiredService<ISettingsService>();
                    var audio = services.GetRequiredService<AudioRecordingService>();
                    ApplyConfiguredMicrophone(audio, settings);
                    BootTrace.Stage("audio configured");
                    return Task.CompletedTask;
                },
                Required: false
            ),
            new(
                BootstrapStageNames.RecorderRecovery,
                [],
                () => services.GetRequiredService<RecorderSectionViewModel>().RecoverInterruptedAsync(),
                Required: false
            ),
            new(
                BootstrapStageNames.BundledPluginDeployment,
                [],
                async () =>
                {
                    var deployer = services.GetRequiredService<BundledPluginDeployer>();
                    // Off the UI thread: a post-upgrade redeploy copies and fsyncs every bundled plugin.
                    await Task.Run(deployer.DeployIfMissing);
                    BootTrace.Stage("BundledPluginDeployer.DeployIfMissing");
                },
                Required: false
            ),
            new(
                BootstrapStageNames.PluginInitialization,
                [BootstrapStageNames.BundledPluginDeployment],
                async () =>
                {
                    await RestoreDefaultModelStorageAsync(services.GetRequiredService<ISettingsService>());
                    var pluginManager = services.GetRequiredService<PluginManager>();
                    await pluginManager.InitializeAsync();
                    BootTrace.Stage("PluginManager.InitializeAsync");
                    MigrateLlmSelections();
                    // Again after a provider's catalog changes, e.g. when validating a key replaces its
                    // models. On the UI thread, where settings edits commit.
                    pluginManager.PluginStateChanged += (_, _) => Dispatcher.UIThread.Post(MigrateLlmSelections);
                    return;

                    void MigrateLlmSelections()
                    {
                        try
                        {
                            LlmSelectionMigration.Apply(
                                pluginManager.LlmProviders,
                                services.GetRequiredService<ISettingsService>()
                            );
                        }
                        catch (Exception ex)
                        {
                            // A failed rewrite leaves the saved selections, which still resolve per request.
                            Debug.WriteLine($"[App] LLM selection migration failed: {ex.Message}");
                        }
                    }
                },
                Required: false
            ),
            new(
                BootstrapStageNames.RetentionInitialization,
                [],
                () =>
                {
                    var historyRetention =
                        services.GetRequiredService<HistoryRetentionCoordinator>();
                    // Backfill statistics before retention removes existing history.
                    _ = services.GetRequiredService<IUsageStatisticsService>();
                    historyRetention.Initialize();
                    return Task.CompletedTask;
                },
                Required: false
            ),
            new(
                BootstrapStageNames.ModelMigration,
                [],
                () =>
                {
                    var modelManager = services.GetRequiredService<ModelManagerService>();
                    modelManager.MigrateSettings();
                    var profiles = services.GetRequiredService<IProfileService>();
                    ModelManagerService.MigrateProfiles(profiles);
                    modelManager.ApplyOneTimeModelMoves(profiles);
                    return Task.CompletedTask;
                },
                Required: false
            ),
            new(
                BootstrapStageNames.ModelAutoLoad,
                [BootstrapStageNames.ModelMigration],
                async () =>
                {
                    var settings = services.GetRequiredService<ISettingsService>();
                    var modelManager = services.GetRequiredService<ModelManagerService>();
                    var selectedModel = modelManager.ResolveCurrentModelId(settings.Current.SelectedModelId);
                    if (
                        !string.IsNullOrEmpty(selectedModel)
                        && modelManager.IsDownloaded(selectedModel)
                    )
                    {
                        try
                        {
                            await modelManager.LoadModelAsync(selectedModel);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[App] Auto-load model failed: {ex.Message}");
                            throw;
                        }
                    }
                },
                Required: false
            ),
            new(
                BootstrapStageNames.WatchFolderAutoStart,
                [BootstrapStageNames.PluginInitialization],
                () =>
                {
                    services
                        .GetRequiredService<FileTranscriptionSectionViewModel>()
                        .TryAutoStartWatchFolder();
                    return Task.CompletedTask;
                },
                Required: false
            ),
        ];
    }

    // Runs before the plugins look for their models.
    private static async Task RestoreDefaultModelStorageAsync(ISettingsService settings)
    {
        try
        {
            var stayed = await new LocalModelStorageService(settings).RestoreDefaultLayoutAsync();
            if (stayed.Count > 0)
            {
                Trace.WriteLine($"[App] Model files already in the default folder, old copies kept: {string.Join(", ", stayed)}");
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[App] Could not restore the default model storage: {ex.Message}");
        }
    }

    /// <summary>
    ///     Daily GitHub release check for the app's lifetime. Detached from the bootstrap task so a
    ///     slow/unreachable network doesn't delay first-run onboarding (which awaits bootstrap).
    ///     Failures are swallowed inside the service; a found update drives the banner via
    ///     <c>UpdateCheckService.ResultChanged</c> and a one-time desktop notification.
    /// </summary>
    private static async Task RunStartupUpdateCheckAsync(IServiceProvider services)
    {
        try
        {
            var updateCheck = services.GetRequiredService<UpdateCheckService>();
            var notifier = services.GetRequiredService<UpdateNotificationService>();
            var dictation = services.GetRequiredService<DictationOrchestrator>();
            await updateCheck.RunBackgroundChecksAsync(() => dictation.IsRecording, notifier.NotifyAsync);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Background update check failed: {ex.Message}");
        }
    }

    // Trace.WriteLine can throw (e.g. a broken-stdout ConsoleTraceListener); this runs
    // inside the never-faulting deferred bootstrap path (see BootstrapDeferredAsync), so
    // failures here are swallowed rather than propagated.
    private static void SafeTrace(string message)
    {
        try
        {
            Trace.WriteLine(message);
        }
        catch
        {
            // Nowhere left to report to; dropping the diagnostic beats faulting the task.
        }
    }

    // Invariant: the returned task never faults. It is awaited inside an async-void UI
    // handler (main.Opened), where a faulted task would escape into Avalonia's dispatcher
    // and crash; when onboarding is complete nothing awaits it, so a fault would surface as
    // an unobserved TaskScheduler exception. Every failure is captured into the report.
    private async Task<BootstrapReport> BootstrapDeferredAsync(IServiceProvider services)
    {
        try
        {
            // No stage yields on its own; without this they all run before the main window shows.
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            var report = await BootstrapAsync(services);
            LastBootstrapReport = report;
            return report;
        }
        catch (RequiredBootstrapStageException ex)
        {
            LastBootstrapReport = ex.Report;
            SafeTrace(ex.Message);
            return ex.Report;
        }
        catch (Exception ex)
        {
            SafeTrace($"[App] Deferred bootstrap failed: {ex}");
            var report = new BootstrapReport(
                [
                    new BootstrapStageOutcome(
                        "Bootstrap",
                        Required: false,
                        BootstrapStageStatus.Failed,
                        ex
                    ),
                ]
            );
            LastBootstrapReport = report;
            return report;
        }
    }

    internal static class BootstrapStageNames
    {
        public const string AppImageAutostartRepair = "AppImage autostart repair";
        public const string HistoryLoad = "History load";
        public const string HistorySearchIndex = "History search index";
        public const string SessionCleanup = "Session cleanup";
        public const string AudioConfiguration = "Audio configuration";
        public const string RecorderRecovery = "Recorder recovery";
        public const string BundledPluginDeployment = "Bundled-plugin deployment";
        public const string PluginInitialization = "Plugin initialization";
        public const string RetentionInitialization = "Retention initialization";
        public const string ModelMigration = "Model migration";
        public const string ModelAutoLoad = "Model auto-load";
        public const string WatchFolderAutoStart = "Watch-folder auto-start";
    }

    internal sealed record BootstrapStage(
        string Name,
        IReadOnlyList<string> Dependencies,
        Func<Task> Action,
        bool Required
    );

    internal enum BootstrapStageStatus
    {
        Succeeded,
        Failed,
        Skipped,
    }

    internal sealed record BootstrapStageOutcome(
        string Name,
        bool Required,
        BootstrapStageStatus Status,
        Exception? Exception = null,
        string? SkippedDueTo = null
    );

    internal sealed class BootstrapReport
    {
        public BootstrapReport(IReadOnlyList<BootstrapStageOutcome> outcomes)
        {
            Outcomes = outcomes;
        }

        public IReadOnlyList<BootstrapStageOutcome> Outcomes { get; }

        public bool IsDegraded =>
            Outcomes.Any(outcome => outcome.Status != BootstrapStageStatus.Succeeded);

        public IReadOnlyList<BootstrapStageOutcome> RequiredFailures =>
            Outcomes
                .Where(outcome =>
                    outcome.Required && outcome.Status != BootstrapStageStatus.Succeeded
                )
                .ToArray();
    }

    internal sealed class RequiredBootstrapStageException : Exception
    {
        public RequiredBootstrapStageException(BootstrapReport report)
            : base(
                $"Required bootstrap stage(s) failed: {string.Join(
                    ", ",
                    report.RequiredFailures.Select(outcome => outcome.Name)
                )}"
            )
        {
            Report = report;
        }

        public BootstrapReport Report { get; }
    }

    internal sealed class BootstrapRunner
    {
        private readonly IErrorLogService? _errorLog;
        private readonly IReadOnlyList<BootstrapStage> _stages;

        public BootstrapRunner(
            IReadOnlyList<BootstrapStage> stages,
            IErrorLogService? errorLog = null
        )
        {
            _stages = stages;
            _errorLog = errorLog;
        }

        public async Task<BootstrapReport> RunAsync()
        {
            var outcomes = new List<BootstrapStageOutcome>(_stages.Count);
            var outcomesByName = new Dictionary<string, BootstrapStageOutcome>(
                StringComparer.Ordinal
            );

            foreach (var stage in _stages)
            {
                string? skippedDueTo = null;
                foreach (var dependency in stage.Dependencies)
                {
                    // ReSharper disable once InvertIf -- the positive form states the skip condition
                    // directly; inverting it into a `continue` guard reads worse here.
                    if (
                        !outcomesByName.TryGetValue(dependency, out var dependencyOutcome)
                        || dependencyOutcome.Status != BootstrapStageStatus.Succeeded
                    )
                    {
                        skippedDueTo = dependency;
                        break;
                    }
                }

                BootstrapStageOutcome outcome;
                if (skippedDueTo is not null)
                {
                    outcome = new(
                        stage.Name,
                        stage.Required,
                        BootstrapStageStatus.Skipped,
                        SkippedDueTo: skippedDueTo
                    );
                    SafeTrace(
                        $"[App] Bootstrap stage '{stage.Name}' skipped because dependency "
                            + $"'{skippedDueTo}' did not succeed."
                    );
                }
                else
                {
                    try
                    {
                        await stage.Action();
                        outcome = new(
                            stage.Name,
                            stage.Required,
                            BootstrapStageStatus.Succeeded
                        );
                    }
                    catch (Exception ex)
                    {
                        outcome = new(
                            stage.Name,
                            stage.Required,
                            BootstrapStageStatus.Failed,
                            Exception: ex
                        );
                        SafeTrace($"[App] Bootstrap stage '{stage.Name}' failed: {ex}");
                        TryWriteErrorLog(stage.Name, ex);
                    }
                }

                outcomes.Add(outcome);
                outcomesByName.Add(stage.Name, outcome);
            }

            var report = new BootstrapReport(outcomes);
            // ReSharper disable once ConvertIfStatementToReturnStatement -- the suggested
            // `return cond ? throw ... : report;` obscures the failure path.
            if (report.RequiredFailures.Count > 0)
            {
                throw new RequiredBootstrapStageException(report);
            }

            return report;
        }

        private void TryWriteErrorLog(string stageName, Exception exception)
        {
            if (_errorLog is null)
            {
                return;
            }

            try
            {
                _errorLog.AddEntry(
                    $"Bootstrap stage '{stageName}' failed: {exception.Message}"
                );
            }
            catch (Exception errorLogException)
            {
                SafeTrace(
                    "[App] Could not write bootstrap failure to the error log: "
                        + errorLogException
                );
            }
        }
    }

    internal static void ApplyConfiguredMicrophone(
        AudioRecordingService audio,
        ISettingsService settings
    )
    {
        var configuredIndex = settings.Current.SelectedMicrophoneDevice;
        var configuredId = settings.Current.SelectedMicrophoneDeviceId;

        // Follow-default (automatic): put the service into follow mode and leave the
        // pinned index unset — the OS default is re-resolved at capture time. Persist
        // nothing here (the sentinel is already saved).
        if (AudioRecordingService.IsFollowSystemDefault(configuredId))
        {
            audio.FollowSystemDefault = true;
            audio.SelectedDeviceIndex = null;
            return;
        }

        if (!configuredIndex.HasValue && string.IsNullOrWhiteSpace(configuredId))
        {
            return;
        }

        try
        {
            var resolved = audio.ResolveConfiguredDevice(configuredIndex, configuredId);
            if (resolved is null)
            {
                audio.SelectedDeviceIndex = null;
                return;
            }

            audio.FollowSystemDefault = false;
            audio.SelectedDeviceIndex = resolved.Index;

            // ReSharper disable once InvertIf -- subjective nesting-style suggestion; kept as-is.
            if (resolved.Index != configuredIndex || resolved.PersistentId != configuredId)
            {
                var raced = false;
                settings.Update(current =>
                {
                    if (
                        current.SelectedMicrophoneDevice != configuredIndex
                        || current.SelectedMicrophoneDeviceId != configuredId
                    )
                    {
                        // A newer selection landed after this restore captured its
                        // inputs; persisting the stale resolution would overwrite
                        // the user's choice.
                        raced = true;
                        return current;
                    }

                    // Update may retry the delegate; only the final run decides.
                    raced = false;
                    return current with
                    {
                        SelectedMicrophoneDevice = resolved.Index,
                        SelectedMicrophoneDeviceId = resolved.PersistentId,
                    };
                });

                if (raced)
                {
                    // Re-run against the newer selection so the audio service does
                    // not keep the stale device applied above. Recurs only while
                    // yet-newer selections keep landing, so it is self-limiting.
                    ApplyConfiguredMicrophone(audio, settings);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[App] Failed to restore microphone selection: {ex.Message}");
        }
    }
}
