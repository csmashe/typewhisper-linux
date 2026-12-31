using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux.Models;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Plugins;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace TypeWhisper.Integration.Tests;

/// <summary>Voice commands count when they were spoken, not when a snippet, AI or translation wrote the words.</summary>
public sealed class DictationOrchestratorSpokenCommandTests
{
    public enum Source { None, Snippet, Prompt, Translation, Cleanup, Dictionary }

    [Theory]
    [InlineData(Source.Snippet, ProfileAutoEnterMode.SpokenCommand, "Type :wq and press Enter")]
    [InlineData(Source.Prompt, ProfileAutoEnterMode.SpokenCommand, "To save, type :wq and press Enter.")]
    [InlineData(Source.Translation, ProfileAutoEnterMode.SpokenCommand, "Tippe ja und press Enter.")]
    [InlineData(Source.Cleanup, ProfileAutoEnterMode.SpokenCommand, "Type yes and press Enter.")]
    [InlineData(Source.Snippet, ProfileAutoEnterMode.SpokenCommand, "To stop, click Cancel.")]
    [InlineData(Source.Prompt, ProfileAutoEnterMode.SpokenCommand, "To stop, click Cancel.")]
    [InlineData(Source.Translation, ProfileAutoEnterMode.SpokenCommand, "Zum Beenden klicke Cancel.")]
    [InlineData(Source.Cleanup, ProfileAutoEnterMode.SpokenCommand, "To stop, click Cancel.")]
    [InlineData(Source.Snippet, ProfileAutoEnterMode.Never, "To stop, click Cancel.")]
    [InlineData(Source.Snippet, ProfileAutoEnterMode.SpokenCommand, "Cancel")]
    [InlineData(Source.Prompt, ProfileAutoEnterMode.SpokenCommand, "Cancel.")]
    [InlineData(Source.Snippet, ProfileAutoEnterMode.SpokenCommand, "Then click New line")]
    [InlineData(Source.Snippet, ProfileAutoEnterMode.SpokenCommand, "press enter")]
    public Task GeneratedText_IsInsertedCompleteWithoutEnter(Source source, ProfileAutoEnterMode mode, string produced) =>
        CheckAsync(source, mode, "tell me how", produced, produced, 0);

    [Theory]
    [InlineData("hello there press enter", "hello there", 1)]
    [InlineData("hello there cancel", "hello there", 0)]
    [InlineData("press enter", "", 1)]
    [InlineData("cancel", "", 0)]
    public Task SpokenCommand_IsCarriedOut(string said, string expected, int enters) =>
        CheckAsync(Source.None, ProfileAutoEnterMode.SpokenCommand, said, null, expected, enters);

    [Theory]
    [InlineData(Source.Snippet, "tell me how press enter", "To stop, click Cancel.", "To stop, click Cancel.", 1)]
    [InlineData(Source.Prompt, "tell me how press enter", "To save, type :wq and press Enter.", "To save, type :wq and press Enter.", 1)]
    [InlineData(Source.Translation, "tell me how cancel", "Zum Beenden klicke Cancel.", "Zum Beenden klicke Cancel.", 0)]
    [InlineData(Source.Cleanup, "tell me how, press enter, uh", "Tell me how.", "Tell me how.", 1)]
    public Task SpokenCommand_LeavesGeneratedWordsAlone(
        Source source, string said, string produced, string expected, int enters) =>
        CheckAsync(source, ProfileAutoEnterMode.SpokenCommand, said, produced, expected, enters);

    [Theory]
    [InlineData("hello there presenter", "hello there", 1)]
    [InlineData("hello there presenter.", "hello there", 1)]
    [InlineData("presenter", "", 1)]
    public Task DictionaryCorrectionOfAMisheardCommand_IsCarriedOut(string said, string expected, int enters) =>
        CheckAsync(Source.Dictionary, ProfileAutoEnterMode.SpokenCommand, said, "press enter", expected, enters);

    [Theory]
    [InlineData("please cancel", "hello please cancel")]
    [InlineData("step 2 press enter", "hello step two press enter")]
    public Task SnippetTriggerEndingInACommand_StillExpands(string trigger, string said) => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        AddSnippet(fixture, trigger, "Please cancel my subscription.");

        var result = await fixture.Orchestrator.ProcessTextAsync(new TextProcessingRequest(said, Language: "en"));

