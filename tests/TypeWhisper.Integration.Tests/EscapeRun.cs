using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Hotkey;
using TypeWhisper.Linux.Services.Hotkey.Evdev;
using TypeWhisper.Linux.Services.Ipc;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>A point that a test holds and lets go of.</summary>
internal sealed class Stage
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Entered => BoundedTest.WaitAsync(_entered.Task);

    internal Task HoldAsync(CancellationToken ct = default)
    {
        _entered.TrySetResult();
        return _released.Task.WaitAsync(ct);
    }

    /// <summary>Ends by itself, so a failed test leaves no blocked thread behind.</summary>
    internal void Block() => TimedOut = !HoldAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(4));

    internal bool TimedOut { get; private set; }

    internal void Release() => _released.TrySetResult();
}

/// <summary>Real keys down to the services; only the key reader, microphone, engine, AI and clipboard are fake.</summary>
internal sealed class EscapeRun : IAsyncDisposable
{
    internal const string Selected = "selected source text";
    internal const string OldClipboard = "old clipboard";
    internal const int Dictate = 57, Transform = 20, Prompt = 25;
    private const int Escape = 1, Ctrl = 29, Shift = 42;
    private readonly KeyReader _keys = new();

    private EscapeRun()
    {
    }

    // "codex" is typed into, so that every insertion can be read from Typed.
    internal OrchestratorCompositionFixture Fixture { get; } =
        new(focusedApp: ("codex", "Editor"), focusedWindowId: "integration-window");
    internal HotkeyService Hotkey => Get<HotkeyService>();
    internal TransformSelectionService Transforms => Get<TransformSelectionService>();
    internal PromptPaletteService Prompts => Get<PromptPaletteService>();
    internal DictationOverlayState Overlay => Get<OverlayCoordinator>().PresentedState;
    internal GatedAi Ai { get; } = new();
    internal ConcurrentQueue<string> Warnings { get; } = new();
    /// <summary>Held while a message window is open.</summary>
    internal Task MessageClosed { get; set; } = Task.CompletedTask;
    internal Action? OnCopy { get; set; }
    internal List<string> Messages => [.. Warnings];
    internal IReadOnlyList<string> Inserted => Fixture.InsertionPlatform.Typed;
    internal List<string> ErrorLog => [.. Get<IErrorLogService>().Entries.Select(entry => entry.Message)];
    internal string? KeptAnswer => Fixture.RecentStore.LatestEntry([])?.FinalText;

    internal static async Task<EscapeRun> CreateAsync()
    {
        var run = new EscapeRun();
        var fixture = run.Fixture;
        SetField(fixture.PluginManager, "_llmProviders", new List<ILlmProviderRole> { run.Ai });
        await fixture.InsertionPlatform.SetClipboardTextAsync(OldClipboard);
        fixture.InsertionPlatform.OnCopy = () =>
        {
            run.OnCopy?.Invoke();
            _ = fixture.InsertionPlatform.SetClipboardTextAsync(Selected);
        };
        SetField(run.Transforms, "_showWarningDialog", new Func<string, Task>(run.ShowMessageAsync));
        run.Prompts.Warn = run.ShowMessageAsync;

        var hotkey = run.Hotkey;
        SetField(hotkey, "_selector", new BackendSelector(
            () => new EvdevGlobalShortcutBackend(fixture.SessionActivity, new Keyboards(), run._keys)));
        hotkey.Mode = RecordingMode.Toggle;
        await hotkey.SwitchBackendAsync();
        Assert.True(hotkey.TrySetTransformSelectionHotkeyFromString("Ctrl+Shift+T"));
        // As wired in App.axaml.cs.
        hotkey.TransformSelectionRequested += (_, _) => _ = run.Transforms.ToggleAsync();
        hotkey.PromptActionHotkeyTriggered += (_, id) => _ = run.Prompts.ExecuteActionDirectAsync(id);
        run.AddPromptAction(pluginId: null);
        return run;
    }

    internal void AddPromptAction(string? pluginId)
    {
        var actions = Get<IPromptActionService>();
        if (actions.Actions.FirstOrDefault(action => action.Id == "direct") is { } existing)
            actions.DeleteAction(existing.Id);
        actions.AddAction(new PromptAction
        {
            Id = "direct", Name = "Direct", SystemPrompt = "Rewrite.", TargetActionPluginId = pluginId,
        });
        Assert.Empty(Hotkey.SetPromptActionHotkeys([new PromptActionHotkey("direct", SharpHook.Native.KeyCode.VcP,
            SharpHook.Native.ModifierMask.LeftCtrl | SharpHook.Native.ModifierMask.LeftShift)]));
    }

    internal ScriptedAction InstallAction(Func<CancellationToken, Task<ActionResult>> execute)
    {
        AddPromptAction("test-action");
        var action = new ScriptedAction(execute);
        SetField(Fixture.PluginManager, "_actionPlugins", new List<IActionPlugin> { action });
        return action;
    }

