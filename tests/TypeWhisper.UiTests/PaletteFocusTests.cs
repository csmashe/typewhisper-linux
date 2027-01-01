using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.ActiveWindow;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>
///     Opens the real palettes from an editor on a desktop that acts like KWin with two monitors:
///     when a focused palette closes, another app on its monitor gets the focus.
/// </summary>
[Collection("ui")]
public sealed class PaletteFocusTests(UiSession ui)
{
    private const string Answer = "corrected text";

    [Fact]
    public Task RecentPalette_Pick_GoesIntoTheOriginalWindow() => RunRecentAsync(Key.Enter, (desktop, requests) =>
    {
        Assert.True(Assert.Single(requests).AutoPaste);
        Assert.Equal(Desktop.Editor, desktop.Focused);
        Assert.Equal(1, desktop.Activations);
    });

    [Fact]
    public Task RecentPalette_Escape_LeavesTheFocusAlone() => RunRecentAsync(Key.Escape, (desktop, requests) =>
    {
        Assert.Empty(requests);
        Assert.Equal(Desktop.OtherApp, desktop.Focused);
        Assert.Equal(0, desktop.Activations);
    });

    [Fact]
    public Task RecentPalette_EscapeRightAfterThePick_DropsIt() => RunRecentAsync(
        Key.Enter,
        (_, requests) => Assert.Empty(requests),
        escapeDuringActivation: true);

    [Fact]
    public Task PromptPalette_Answer_GoesIntoTheOriginalWindow() => RunPromptAsync(_ => { }, (desktop, platform, warnings) =>
    {
        Assert.Equal(Answer, string.Concat(platform.Typed));
        Assert.Equal(Desktop.Editor, desktop.Focused);
        Assert.Empty(warnings);
    });

    [Fact]
    public Task PromptPalette_UserMovesToAnotherAppWhileThePromptRuns_CopiesTheAnswer() => RunPromptAsync(
        run => run.UserSwitchesToOtherApp(),
        (desktop, platform, warnings) =>
        {
            AssertCopiedOnly(platform, warnings);
            Assert.Equal(Desktop.OtherApp, desktop.Focused);
            Assert.Equal(0, desktop.Activations);
        });

    [Fact]
    public Task PromptPalette_UserMovesToAnotherAppRightBeforeInserting_CopiesTheAnswer() => RunPromptAsync(
        // The first reading after the palette closed still shows the editor, the next one the other app.
        run => run.Desktop.SwitchAfterEditorReadings = 1,
        (desktop, platform, warnings) =>
        {
            AssertCopiedOnly(platform, warnings);
            Assert.Equal(Desktop.OtherApp, desktop.Focused);
        });

    [Fact]
    public Task PromptPalette_OriginalWindowUnreadable_CopiesTheAnswer() => RunPromptAsync(
        _ => { },
        (desktop, platform, warnings) =>
        {
            AssertCopiedOnly(platform, warnings);
            Assert.Equal(0, desktop.Activations);
        },
        unreadableAtStart: true);