        Assert.Equal("hello Please cancel my subscription.", result.Text);
    });

    [Fact]
    public Task CommandAlone_SkipsThePromptActionAndItsPlugin() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("chat-app", "Chat"));
        var action = new CountingAction();
        typeof(PluginManager).GetField("_actionPlugins", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(fixture.PluginManager, new List<IActionPlugin> { action });
        fixture.Provider.GetRequiredService<IPromptActionService>().AddAction(new PromptAction
        {
            Id = "ask", Name = "Ask", SystemPrompt = "Answer the question.", TargetActionPluginId = "test-action",
        });
        fixture.Provider.GetRequiredService<IProfileService>().AddProfile(
            new Profile { Id = "chat", Name = "Chat", ProcessNames = ["chat-app"], PromptActionId = "ask" });

        var result = await DictateAsync(fixture, "press enter");

        Assert.Equal("ready", result.Status);
        Assert.Equal("", result.Text);
        Assert.Equal(0, fixture.Llm.StreamCalls + fixture.Llm.BatchCalls);
        Assert.Equal(0, action.Calls);
    });

    [Fact]
    public Task HistoryRetry_KeepsASnippetsWords() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        fixture.Plugin.EnqueueFailure("provider unavailable");
        await DictateAsync(fixture, null);
        AddSnippet(fixture, "tell me how", "Type :wq and press Enter");
        fixture.Plugin.EnqueueText("tell me how");

        var recovered = await fixture.Orchestrator.RetryFromHistoryAsync(Assert.Single(fixture.History.Records).Id);

        Assert.Equal("Type :wq and press Enter", recovered.FinalText);
    });

    [Fact]
    public Task TextApi_KeepsASnippetsWords() => BoundedTest.RunAsync(async () =>
    {
        await using var fixture = new OrchestratorCompositionFixture();
        AddSnippet(fixture, "tell me how", "Type :wq and press Enter");
        var result = await fixture.Orchestrator.ProcessTextAsync(new TextProcessingRequest("tell me how"));
        Assert.Equal("Type :wq and press Enter", result.Text);
    });

    private static Task CheckAsync(
        Source source, ProfileAutoEnterMode mode, string said, string? produced, string expected, int enters) =>
        BoundedTest.RunAsync(async () =>
        {
            await using var fixture = new OrchestratorCompositionFixture(focusedApp: ("chat-app", "Chat"));
            fixture.Settings.Update(s => s.WithLanguageHints(["en"]) with
            {
                DefaultLlmProvider = "plugin:integration.scripted-llm:scripted-llm-model",
            });
            var p = fixture.Provider;
            switch (source)
            {
                case Source.None:
                    break;
                case Source.Snippet:
                    AddSnippet(fixture, "tell me how", produced!);
                    break;
                case Source.Dictionary:
                    p.GetRequiredService<IDictionaryService>().AddEntry(new DictionaryEntry
                    {
                        Id = "d", EntryType = DictionaryEntryType.Correction, Original = "presenter", Replacement = produced!,
                    });
                    break;
                case Source.Prompt:
                    fixture.Llm.EnqueueStream(produced!);
                    p.GetRequiredService<IPromptActionService>().AddAction(
                        new PromptAction { Id = "ask", Name = "Ask", SystemPrompt = "Answer the question." });
                    break;
                case Source.Translation:
                case Source.Cleanup:
                    fixture.Llm.EnqueueStream(produced!);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(source));
            }

            p.GetRequiredService<IProfileService>().AddProfile(new Profile
            {
                Id = "chat", Name = "Chat", ProcessNames = ["chat-app"], AutoEnterMode = mode,
                PromptActionId = source == Source.Prompt ? "ask" : null,
                TranslationTarget = source == Source.Translation ? "de" : null,
                CleanupLevelOverride = source == Source.Cleanup ? CleanupLevel.Medium : null,
            });

            var result = await DictateAsync(fixture, said);

            // The text is on the clipboard for the paste; an empty result pastes nothing.
            var pasted = fixture.InsertionPlatform.PasteAttemptCount > 0
                ? fixture.InsertionPlatform.ClipboardWrites[0].TrimEnd(' ') // the usual space between dictations
                : "";
            var actual = $"pasted=[{pasted}] enters={fixture.InsertionPlatform.EnterCount}";
            Assert.True($"pasted=[{expected}] enters={enters}" == actual,
                $"wanted pasted=[{expected}] enters={enters}, got {actual}, result=[{result.Text}]");
            if (source is Source.Prompt or Source.Translation or Source.Cleanup)
                Assert.Equal(1, fixture.Llm.StreamCalls + fixture.Llm.BatchCalls);
        });

    private static void AddSnippet(OrchestratorCompositionFixture fixture, string trigger, string replacement) =>
        fixture.Provider.GetRequiredService<ISnippetService>().AddSnippet(
            new Snippet { Id = "s", Trigger = trigger, Replacement = replacement });

    private static async Task<DictationSessionResult> DictateAsync(OrchestratorCompositionFixture fixture, string? said)
    {
        if (said is not null)
            fixture.Plugin.EnqueueText(said);
        var id = await BoundedTest.WaitAsync(fixture.Orchestrator.StartAsync());
        fixture.FeedNonSilentAudio();
        var pending = fixture.WaitForResultAsync(id);
        await BoundedTest.WaitAsync(fixture.Orchestrator.StopAsync());
        return await BoundedTest.WaitAsync(pending);
    }

    private sealed class CountingAction : IActionPlugin
    {
        public int Calls { get; private set; }
        public string PluginId => "test-action";
        public string PluginName => "Test action";
        public string PluginVersion => "1.0.0";
        public string ActionId => PluginId;
        public string ActionName => PluginName;
        public string? ActionIcon => null;
        public Task ActivateAsync(IPluginHostServices host) => Task.CompletedTask;
        public Task DeactivateAsync() => Task.CompletedTask;
        public void Dispose() { }

        public Task<ActionResult> ExecuteAsync(string input, ActionContext context, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ActionResult(true));
        }
    }
}
