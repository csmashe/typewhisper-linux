using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Linux.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

[Collection("ui")]
public sealed class RecorderSaveAsTests(UiSession ui)
{
    private const string Original = "another recording";

    /// <summary>The desktop's Save dialog can return an existing file without having asked about it.</summary>
    [Theory]
    [InlineData("CancelButton", false)]
    [InlineData("OkButton", true)]
    public async Task ExistingFileIsReplacedOnlyAfterAQuestion(string answer, bool replaced)
    {
        var directory = Directory.CreateDirectory(Path.Join(UiEnvironment.Root, $"recorder-{Guid.NewGuid():N}")).FullName;
        var chosen = Path.Join(directory, "mine.wav");
        await File.WriteAllTextAsync(chosen, Original);
        using var audio = new AudioRecordingService(_ => { }, () => 0, () => { }, postToUiThread: _ => { });
        var missing = Path.Join(directory, "missing");
        using var recorder = new RecorderService(audio, ui.Services.GetRequiredService<ISettingsService>(), missing);
        Assert.True(await recorder.StartAsync());
        audio.ProcessAudioBufferForTest([0.1f, -0.1f]);
        await Assert.ThrowsAnyAsync<IOException>(() => recorder.StopAsync());

        await ui.Session.Dispatch(() =>
        {
            using var playback = new AudioPlaybackService(() => { }, () => { }, _ => { });
            var page = new RecorderSectionViewModel(recorder, playback, missing, (_, _) => Task.FromResult<string?>(null));
            var section = new RecorderSection { DataContext = page };
            var main = new Window { Content = section };
            MessageDialogWindow? question = null;
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<MessageDialogWindow>(
                (window, _) => question = window
            );
            try
            {
                UiTestApp.SetMainWindow(main);
                main.Show();
                typeof(TopLevel).GetField("_storageProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(main, SaveDialog.Returning(chosen));
                section.GetType().GetMethod("OnSaveUnsavedAs", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(section, [null, new RoutedEventArgs()]);

                PumpUntil(() => question is not null || !page.IsUnsaved);
                Assert.NotNull(question);
                Assert.Equal(Original, File.ReadAllText(chosen));

                question.FindControl<Button>(answer)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var answered = Stopwatch.StartNew();
                // The recorder already stops being unsaved when saving starts.
                var saved = Loc.Instance.GetString("Recorder.StatusSavedTo", chosen);
                // ReSharper disable once AccessToDisposedClosure -- PumpUntil returns before the recorder is disposed.
                PumpUntil(() => replaced
                    ? recorder.State == RecorderState.Ready && page.StatusText == saved
                    : answered.ElapsedMilliseconds > 200);
                Assert.Equal(replaced, recorder.State == RecorderState.Ready);
                Assert.Equal(replaced, page.StatusText == saved);
                Assert.Equal(replaced, !page.IsUnsaved);
                Assert.Equal(replaced, File.ReadAllText(chosen) != Original);
            }
            finally
            {
                question?.Close();
                main.Close();
                UiTestApp.SetMainWindow(null);
            }
        }, CancellationToken.None);
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        } while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(10));
    }

    public class SaveDialog : DispatchProxy
    {
        private string _path = "";

        internal static IStorageProvider Returning(string path)
        {
            var provider = Create<IStorageProvider, SaveDialog>();
            // ReSharper disable once SuspiciousTypeConversion.Global -- DispatchProxy generates a type that is both.
            ((SaveDialog)provider)._path = path;
            return provider;
        }

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Assert.Equal(nameof(IStorageProvider.SaveFilePickerAsync), targetMethod!.Name);
            var type = typeof(IStorageFile).Assembly.GetType("Avalonia.Platform.Storage.FileIO.BclStorageFile", true)!;
            return Task.FromResult((IStorageFile?)Activator.CreateInstance(type, new FileInfo(_path)));
        }
    }
}