    /// <summary>What a palette does once its window is closed; the window itself needs a UI.</summary>
    internal Task DeliverFromPaletteAsync(string name, Func<CancellationToken, Task<ActionResult>> execute) =>
        (Task)typeof(PromptPaletteService)
            .GetMethod("DeliverToActionPluginAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(Prompts, [new ScriptedAction(execute), new PromptAction { Id = name, Name = name, SystemPrompt = "x" },
                "answer", Selected, null])!;

    internal void PressEscape() => Tap(Escape);

    internal void Press(int key)
    {
        _keys.Emit(Ctrl, true);
        _keys.Emit(Shift, true);
        Tap(key);
        _keys.Emit(Shift, false);
        _keys.Emit(Ctrl, false);
    }

    /// <summary>Presses the transform shortcut and waits for the microphone.</summary>
    internal async Task RecordTransformAsync()
    {
        Press(Transform);
        await UntilAsync(() => Fixture.Audio.IsRecording && Overlay.IsRecording);
        Fixture.FeedNonSilentAudio();
    }

    internal async Task RecordDictationAsync()
    {
        // Two toggles within 350 ms count as one, and a timer can fire a little early.
        await Task.Delay(400);
        Press(Dictate);
        await UntilAsync(() => Fixture.Audio.IsRecording);
        Fixture.FeedNonSilentAudio();
    }

    /// <summary>A dictation that stays in its recognition until <paramref name="stage" /> is released.</summary>
    internal async Task StartSlowDictationAsync(Stage stage, string text)
    {
        EnqueueHeldText(stage, text, obeys: true);
        await RecordDictationAsync();
        await Task.Delay(400);
        Press(Dictate);
        await stage.Entered;
    }

    internal void EnqueueHeldText(Stage stage, string text, bool obeys) =>
        Fixture.Plugin.EnqueueResult(async ct =>
        {
            await stage.HoldAsync(obeys ? ct : CancellationToken.None);
            return new PluginTranscriptionResult(text, "en", 1);
        });

    internal static async Task UntilAsync(Func<bool> done, [CallerArgumentExpression(nameof(done))] string? what = null)
    {
        var deadline = DateTime.UtcNow + BoundedTest.s_innerTimeout;
        while (!done())
        {
            Assert.True(DateTime.UtcNow < deadline, $"never happened: {what}");
            await Task.Delay(10);
        }
    }

    internal static async Task<string?> SendAsync(string command)
    {
        using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await client.ConnectAsync(new UnixDomainSocketEndPoint(SocketPathResolver.ResolveControlSocketPath()));
        await using var stream = new NetworkStream(client);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { v = 1, cmd = command }) + "\n"));
        using var reader = new StreamReader(stream);
        return await BoundedTest.WaitAsync(reader.ReadLineAsync());
    }

    public ValueTask DisposeAsync() => Fixture.DisposeAsync();

    private T Get<T>() where T : notnull => Fixture.Provider.GetRequiredService<T>();

    private void Tap(int key)
    {
        _keys.Emit(key, true);
        _keys.Emit(key, false);
    }

    private Task ShowMessageAsync(string message)
    {
        Warnings.Enqueue(message);
        return MessageClosed;
    }

    private static void SetField(object target, string name, object value) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
         ?? throw new MissingFieldException(target.GetType().FullName, name)).SetValue(target, value);

    internal sealed class GatedAi : ILlmProviderRole
    {
        private int _requests;
        internal Func<CancellationToken, Task<string>> Answer { get; set; } = _ => Task.FromResult("REWRITTEN");
        internal int Requests => Volatile.Read(ref _requests);
        internal CancellationToken Token { get; private set; }
        public string PluginId => "integration.gated-ai";
        public string ProviderName => "Gated AI";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("m", "M")];

        /// <summary>Blocks the calling thread before it returns a task.</summary>
        internal void HoldBlocking(Stage stage) => Answer = _ =>
        {
            stage.Block();
            return Task.FromResult("REWRITTEN");
        };

        internal void Hold(Stage stage, bool obeys) => Answer = async ct =>
        {
            await stage.HoldAsync(obeys ? ct : CancellationToken.None);
            return "REWRITTEN";
        };

        public Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
        {
            Interlocked.Increment(ref _requests);
            Token = ct;
            return Answer(ct);
        }

        public async IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt, string userText, string model, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return await ProcessAsync(systemPrompt, userText, model, ct);
        }
    }

    private sealed class Keyboards : IEvdevKeyboardEnumerator
    {
        public IEnumerable<string> EnumerateKeyboards() => ["/fake/event0"];
        public bool Exists(string path) => true;
    }

    private sealed class KeyReader : IEvdevDeviceReaderFactory
    {
        private Action<string, int, bool>? _onKey;

        public IEvdevDeviceReader Create(
            string path, Action<string, int, bool> onKeyEvent, Action<string, Exception> onFailure)
        {
            _onKey = onKeyEvent;
            return new Reader(path);
        }

        internal void Emit(int key, bool down) => _onKey!("/fake/event0", key, down);

        private sealed class Reader(string path) : IEvdevDeviceReader
        {
            public string Path => path;
            public bool TryStart() => true;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
