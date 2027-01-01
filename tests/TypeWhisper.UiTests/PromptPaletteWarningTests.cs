using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.Linux.Views;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class PromptPaletteWarningTests(UiSession ui)
{
    [Fact]
    public async Task Prompt_failure_warning_stays_above_the_focused_app()
    {
        await ui.Session.Dispatch(() =>
        {
            var opened = new List<Window>();
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened.Add(window));

            _ = PromptPaletteService.ShowWarningAsync("TypeWhisper", "Prompt processing failed: 402");

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!opened.OfType<MessageDialogWindow>().Any() && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
            }

            var dialog = Assert.Single(opened.OfType<MessageDialogWindow>());
            try
            {
                Assert.True(dialog.Topmost);
            }
            finally
            {
                dialog.Close();
            }
        }, CancellationToken.None);
    }

    // A window switch on GNOME can make wl-copy hang, so nothing reaches the app or the clipboard.
    [Theory]
    [InlineData(false, "RecentTranscriptions.InsertionFailed")]
    [InlineData(true, "PromptPalette.FocusChangedNotCopied")]
    public async Task Prompt_result_that_could_not_be_inserted_is_reported_and_kept(bool userLeft, string messageKey)
    {
        var platform = new RecordingTextInsertionPlatform();

        var shown = await RunPromptAsync(platform, window =>
        {
            platform.ClipboardWritesFail = true;
            window.Id = userLeft ? "2" : "1";
        });

        Assert.Contains($"{Loc.Instance[messageKey]}\n\n{Loc.Instance["PromptPalette.ResultKept"]}", shown);
        Assert.Equal(
            AnsweringProvider.Answer,
            ui.Services.GetRequiredService<RecentTranscriptionStore>().LatestEntry([])?.FinalText
        );
    }

    // wl-copy hangs because the user switched windows, so by the time its second try works they are elsewhere.
    [Fact]
    public async Task Prompt_result_is_not_pasted_when_the_user_leaves_while_it_is_being_copied()
    {
        var platform = new RecordingTextInsertionPlatform();

        var shown = await RunPromptAsync(platform, window => platform.OnClipboardWrite = _ => window.Id = "2");

        Assert.Contains(Loc.Instance["PromptPalette.FocusChangedCopied"], shown);
        Assert.Equal(0, platform.PasteAttemptCount);
        Assert.StartsWith(AnsweringProvider.Answer, platform.Clipboard);
    }

    // Started by hotkey there is no palette window, so a silent end looks as if nothing had happened.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prompt_that_is_never_answered_is_reported_once(bool streams)
    {
        var platform = new RecordingTextInsertionPlatform();

        var shown = await RunPromptAsync(
            platform,
            _ => { },
            palette => palette.RequestDeadline = TimeSpan.FromMilliseconds(200),
            new AnsweringProvider(() => { }) { Answers = false, Streams = streams });

        Assert.Contains("Prompt processing failed: The AI service took too long to answer.", shown);
        Assert.Empty(platform.Typed);
        Assert.Equal(0, platform.PasteAttemptCount);
        Assert.Equal("selected text", platform.Clipboard);
    }

    /// <summary>Runs a prompt on selected text and returns the texts of the one dialog it must open.</summary>
    private Task<List<string>> RunPromptAsync(RecordingTextInsertionPlatform platform, Action<FocusedWindow> onAnswer,
        Action<PromptPaletteService>? setUp = null, AnsweringProvider? provider = null)
    {
        return ui.Session.Dispatch(() =>
        {
            platform.OnCopy = () => platform.SetClipboardTextAsync("selected text");
            var window = new FocusedWindow();
            provider ??= new AnsweringProvider(() => onAnswer(window));

            var pluginManager = ui.Services.GetRequiredService<PluginManager>();
            var llmProviders = typeof(PluginManager).GetField("_llmProviders", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var originalProviders = llmProviders.GetValue(pluginManager);
            llmProviders.SetValue(pluginManager, new List<ILlmProviderRole> { provider });
            var prompts = new PromptActionService(Path.Join(UiEnvironment.Root, $"prompts-{Guid.NewGuid():N}.json"));
            prompts.AddAction(new PromptAction { Id = "answer", Name = "Answer", SystemPrompt = "x" });
            var palette = ActivatorUtilities.CreateInstance<PromptPaletteService>(
                ui.Services,
                prompts,
                new TextInsertionService(platform),
                ActivatorUtilities.CreateInstance<ActiveWindowService>(
                    ui.Services, (IEnumerable<IActiveWindowProvider>)[window], (Func<bool>)(() => true))
            );
            setUp?.Invoke(palette);
            var opened = new List<Window>();
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((w, _) => opened.Add(w));

            // PromptPaletteService reads the session type itself; keep it the same on every host.
            var sessionType = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE");
            Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", "wayland");
            try
            {
                var run = palette.ExecuteActionDirectAsync("answer");
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!opened.OfType<MessageDialogWindow>().Any() && !run.IsCompleted && DateTime.UtcNow < deadline)
                {
                    Dispatcher.UIThread.RunJobs();
                }

                var dialog = Assert.Single(opened.OfType<MessageDialogWindow>());
                var texts = dialog.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text ?? "").ToList();
                dialog.Close();
                while (!run.IsCompleted && DateTime.UtcNow < deadline)
                {
                    Dispatcher.UIThread.RunJobs();
                }

                Assert.True(run.IsCompletedSuccessfully);
                Assert.Single(opened.OfType<MessageDialogWindow>());
                return texts;
            }
            finally
            {
                Environment.SetEnvironmentVariable("XDG_SESSION_TYPE", sessionType);
                foreach (var dialog in opened.OfType<MessageDialogWindow>())
                {
                    dialog.Close();
                }

                llmProviders.SetValue(pluginManager, originalProviders);
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    private sealed class FocusedWindow : IActiveWindowProvider
    {
        internal string Id { get; set; } = "1";
        public string Name => "ui-test";
        public bool IsApplicable() => true;

        public Task<ActiveWindowSnapshot?> TryGetActiveWindowAsync(CancellationToken ct) =>
            Task.FromResult<ActiveWindowSnapshot?>(new ActiveWindowSnapshot("editor", "Editor", Id, null, Name));
    }

    private sealed class AnsweringProvider(Action onAnswer) : ILlmProviderRole
    {
        internal const string Answer = "Die Antwort für dich";
        internal bool Answers { get; init; } = true;
        internal bool Streams { get; init; } = true;
        public bool StreamsResponse(string model) => Streams;
        public string PluginId => "ui.answering-llm";
        public string ProviderName => "Answering";
        public bool IsAvailable => true;
        public IReadOnlyList<PluginModelInfo> SupportedModels { get; } = [new("answering", "Answering")];

        public async Task<string> ProcessAsync(string systemPrompt, string userText, string model, CancellationToken ct)
        {
            if (!Answers)
            {
                await Task.Delay(Timeout.Infinite, ct);
            }

            onAnswer();
            return Answer;
        }

        public async IAsyncEnumerable<string> ProcessStreamingAsync(
            string systemPrompt, string userText, string model, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return await ProcessAsync(systemPrompt, userText, model, ct);
        }
    }
}