    [Fact]
    public Task PromptPalette_EscapeWhileThePromptRuns_LeavesTheFocusAlone() => RunPromptAsync(
        run => run.Palette.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None),
        (desktop, platform, warnings) =>
        {
            Assert.Empty(platform.Typed);
            Assert.NotEqual(Answer, platform.Clipboard);
            Assert.Empty(warnings);
            Assert.Equal(Desktop.OtherApp, desktop.Focused);
            Assert.Equal(0, desktop.Activations);
        });

    [Fact]
    public Task PromptPalette_EscapeAfterTheFirstText_EndsWithoutAMessage() => RunPromptAsync(
        run => run.Palette.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None),
        (_, platform, warnings) =>
        {
            AssertNothingInserted(platform);
            Assert.Empty(warnings);
        },
        setUp: (_, provider) => provider.Partial = "corrected");

    [Fact]
    public Task PromptPalette_ServiceNeverAnswers_ShowsTheErrorOnce() => RunPromptAsync(
        _ => { },
        (_, platform, warnings) =>
        {
            AssertNothingInserted(platform);
            Assert.Equal("Prompt processing failed: The AI service took too long to answer.", Assert.Single(warnings));
        },
        setUp: (service, provider) =>
        {
            service.RequestDeadline = TimeSpan.FromMilliseconds(200);
            provider.Answers = false;
        });

    [Fact]
    public Task PromptPalette_ConnectionBreaksAfterTheFirstText_ShowsTheErrorOnce() => RunPromptAsync(
        _ => { },
        (_, platform, warnings) =>
        {
            AssertNothingInserted(platform);
            Assert.Equal("Prompt processing failed: Connection lost", Assert.Single(warnings));
        },
        setUp: (_, provider) =>
        {
            provider.Partial = "corrected";
            provider.StreamFailure = new PluginRequestException("Connection lost", PluginRequestFailureKind.Network);
        });

    private static void AssertNothingInserted(RecordingTextInsertionPlatform platform)
    {
        Assert.Empty(platform.Typed);
        Assert.Equal(0, platform.PasteAttemptCount);
        Assert.Equal("selected text", platform.Clipboard);
    }

    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local -- an assertion helper only checks its arguments.
    private static void AssertCopiedOnly(RecordingTextInsertionPlatform platform, IReadOnlyList<string> warnings)
    {
        Assert.Empty(platform.Typed);
        Assert.Equal(0, platform.PasteAttemptCount);
        Assert.Equal(Answer, platform.Clipboard);
        Assert.Equal(Loc.Instance["PromptPalette.FocusChangedCopied"], Assert.Single(warnings));
    }

    private Task<bool> RunRecentAsync(
        Key key,
        Action<Desktop, IReadOnlyList<TextInsertionRequest>> verify,
        bool escapeDuringActivation = false
    ) => ui.Session.Dispatch(async () =>
    {
        using var desktop = new Desktop();
        var requests = new List<TextInsertionRequest>();
        var service = new RecentTranscriptionsService(
            ui.Services.GetRequiredService<IHistoryService>(),
            new RecentTranscriptionStore(),
            () => true,
            () => null,
            desktop.TryGetActiveWindowAsync,
            request =>
            {
                requests.Add(request);
                return Task.FromResult(request.AutoPaste ? InsertionResult.Pasted : InsertionResult.CopiedToClipboard);
            },
            (_, _) => Task.CompletedTask,
            isWaylandSession: true,
            // ReSharper disable once AccessToDisposedClosure -- the test waits for the pick to finish before the desktop is disposed.
            activateWindowAsync: (window, ct) => desktop.TryActivateWindowAsync(window.WindowId!, ct)
        );
        var delivered = false;
        service.FeedbackRequested += (_, _) => delivered = true;
        service.RecordTranscription("recent", "transcribed text", DateTime.UtcNow, null, null);

        service.TogglePalette();
        var palette = await WaitForAsync(() => desktop.Opened.OfType<RecentTranscriptionsPaletteWindow>().SingleOrDefault());
        var closed = false;
        palette.Closed += (_, _) => closed = true;
        if (escapeDuringActivation)
        {
            desktop.Activating = () => palette.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
        }

        palette.KeyPressQwerty(key == Key.Enter ? PhysicalKey.Enter : PhysicalKey.Escape, RawInputModifiers.None);
        await WaitForAsync(() => closed && (delivered || key == Key.Escape || escapeDuringActivation) ? palette : null);

        verify(desktop, requests);
        // Without a result Dispatch would not wait for this body.
        return true;
    }, CancellationToken.None);

    private Task<bool> RunPromptAsync(
        Action<PromptRun> whileRunning,
        Action<Desktop, RecordingTextInsertionPlatform, IReadOnlyList<string>> verify,
        bool unreadableAtStart = false,
        Action<PromptPaletteService, GatedProvider>? setUp = null
    ) => ui.Session.Dispatch(async () =>
    {
        using var desktop = new Desktop();
        desktop.Unreadable = unreadableAtStart;
        var platform = new RecordingTextInsertionPlatform();
        platform.OnCopy = () => platform.SetClipboardTextAsync("selected text");
        var pluginManager = ui.Services.GetRequiredService<PluginManager>();
        var llmProviders = typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var originalProviders = llmProviders.GetValue(pluginManager);
        var provider = new GatedProvider();
        llmProviders.SetValue(pluginManager, new List<ILlmProviderRole> { provider });
        var prompts = new PromptActionService(Path.Join(UiEnvironment.Root, $"prompts-{Guid.NewGuid():N}.json"));
        prompts.AddAction(new PromptAction
        {
            Id = "palette-focus", Name = "Correct", SystemPrompt = "x", ProviderOverride = "plugin:gated:model",
        });
        var service = new PromptPaletteService(
            ui.Services,
            prompts,
            ui.Services.GetRequiredService<PromptProcessingService>(),
            new TextInsertionService(platform, ui.Services.GetRequiredService<IErrorLogService>()),
            ui.Services.GetRequiredService<RecentTranscriptionStore>(),
            pluginManager,
            new ActiveWindowService([desktop], ui.Services.GetRequiredService<AtSpiUrlExtractor>(), new HeadlessProcessRunner()),
            ui.Services.GetRequiredService<ActionPluginExecutionHost>(),
            ui.Services.GetRequiredService<DictationOrchestrator>(),
            ui.Services.GetRequiredService<OverlayCoordinator>()
        );
        setUp?.Invoke(service, provider);
        try
        {
            var run = service.TogglePaletteAsync();
            var palette = await WaitForAsync(() => desktop.Opened.OfType<PromptPaletteWindow>().SingleOrDefault(window => window.IsActive));
            palette.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await WaitForAsync(() => provider.Started ? provider : null);
            if (provider is { Partial: not null, StreamFailure: null })
            {
                await WaitForAsync(() => palette.FindControl<TextBlock>("ResultText")!.Text == provider.Partial ? palette : null);
            }

            desktop.Unreadable = false;
            whileRunning(new PromptRun(desktop, palette));
            if (provider.Answers)
            {
                provider.Response.TrySetResult(Answer);
            }

            var warnings = new List<string>();
            await WaitForAsync(() =>
            {
                foreach (var dialog in desktop.Opened.OfType<MessageDialogWindow>().Where(dialog => dialog.IsVisible).ToList())
                {
                    warnings.Add(dialog.FindControl<TextBlock>("MessageTextBlock")!.Text!);
                    dialog.Close();
                }

                return run.IsCompleted ? run : null;
            });
            await run;

            verify(desktop, platform, warnings);
            return true;
        }
        finally
        {
            llmProviders.SetValue(pluginManager, originalProviders);
        }
    }, CancellationToken.None);

    private static async Task<T> WaitForAsync<T>(Func<T?> read) where T : class
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(10))
        {
            if (read() is { } value)
            {
                return value;
            }

            await Task.Delay(10);
        }

        throw new TimeoutException("The palette did not get to the expected state.");
    }

    private sealed record PromptRun(Desktop Desktop, PromptPaletteWindow Palette)
    {
        public void UserSwitchesToOtherApp()
        {
            Desktop.Focused = Desktop.OtherApp;
            // The headless platform never takes the focus away from a window.
            typeof(WindowBase).GetMethod("HandleDeactivated", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(Palette, null);
            Assert.False(Palette.IsActive);
        }
    }

    private sealed class Desktop : IActiveWindowProvider, IActiveWindowActivator, IDisposable
    {
        public static readonly ActiveWindowSnapshot Editor = new("editor", "Document", "kwin-editor", "editor", "kwin");
        public static readonly ActiveWindowSnapshot OtherApp = new("browser", "Browser", "kwin-browser", "browser", "kwin");
        private static readonly ActiveWindowSnapshot s_palette = new("typewhisper", "Palette", "kwin-palette", "typewhisper", "kwin");

        private readonly IDisposable _openedSubscription;

        public Desktop()
        {
            _openedSubscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
            {
                Opened.Add(window);
                if (window is not (PromptPaletteWindow or RecentTranscriptionsPaletteWindow))
                {
                    return;
                }

                Focused = s_palette;
                window.Closed += (_, _) => Focused = Focused == s_palette ? OtherApp : Focused;
            });
        }

        public List<Window> Opened { get; } = [];
        public ActiveWindowSnapshot Focused { get; set; } = Editor;
        public int Activations { get; private set; }
        public bool Unreadable { get; set; }
        public Action? Activating { get; set; }

        /// <summary>The user switches to the other app after the editor was seen focused this many more times.</summary>
        public int? SwitchAfterEditorReadings { get; set; }

        public string Name => "kwin";

        public bool IsApplicable() => true;

        public Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct)
        {
            if (Unreadable)
            {
                return Task.FromResult<ActiveWindowSnapshot?>(null);
            }

            var current = Focused;
            // ReSharper disable once InvertIf -- inverting would duplicate the return.
            if (current == Editor && SwitchAfterEditorReadings is { } left)
            {
                SwitchAfterEditorReadings = left - 1;
                Focused = left <= 1 ? OtherApp : Editor;
            }

            return Task.FromResult<ActiveWindowSnapshot?>(current);
        }

        public Task<bool> TryActivateWindowAsync(string windowId, CancellationToken ct)
        {
            Activations++;
            Activating?.Invoke();
            Assert.Equal(Editor.WindowId, windowId);
            Focused = Editor;
            return Task.FromResult(true);
        }

        public void Dispose() => _openedSubscription.Dispose();
    }

    private sealed class GatedProvider : ILlmProviderRole
    {
        public TaskCompletionSource<string> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Started { get; private set; }
        public bool Answers { get; set; } = true;
        /// <summary>Streamed before the answer, or before <see cref="StreamFailure" />.</summary>
        public string? Partial { get; set; }
        public Exception? StreamFailure { get; set; }
        public string PluginId => "gated";
        public string ProviderName => "Gated";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("model", "model")];

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
        {
            Started = true;
            return Response.Task.WaitAsync(ct);
        }

        public async IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt, string userText, string model, [EnumeratorCancellation] CancellationToken ct)
        {
            Started = true;
            if (Partial is not null)
            {
                yield return Partial;
            }

            if (StreamFailure is not null)
            {
                throw StreamFailure;
            }

            yield return await ProcessAsync(systemPrompt, userText, model, ct);
        }
    }
}
