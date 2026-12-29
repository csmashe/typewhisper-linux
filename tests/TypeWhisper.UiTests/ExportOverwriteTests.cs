using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Linux;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>
///     The desktop's Save dialog can return an existing file without having asked about it: portals check
///     the name before Avalonia adds the extension, and GTK without a portal never checks.
/// </summary>
[Collection("ui")]
public sealed class ExportOverwriteTests(UiSession ui)
{
    private const string Original = "OWNED_BEFORE";

    public static TheoryData<string, string> Exports => new()
    {
        { "OnExportText", "txt" },
        { "OnExportItemText", "txt" },
        { "OnExportItemSrt", "srt" },
        { "OnExportItemVtt", "vtt" },
        { "HistorySection", "md" },
        { "DictionarySection", "csv" },
        { "SnippetsSection", "json" },
        { "OnBackupSettings", "zip" },
        { "OnExportAllData", "zip" },
        { "OnExportSupportReport", "json" },
        { "OnExportDiagnostics", "json" },
        { "OnExportDiagnosticLog", "jsonl" },
    };

    [Theory]
    [MemberData(nameof(Exports))]
    public async Task ExistingFileIsReplacedOnlyAfterAQuestion(string export, string extension)
    {
        var path = Path.Join(CreateDirectory(), $"backup.{extension}");
        await File.WriteAllTextAsync(path, Original);

        await ui.Session.Dispatch(() =>
        {
            RunExport(export, path, opened =>
            {
                PumpUntil(() => Question(opened) is not null || !HoldsOriginal(path));
                Assert.True(HoldsOriginal(path), $"{export} replaced backup.{extension} without a question.");
                var question = Question(opened);
                Assert.NotNull(question);
                Assert.Contains($"backup.{extension}", question.FindControl<TextBlock>("MessageTextBlock")!.Text, StringComparison.Ordinal);

                Click(question, "CancelButton");
                PumpFor(TimeSpan.FromMilliseconds(200));
                Assert.Equal(Original, File.ReadAllText(path));
                Assert.DoesNotContain(opened, window => window is MessageDialogWindow { IsVisible: true });
            });

            RunExport(export, path, opened =>
            {
                PumpUntil(() => Question(opened) is not null);
                Click(Question(opened)!, "OkButton");
                PumpUntil(() => !HoldsOriginal(path));
                Assert.False(HoldsOriginal(path), $"{export} did not replace backup.{extension} after the user agreed.");
            });
        }, CancellationToken.None);
    }

    [Theory]
    [MemberData(nameof(Exports))]
    public async Task NewFileIsSavedWithoutAQuestion(string export, string extension)
    {
        var path = Path.Join(CreateDirectory(), $"backup.{extension}");

        await ui.Session.Dispatch(() => RunExport(export, path, opened =>
        {
            PumpUntil(() => Question(opened) is not null || File.Exists(path));
            Assert.Null(Question(opened));
            Assert.True(File.Exists(path));
        }), CancellationToken.None);
    }

    private static string CreateDirectory() =>
        Directory.CreateDirectory(Path.Join(UiEnvironment.Root, $"export-{Guid.NewGuid():N}")).FullName;

    /// <summary>Runs one export with a Save dialog that returns <paramref name="path" />.</summary>
    private void RunExport(string export, string path, Action<List<Window>> whileOpen)
    {
        var item = new FileTranscriptionQueueItemViewModel("/clips/clip.wav", FileTranscriptionQueueItemStatus.Completed)
        {
            ResultText = "spoken text",
            RawResult = new TranscriptionResult { Text = "spoken text", Segments = [new TranscriptionSegment("spoken text", 0, 1)] },
        };
        Control section = export switch
        {
            "HistorySection" => new HistorySection { DataContext = Get<HistorySectionViewModel>() },
            "DictionarySection" => new DictionarySection { DataContext = Get<DictionarySectionViewModel>() },
            "SnippetsSection" => new SnippetsSection { DataContext = Get<SnippetsSectionViewModel>() },
            "OnExportDiagnosticLog" => new AdvancedSection { DataContext = Get<AdvancedSectionViewModel>() },
            "OnExportText" or "OnExportItemText" or "OnExportItemSrt" or "OnExportItemVtt" =>
                new FileTranscriptionSection { DataContext = Get<FileTranscriptionSectionViewModel>() },
            _ => new AboutSection { DataContext = Get<AboutSectionViewModel>() },
        };
        var dictionary = Get<IDictionaryService>();
        var term = new DictionaryEntry { Id = "twqa-export", EntryType = DictionaryEntryType.Term, Original = "twqa-export" };
        var handler = export.StartsWith("On", StringComparison.Ordinal) ? export : "OnExport";
        var files = section.DataContext as FileTranscriptionSectionViewModel;
        var opened = new List<Window>();
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) => opened.Add(window));
        var main = new Window { Content = section };
        // File transcription looks its operation guard up here.
        var services = typeof(Program).GetProperty(nameof(Program.Services))!;
        var previousServices = services.GetValue(null);
        try
        {
            services.SetValue(null, ui.Services);
            dictionary.AddEntry(term);
            files?.SelectedItem = item;
            UiTestApp.SetMainWindow(main);
            main.Show();
            typeof(TopLevel).GetField("_storageProvider", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(main, DesktopSaveDialog.Returning(path));
            section.GetType().GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(section, [new Button { DataContext = item }, new RoutedEventArgs()]);
            whileOpen(opened);
        }
        finally
        {
            // Let the export finish before the next one starts.
            PumpFor(TimeSpan.FromMilliseconds(200));
            files?.SelectedItem = null;
            dictionary.DeleteEntry(term.Id);
            foreach (var window in opened.Where(window => window != main).ToList())
            {
                window.Close();
            }

            main.Close();
            UiTestApp.SetMainWindow(null);
            services.SetValue(null, previousServices);
        }
    }

    private T Get<T>()
        where T : notnull => ui.Services.GetRequiredService<T>();

    private static MessageDialogWindow? Question(IEnumerable<Window> opened) =>
        opened.OfType<MessageDialogWindow>()
            .FirstOrDefault(dialog => dialog.IsVisible && dialog.FindControl<Button>("CancelButton")!.IsVisible);

    private static void Click(MessageDialogWindow dialog, string button) =>
        dialog.FindControl<Button>(button)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    // Reading while polling would lock the file and could make the export fail.
    private static bool HoldsOriginal(string path) => new FileInfo(path).Length == Original.Length;

    private static void PumpUntil(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(1);
        }
    }

    private static void PumpFor(TimeSpan time)
    {
        var elapsed = Stopwatch.StartNew();
        PumpUntil(() => elapsed.Elapsed >= time);
    }

    /// <summary>Returns a path without asking about it, as the desktop's Save dialog can.</summary>
    public class DesktopSaveDialog : DispatchProxy
    {
        private string _path = "";

        internal static IStorageProvider Returning(string path)
        {
            var provider = Create<IStorageProvider, DesktopSaveDialog>();
            // ReSharper disable once SuspiciousTypeConversion.Global -- DispatchProxy generates a type that is both.
            ((DesktopSaveDialog)provider)._path = path;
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
