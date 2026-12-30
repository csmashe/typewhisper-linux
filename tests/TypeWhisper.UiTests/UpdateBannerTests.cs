using System.Net;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Integration.Tests.TestDoubles;
using TypeWhisper.Linux;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels;
using TypeWhisper.Linux.ViewModels.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class UpdateBannerTests(UiSession ui)
{
    private const string Version = "9999.0.0";

    private static readonly string[] s_languages = ["en", "de", "es", "ru", "ja", "zh"];

    // The shared render sizes plus the narrow German window where the label used to vanish entirely.
    private static readonly (string Name, double Width, double Height)[] s_sizes =
        [.. MainWindowRenderTests.s_sizes, ("narrow", 780, 690)];

    [Fact]
    public async Task BannerOffersReleaseNotesLaterAndSkipReadablyInEveryLanguage()
    {
        var problems = await ui.Session.Dispatch(() =>
        {
            // Its own preferences, update service and view model, so the fake release can't reach other UI tests.
            var prefs = new LinuxPreferencesService(Path.Join(UiEnvironment.Root, $"update-banner-{Guid.NewGuid():N}.json"));
            var updateCheck = new UpdateCheckService(prefs);
            var viewModel = ActivatorUtilities.CreateInstance<MainWindowViewModel>(ui.Services, updateCheck);
            var runner = (HeadlessProcessRunner)ui.Services.GetRequiredService<IProcessRunner>();
            var found = new List<string>();
            try
            {
                prefs.Update(p => p with
                {
                    LastUpdateCheckUtc = DateTime.UtcNow,
                    LastKnownLatestVersion = Version,
                    LastKnownLatestUrl = "https://github.com/csmashe/typewhisper-linux/releases/tag/v" + Version,
                });
                RepublishCachedResult(updateCheck);
                Assert.True(viewModel.UpdateBannerVisible);

                foreach (var language in s_languages)
                {
                    Loc.Instance.CurrentLanguage = language;
                    foreach (var (sizeName, width, height) in s_sizes)
                        found.AddRange(InspectBanner(viewModel, language, sizeName, width, height));
                }

                // Click in the narrow German window, where the actions sit on a wrapped line.
                Loc.Instance.CurrentLanguage = "de";
                var window = new MainWindow(viewModel) { Width = 780, Height = 690 };
                window.Show();
                try
                {
                    MainWindowRenderTests.Settle();
                    runner.Reset();
                    Click(window, Loc.Instance["Update.ReleaseNotes"]);
                    Assert.Contains("LaunchUri https", runner.Requests);

                    var before = DateTime.UtcNow;
                    Click(window, Loc.Instance["Update.Later"]);
                    Assert.False(viewModel.UpdateBannerVisible);
                    Assert.InRange(prefs.Current.UpdateSnoozedUntilUtc!.Value - before,
                        TimeSpan.FromHours(23.9), TimeSpan.FromHours(24.1));

                    // Once Later runs out, the next pass of the background loop brings the banner back.
                    prefs.Update(p => p with { UpdateSnoozedUntilUtc = DateTime.UtcNow.AddMinutes(-1) });
                    RepublishCachedResult(updateCheck);
                    MainWindowRenderTests.Settle();
                    Assert.True(viewModel.UpdateBannerVisible);

                    Click(window, Loc.Instance["Update.SkipVersion"]);
                    Assert.False(viewModel.UpdateBannerVisible);
                    Assert.Equal(Version, prefs.Current.DismissedUpdateVersion);
                    RepublishCachedResult(updateCheck);
                    Assert.False(viewModel.UpdateBannerVisible);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                Loc.Instance.CurrentLanguage = "en";
            }

            return found;
        }, CancellationToken.None);

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public Task FailedManualCheckKeepsTheBannerAndDownload() => ui.Session.Dispatch(() =>
    {
        Loc.Instance.CurrentLanguage = "en";
        var server = new ReleaseServer { Latest = Version };
        var prefs = new LinuxPreferencesService(Path.Join(UiEnvironment.Root, $"failed-check-{Guid.NewGuid():N}.json"));
        var updateCheck = new UpdateCheckService(prefs, new HttpClient(server));
        var about = ActivatorUtilities.CreateInstance<AboutSectionViewModel>(ui.Services, updateCheck);
        var viewModel = ActivatorUtilities.CreateInstance<MainWindowViewModel>(ui.Services, updateCheck, about);
        viewModel.Navigate<AboutSectionViewModel>();
        var window = new MainWindow(viewModel) { Width = 1200, Height = 780 };
        window.Show();
        try
        {
            MainWindowRenderTests.Settle();
            CheckForUpdates();
            AssertReleaseOffered(true);

            server.Latest = null;
            CheckForUpdates();
            AssertReleaseOffered(true);
            Assert.Equal(Loc.Instance["About.UpdateCheckFailed"], about.UpdateStatusText);

            Loc.Instance.CurrentLanguage = "de";
            MainWindowRenderTests.Settle();
            AssertReleaseOffered(true);
            Assert.Equal(Loc.Instance["About.UpdateCheckFailed"], about.UpdateStatusText);

            // Finding no newer release still takes the offer away, and a later failure doesn't bring it back.
            server.Latest = "0.0.1";
            CheckForUpdates();
            AssertReleaseOffered(false);
            server.Latest = null;
            CheckForUpdates();
            AssertReleaseOffered(false);

            server.Latest = Version;
            CheckForUpdates();
            server.Latest = null;
            CheckForUpdates();
            Click(window, Loc.Instance["Update.SkipVersion"]);
            Assert.Equal(Version, prefs.Current.DismissedUpdateVersion);
            Assert.False(viewModel.UpdateBannerVisible);
        }
        finally
        {
            window.Close();
            Loc.Instance.CurrentLanguage = "en";
        }

        return true;

        void CheckForUpdates()
        {
            var before = server.Requests;
            Click(window, Loc.Instance["About.CheckForUpdates"]);
            Assert.Equal(before + 1, server.Requests);
        }

        void AssertReleaseOffered(bool offered)
        {
            Assert.Equal(offered, FindButton(window, Loc.Instance.GetString("Update.Available", Version)) is { IsEffectivelyVisible: true });
            Assert.Equal(offered, FindButton(window, Loc.Instance["About.Download"]) is { IsEffectivelyVisible: true });
        }
    }, CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task BackgroundWakeDuringAManualCheckKeepsItsStatusText(bool deliveredAfterTheCheck) => ui.Session.Dispatch(() =>
    {
        Loc.Instance.CurrentLanguage = "en";
        var now = DateTime.UtcNow;
        var sleeps = 0;
        var sleep = new TaskCompletionSource();
        var server = new ReleaseServer { Latest = Version };
        var prefs = new LinuxPreferencesService(Path.Join(UiEnvironment.Root, $"wake-during-check-{Guid.NewGuid():N}.json"));
        // ReSharper disable AccessToModifiedClosure -- the test moves the clock, the sleep and the held result on purpose.
        // ReSharper disable AccessToDisposedClosure -- the finally block waits for the loop before the usings dispose anything.
        var updateCheck = new UpdateCheckService(prefs, new HttpClient(server), () => now, (_, token) =>
        {
            Interlocked.Increment(ref sleeps);
            return sleep.Task.WaitAsync(token);
        });

        // Runs before About's own handler, so it can hold the loop's event back until the manual check is over.
        UpdateCheckResult? previous = null;
        var republished = 0;
        var released = false;
        using var deliver = new ManualResetEventSlim(!deliveredAfterTheCheck);
        updateCheck.ResultChanged += result =>
        {
            if (!ReferenceEquals(result, previous))
                return;

            Interlocked.Increment(ref republished);
            released = deliver.Wait(TimeSpan.FromSeconds(10));
        };
        // ReSharper restore AccessToDisposedClosure
        // ReSharper restore AccessToModifiedClosure
        var about = ActivatorUtilities.CreateInstance<AboutSectionViewModel>(ui.Services, updateCheck);
        using var stop = new CancellationTokenSource();
        var loop = updateCheck.RunBackgroundChecksAsync(() => false, _ => Task.FromResult(true), stop.Token);
        try
        {
            updateCheck.SnoozeUpdate();
            now += TimeSpan.FromHours(23.9);
            MainWindowRenderTests.Settle();

            server.Hold = new TaskCompletionSource();
            var check = about.CheckForUpdatesCommand.ExecuteAsync(null);
            Assert.Equal(Loc.Instance["About.CheckingForUpdates"], about.UpdateStatusText);

            // Later ends during the request, so the loop republishes the previous result.
            now += TimeSpan.FromHours(0.2);
            previous = updateCheck.LastResult;
            var step = sleep;
            sleep = new TaskCompletionSource();
            step.SetResult();
            // The loop resumes on a pool thread; its next sleep means the step is over.
            SettleUntil(() => Volatile.Read(ref republished) == 1 && (deliveredAfterTheCheck || Volatile.Read(ref sleeps) == 2));
            Assert.Equal(Loc.Instance["About.CheckingForUpdates"], about.UpdateStatusText);

            server.Latest = null;
            server.Hold.SetResult();
            SettleUntil(() => check.IsCompleted);
            deliver.Set();
            SettleUntil(() => Volatile.Read(ref sleeps) == 2);
            Assert.True(released);
            Assert.Equal(Loc.Instance["About.UpdateCheckFailed"], about.UpdateStatusText);
        }
        finally
        {
            deliver.Set();
            stop.Cancel();
            SettleUntil(() => loop.IsCompleted);
        }

        return true;
    }, CancellationToken.None);

    [Fact]
    public Task DailyCheckSwitchInAboutStoresTheChoiceAndKeepsTheBanner() => ui.Session.Dispatch(() =>
    {
        Loc.Instance.CurrentLanguage = "en";
        var path = Path.Join(UiEnvironment.Root, $"daily-check-{Guid.NewGuid():N}.json");
        var writeFails = false;
        var prefs = new LinuxPreferencesService(path, (file, contents) =>
        {
            // ReSharper disable once AccessToModifiedClosure -- the test makes writes fail halfway.
            if (writeFails)
                throw new IOException("disk full");
            File.WriteAllText(file, contents);
        });
        var server = new ReleaseServer { Latest = Version };
        var updateCheck = new UpdateCheckService(prefs, new HttpClient(server));
        var about = ActivatorUtilities.CreateInstance<AboutSectionViewModel>(ui.Services, updateCheck);
        var viewModel = ActivatorUtilities.CreateInstance<MainWindowViewModel>(ui.Services, updateCheck, about);
        viewModel.Navigate<AboutSectionViewModel>();
        var window = new MainWindow(viewModel) { Width = 1200, Height = 780 };
        window.Show();
        try
        {
            MainWindowRenderTests.Settle();
            Assert.True(Switch().IsChecked);
            Click(window, Loc.Instance["About.CheckForUpdates"]);
            Assert.True(viewModel.UpdateBannerVisible);

            ClickControl(window, Switch());
            Assert.False(Switch().IsChecked);
            Assert.False(new LinuxPreferencesService(path).Current.CheckForUpdatesOnStartup);
            Assert.True(viewModel.UpdateBannerVisible);
            Click(window, Loc.Instance["About.CheckForUpdates"]);
            Assert.Equal(2, server.Requests);

            writeFails = true;
            ClickControl(window, Switch());
            Assert.False(Switch().IsChecked);
            Assert.False(updateCheck.DailyChecksEnabled);

            writeFails = false;
            ClickControl(window, Switch());
            Assert.True(Switch().IsChecked);
            Assert.True(new LinuxPreferencesService(path).Current.CheckForUpdatesOnStartup);

            foreach (var language in s_languages)
            {
                Loc.Instance.CurrentLanguage = language;
                MainWindowRenderTests.Settle();
                Assert.True(Switch().IsEffectivelyVisible);
            }
        }
        finally
        {
            window.Close();
            Loc.Instance.CurrentLanguage = "en";
        }

        return true;

        ToggleSwitch Switch() => window.GetVisualDescendants().OfType<ToggleSwitch>()
            .Single(toggle => AutomationProperties.GetName(toggle) == Loc.Instance["About.CheckForNewVersionsDaily"]);
    }, CancellationToken.None);

    private static List<string> InspectBanner(MainWindowViewModel viewModel, string language, string sizeName, double width, double height)
    {
        var window = new MainWindow(viewModel) { Width = width, Height = height };
        window.Show();
        try
        {
            MainWindowRenderTests.Settle();
            window.SaveSnapshot(
                Path.Join(UiEnvironment.SnapshotDir, $"UpdateBanner-{language}-{sizeName}.png"), PngBitmapEncoderOptions.Default);

            string[] bannerText =
            [
                Loc.Instance.GetString("Update.Available", Version), Loc.Instance["Update.ReleaseNotes"],
                Loc.Instance["Update.Later"], Loc.Instance["Update.SkipVersion"],
            ];
            var problems = bannerText
                .Where(text => FindButton(window, text) is not { IsEffectivelyVisible: true })
                .Select(text => $"{language}/{sizeName}: '{text}' is not shown")
                .ToList();
            // The inspector doesn't detect overlap, so check every banner action ends before Open Wizard.
            var wizard = FindButton(window, Loc.Instance["Common.OpenWizard"]);
            if (wizard is not { IsEffectivelyVisible: true })
                problems.Add($"{language}/{sizeName}: Open Wizard is not shown");
            var wizardLeft = wizard?.TranslatePoint(new Point(0, 0), window)!.Value.X;
            foreach (var text in bannerText)
            {
                if (FindButton(window, text) is { } button && wizardLeft is { } left
                    && button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X > left)
                    problems.Add($"{language}/{sizeName}: '{text}' runs under Open Wizard");
            }

            // A trimmed label still has to name the version, or the banner doesn't say what it offers.
            var shown = ShownText(FindLabel(window, bannerText[0]));
            if (!shown.Contains("v" + Version, StringComparison.Ordinal))
                problems.Add($"{language}/{sizeName}: the update label shows '{shown}' instead of the version");
            problems.AddRange(UiInspector.Inspect(window, new HashSet<string>())
                .Where(finding => finding.Kind is UiInspector.UnnamedControl or UiInspector.CodeLikeName
                    || bannerText.Any(text => finding.Detail.Contains(text, StringComparison.Ordinal)))
                .Select(finding => $"{language}/{sizeName}: {finding.Kind} {finding.Detail} at {finding.Location}"));
            return problems;
        }
        finally
        {
            window.Close();
        }
    }

    // A background-loop pass with a check that isn't due yet: it republishes the cached release,
    // then waits for the next one, which the cancelled token ends.
    private static void RepublishCachedResult(UpdateCheckService updateCheck)
    {
        using var cts = new CancellationTokenSource();
        var loop = updateCheck.RunBackgroundChecksAsync(() => false, _ => Task.FromResult(true), cts.Token);
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => loop.GetAwaiter().GetResult());
    }

    private static void SettleUntil(Func<bool> done)
    {
        Assert.True(SpinWait.SpinUntil(() =>
        {
            MainWindowRenderTests.Settle();
            return done();
        }, TimeSpan.FromSeconds(10)));
        MainWindowRenderTests.Settle();
    }

    private static Button? FindButton(Window window, string text) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(button =>
            Equals(button.Content, text)
            || button.GetVisualDescendants().OfType<TextBlock>().Any(block => block.Text == text));

    private static TextBlock? FindLabel(Window window, string text) =>
        window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(block => block.Text == text);

    // The text actually drawn, after trimming swaps part of it for an ellipsis.
    private static string ShownText(TextBlock? block) =>
        block is not { IsEffectivelyVisible: true, Bounds.Width: > 0 }
            ? string.Empty
            : string.Concat(block.TextLayout.TextLines.SelectMany(line => line.TextRuns).Select(run => run.Text.ToString()));

    private static void Click(Window window, string text)
    {
        // A real pointer click, so it also proves nothing covers the button where it is drawn.
        var button = FindButton(window, text);
        Assert.NotNull(button);
        ClickControl(window, button);
    }

    private static void ClickControl(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        MainWindowRenderTests.Settle();
    }

    // Answers with one release, or with an error while Latest is null.
    private sealed class ReleaseServer : HttpMessageHandler
    {
        public string? Latest { get; set; }
        public int Requests { get; private set; }

        /// <summary>When set, requests wait for it before they are answered.</summary>
        public TaskCompletionSource? Hold { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Hold is { } hold)
                await hold.Task;

            return Latest is null
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $$"""[{"tag_name":"v{{Latest}}","html_url":"https://example.com/release","prerelease":false,"draft":false}]"""),
                };
        }
    }
}
