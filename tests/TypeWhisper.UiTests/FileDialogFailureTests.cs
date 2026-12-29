using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Dialogs;
using Avalonia.Dialogs.Internal;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;
using TypeWhisper.Linux.Services.Localization;
using TypeWhisper.Linux.ViewModels.Sections;
using TypeWhisper.Linux.Views;
using TypeWhisper.Linux.Views.Sections;
using Xunit;

namespace TypeWhisper.UiTests;

/// <summary>
///     A picker can hand back a file the app may not read or write; the failure must reach the
///     user instead of only the trace log, leave the file and data untouched, and allow a retry.
/// </summary>
[Collection("ui")]
[SupportedOSPlatform("linux")]
public sealed class FileDialogFailureTests(UiSession ui)
{
    public static TheoryData<string, UnixFileMode> Cases => new()
    {
        { "snippet-export", UnixFileMode.UserRead },
        { "snippet-import", UnixFileMode.None },
        { "history-export", UnixFileMode.UserRead },
        { "dictionary-export", UnixFileMode.UserRead },
    };

    [PermissionsEnforcedTheory]
    [MemberData(nameof(Cases))]
    public async Task DeniedFileAccessShowsFailureKeepsDataAndAllowsRetry(string operation, UnixFileMode mode)
    {
        var importing = operation.EndsWith("import", StringComparison.Ordinal);
        var snippets = ui.Services.GetRequiredService<ISnippetService>();
        var existing = new Snippet { Id = Guid.NewGuid().ToString(), Trigger = "twqa-existing", Replacement = "kept" };
        var dictionary = ui.Services.GetRequiredService<IDictionaryService>();
        var term = new DictionaryEntry { Id = "twqa-term", EntryType = DictionaryEntryType.Term, Original = "twqa-term" };
        var original = importing
            ? JsonSerializer.Serialize(new List<Snippet> { new() { Id = "twqa", Trigger = "twqa-imported", Replacement = "new" } })
            : "OWNED_BEFORE";
        var path = Path.Join(UiEnvironment.Root, $"{operation}-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, original);
        File.SetUnixFileMode(path, mode);
        await ui.Session.Dispatch(() =>
        {
            snippets.AddSnippet(existing);
            dictionary.AddEntry(term);
        }, CancellationToken.None);

        try
        {
            var failure = await ui.Session.Dispatch(() => RunFlow(operation, path, null), CancellationToken.None);

            Assert.Contains("denied", failure, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(snippets.Snippets, s => s.Id == existing.Id);
            Assert.DoesNotContain(snippets.Snippets, s => s.Trigger == "twqa-imported");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Equal(original, await File.ReadAllTextAsync(path));

            var expected = importing ? null : await ui.Session.Dispatch(() => ExpectedExport(operation), CancellationToken.None);
            var retry = await ui.Session.Dispatch(() => RunFlow(operation, path, expected), CancellationToken.None);

            if (importing)
            {
                Assert.Equal(Loc.Instance["Snippets.ImportedOne"], retry);
                Assert.Contains(snippets.Snippets, s => s.Trigger == "twqa-imported");
            }
            else
            {
                Assert.Null(retry);
                Assert.Equal(expected, await File.ReadAllTextAsync(path));
            }
        }
        finally
        {
            await ui.Session.Dispatch(() =>
            {
                dictionary.DeleteEntry(term.Id);
                foreach (var snippet in snippets.Snippets.Where(s => s.Trigger.StartsWith("twqa-", StringComparison.Ordinal)).ToList())
                {
                    snippets.DeleteSnippet(snippet.Id);
                }
            }, CancellationToken.None);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task SnippetImportResult_UsesInterfaceLanguage()
    {
        var path = Path.Join(UiEnvironment.Root, $"snippets-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, "[]");
        try
        {
            await ui.Session.Dispatch(() =>
            {
                var previous = Loc.Instance.CurrentLanguage;
                try
                {
                    Loc.Instance.CurrentLanguage = "de";
                    Assert.Equal("0 Textbausteine importiert.", RunFlow("snippet-import", path, null));
                }
                finally
                {
                    Loc.Instance.CurrentLanguage = previous;
                }
            }, CancellationToken.None);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ImportOfFileRemovedAfterPickingShowsFailure()
    {
        var path = Path.Join(UiEnvironment.Root, $"snippet-import-removed-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, "[]");

        // The read is queued on the dispatcher once the chooser closes, so deleting here beats it.
        var failure = await ui.Session.Dispatch(() => RunFlow("snippet-import", path, null, () => File.Delete(path)), CancellationToken.None);

        Assert.Contains("Could not find file", failure, StringComparison.Ordinal);
    }

    [PermissionsEnforcedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExportOfADictionaryThatCouldNotBeLoadedKeepsTheBackupAndSaysWhy(bool unreadable)
    {
        var directory = CreateUnloadableDictionary(unreadable, out var dictionaryPath);
        var backup = Path.Join(directory, "backup.csv");
        const string original = "EntryType,Original\nTerm,only-in-the-backup\n";
        await File.WriteAllTextAsync(backup, original);

        var message = await ui.Session.Dispatch(
            () => RunFlow("dictionary-export", backup, null, dictionary: CreateDictionary(dictionaryPath)), CancellationToken.None);

        Assert.Equal(original, await File.ReadAllTextAsync(backup));
        Assert.NotNull(message);
        Assert.Contains(unreadable ? "could not be read" : "was damaged", message, StringComparison.Ordinal);
    }

    [PermissionsEnforcedTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DictionaryPageSaysWhenItsFileCouldNotBeLoaded(bool unreadable)
    {
        var directory = CreateUnloadableDictionary(unreadable, out var dictionaryPath);

        var text = await ui.Session.Dispatch(() => DictionaryPageText(CreateDictionary(dictionaryPath)), CancellationToken.None);

        var named = unreadable ? dictionaryPath : Assert.Single(Directory.GetFiles(directory, "*.broken-*"));
        Assert.DoesNotContain(Loc.Instance["Dictionary.EmptyTitleAll"], text);
        Assert.Contains(text, line => line.Contains(named, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RemovingTheDamagedCopyDismissesTheNoticeButStillProtectsTheBackup()
    {
        var directory = CreateUnloadableDictionary(unreadable: false, out var dictionaryPath);
        var backup = Path.Join(directory, "backup.csv");
        await File.WriteAllTextAsync(backup, "only-in-the-backup");

        var (text, message) = await ui.Session.Dispatch(() =>
        {
            var dictionary = CreateDictionary(dictionaryPath);
            DictionaryPageText(dictionary);
            var copy = Assert.Single(Directory.GetFiles(directory, "*.broken-*"));
            File.Delete(copy);
            var reopened = DictionaryPageText(dictionary);
            Assert.DoesNotContain(reopened, line => line.Contains(copy, StringComparison.Ordinal));
            return (reopened, RunFlow("dictionary-export", backup, null, dictionary: dictionary));
        }, CancellationToken.None);

        Assert.Equal("only-in-the-backup", await File.ReadAllTextAsync(backup));
        Assert.Contains("no entries", message, StringComparison.Ordinal);
        Assert.Contains(Loc.Instance["Dictionary.EmptyTitleAll"], text);
    }

    [Fact]
    public async Task EmptyDictionaryStillSaysNoEntriesYet()
    {
        var directory = CreateDirectory();
        var dictionaryPath = Path.Join(directory, "dictionary.json");
        await File.WriteAllTextAsync(dictionaryPath, "[]");

        var text = await ui.Session.Dispatch(() => DictionaryPageText(CreateDictionary(dictionaryPath)), CancellationToken.None);

        Assert.Contains(Loc.Instance["Dictionary.EmptyTitleAll"], text);
        Assert.DoesNotContain(text, line => line.Contains(dictionaryPath, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DictionaryExportReplacesAnExistingFile(bool throughLink)
    {
        var directory = CreateDirectory();
        var dictionaryPath = Path.Join(directory, "dictionary.json");
        new DictionaryService(dictionaryPath).AddEntry(new DictionaryEntry { Id = "twqa", EntryType = DictionaryEntryType.Term, Original = "twqa-term" });
        var file = Path.Join(directory, "backup.csv");
        await File.WriteAllTextAsync(file, new string('x', 10_000));
        var picked = file;
        if (throughLink)
        {
            picked = Path.Join(directory, "link.csv");
            File.CreateSymbolicLink(picked, file);
        }

        var dictionary = await ui.Session.Dispatch(() => CreateDictionary(dictionaryPath), CancellationToken.None);
        var expected = dictionary.ExportToCsv();
        var message = await ui.Session.Dispatch(
            () => RunFlow("dictionary-export", picked, expected, dictionary: dictionary), CancellationToken.None);

        Assert.Null(message);
        Assert.Equal(expected, await File.ReadAllTextAsync(file));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
        Assert.Equal(throughLink ? file : null, new FileInfo(picked).LinkTarget);
    }

    [Theory]
    [InlineData('a', 226)]
    [InlineData('é', 120)]
    public void DictionaryExportCanReplaceALongBackupName(char letter, int length)
    {
        var directory = CreateDirectory();
        var file = Path.Join(directory, new string(letter, length) + ".csv");
        File.WriteAllText(file, "old");

        DictionarySectionViewModel.WriteExport(file, "new");

        Assert.Equal("new", File.ReadAllText(file));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public async Task DataFolderThatCannotBeListedDoesNotBlockAnExport()
    {
        var directory = CreateDirectory();
        var folder = Directory.CreateDirectory(Path.Join(directory, "Data")).FullName;
        var dictionaryPath = Path.Join(folder, "dictionary.json");
        new DictionaryService(dictionaryPath).AddEntry(new DictionaryEntry { Id = "twqa", EntryType = DictionaryEntryType.Term, Original = "twqa-term" });
        var backup = Path.Join(directory, "backup.csv");
        await File.WriteAllTextAsync(backup, "old");
        File.SetUnixFileMode(folder, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var dictionary = await ui.Session.Dispatch(() => CreateDictionary(dictionaryPath), CancellationToken.None);
            var expected = dictionary.ExportToCsv();
            var message = await ui.Session.Dispatch(
                () => RunFlow("dictionary-export", backup, expected, dictionary: dictionary), CancellationToken.None);

            Assert.Null(message);
            Assert.Equal(expected, await File.ReadAllTextAsync(backup));
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [SecondGroupFact]
    public void ExportKeepsTheGroupOfAnExistingFile()
    {
        var file = Path.Join(CreateDirectory(), "backup.csv");
        File.WriteAllText(file, "old");
        Run("chgrp", SecondGroupFactAttribute.Group!, file);
        const UnixFileMode mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        File.SetUnixFileMode(file, mode);

        DictionarySectionViewModel.WriteExport(file, "new");

        Assert.Equal("new", File.ReadAllText(file));
        Assert.Equal(SecondGroupFactAttribute.Group, Run("stat", "-c", "%g", file));
        Assert.Equal(mode, File.GetUnixFileMode(file));
    }

    [Fact]
    public void ExportIntoAFolderThatCannotBeSyncedSucceeds()
    {
        var directory = CreateDirectory();
        var file = Path.Join(directory, "backup.csv");
        File.WriteAllText(file, "old");
        // Without read access the folder cannot be opened for the sync that follows the replacement.
        File.SetUnixFileMode(directory, UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            DictionarySectionViewModel.WriteExport(file, "new");
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal("new", File.ReadAllText(file));
    }

    private static string CreateDirectory() =>
        Directory.CreateDirectory(Path.Join(UiEnvironment.Root, $"dictionary-{Guid.NewGuid():N}")).FullName;

    private static string CreateUnloadableDictionary(bool unreadable, out string dictionaryPath)
    {
        var directory = CreateDirectory();
        dictionaryPath = Path.Join(directory, "dictionary.json");
        File.WriteAllText(dictionaryPath, """[{"Id":"twqa","Original":"twqa-te""");
        if (unreadable)
        {
            File.SetUnixFileMode(dictionaryPath, UnixFileMode.None);
        }

        return directory;
    }

    private DictionarySectionViewModel CreateDictionary(string path) =>
        ActivatorUtilities.CreateInstance<DictionarySectionViewModel>(ui.Services, new DictionaryService(path));

    private static List<string> DictionaryPageText(DictionarySectionViewModel dictionary)
    {
        var window = new Window { Content = new DictionarySection { DataContext = dictionary } };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            return window.GetVisualDescendants().OfType<TextBlock>()
                .Where(block => block.IsEffectivelyVisible).Select(block => block.Text ?? "").ToList();
        }
        finally
        {
            window.Close();
        }
    }

    private string ExpectedExport(string operation) =>
        operation switch
        {
            "snippet-export" => ui.Services.GetRequiredService<SnippetsSectionViewModel>().ExportToJson(),
            "dictionary-export" => ui.Services.GetRequiredService<DictionarySectionViewModel>().ExportToCsv(),
            _ => ui.Services.GetRequiredService<HistorySectionViewModel>().BuildExportContent(".json"),
        };

    /// <summary>
    ///     Picks <paramref name="path" /> in the section's chooser and waits for a message dialog or, when
    ///     <paramref name="expectedExport" /> is given, for the file to hold it; returns the dialog's text, or null when none opened.
    ///     <paramref name="afterPick" /> runs once the chooser closes, before the section touches the file.
    /// </summary>
    private string? RunFlow(
        string operation, string path, string? expectedExport, Action? afterPick = null, DictionarySectionViewModel? dictionary = null)
    {
        Control section = operation switch
        {
            "dictionary-export" => new DictionarySection
            {
                DataContext = dictionary ?? ui.Services.GetRequiredService<DictionarySectionViewModel>(),
            },
            "history-export" => new HistorySection { DataContext = ui.Services.GetRequiredService<HistorySectionViewModel>() },
            _ => new SnippetsSection { DataContext = ui.Services.GetRequiredService<SnippetsSectionViewModel>() },
        };
        var handler = operation.EndsWith("import", StringComparison.Ordinal) ? "OnImport" : "OnExport";

        var opened = new List<Window>();
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<Window>((shown, _) =>
        {
            // The app asks before replacing a file; agree as the user would.
            if (shown is MessageDialogWindow && shown.FindControl<Button>("OkButton") is { } button
                && Equals(button.Content, Loc.Instance["Common.Replace"]))
            {
                Dispatcher.UIThread.Post(() => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                return;
            }

            opened.Add(shown);
        });
        var window = new Window { Content = section };
        try
        {
            UiTestApp.SetMainWindow(window);
            window.Show();
            section.GetType()
                .GetMethod(handler, BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(section, [null, new RoutedEventArgs()]);

            PumpUntil(() => Find<ManagedFileChooser>(opened) is not null || opened.OfType<MessageDialogWindow>().Any());
            if (!opened.OfType<MessageDialogWindow>().Any())
            {
                var chooser = Assert.IsType<ManagedFileChooserViewModel>(Find<ManagedFileChooser>(opened)?.DataContext);
                chooser.Navigate(Path.GetDirectoryName(path)!, Path.GetFileName(path));
                chooser.FileName = Path.GetFileName(path);
                chooser.Ok();
                afterPick?.Invoke();
                // Saving over an existing file asks first; confirm as the user would.
                PumpUntil(() => Find<ManagedFileChooserOverwritePrompt>(opened) is not null || opened.OfType<MessageDialogWindow>().Any());
                Find<ManagedFileChooserOverwritePrompt>(opened)?.Confirm();
            }

            PumpUntil(() => opened.OfType<MessageDialogWindow>().Any() || (expectedExport is not null && FileHolds(path, expectedExport)));
            var dialog = opened.OfType<MessageDialogWindow>().SingleOrDefault();
            var text = dialog?.FindControl<TextBlock>("MessageTextBlock")!.Text;
            dialog?.Close();
            return text;
        }
        finally
        {
            window.Close();
            UiTestApp.SetMainWindow(null);
        }
    }

    private static bool FileHolds(string path, string expected)
    {
        try
        {
            // Reading locks the file and could make the app's write fail, so wait for the length first.
            return new FileInfo(path).Length == Encoding.UTF8.GetByteCount(expected) && File.ReadAllText(path) == expected;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static T? Find<T>(IEnumerable<Window> windows)
        where T : Visual =>
        windows.SelectMany(w => w.GetVisualDescendants()).OfType<T>().FirstOrDefault(v => v.IsEffectivelyVisible);

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static string Run(string command, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(command, arguments) { RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    private sealed class SecondGroupFactAttribute : FactAttribute
    {
        internal static string? Group { get; } = Run("id", "-G").Split(' ').FirstOrDefault(group => group != Run("id", "-g"));

        public SecondGroupFactAttribute()
        {
            if (Group is null)
            {
                Skip = "The user belongs to one group only.";
            }
        }
    }

    private sealed class PermissionsEnforcedTheoryAttribute : TheoryAttribute
    {
        public PermissionsEnforcedTheoryAttribute()
        {
            // Root or CAP_DAC_OVERRIDE ignores file modes, so nothing would be denied.
            var probe = Path.Join(Path.GetTempPath(), $"tw-permission-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            try
            {
                File.SetUnixFileMode(probe, UnixFileMode.None);
                using (File.OpenRead(probe))
                {
                    Skip = "File permissions are not enforced for this process (root or CAP_DAC_OVERRIDE).";
                }
            }
            catch (UnauthorizedAccessException)
            {
            }
            finally
            {
                File.Delete(probe);
            }
        }
    }
}
