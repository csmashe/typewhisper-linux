using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Data.Sqlite;
using TypeWhisper.Core.Interfaces;
using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services.HistorySearch;
using TypeWhisper.Tests;

namespace TypeWhisper.Core.Tests.Services;

public sealed class HistoryPassageChunkerTests
{
    [Fact]
    public void AShortTextIsOneTrimmedPassage()
    {
        var passage = Assert.Single(HistoryPassageChunker.Passages("  Hello world. This is short.\n"));

        Assert.Equal(new HistoryPassage(HistoryPassageKind.Transcript, "Hello world. This is short."), passage);
    }

    [Fact]
    public void ALongTextIsCutAtSentenceEndsIntoPassagesOfSimilarLength()
    {
        var text = string.Join(' ', Enumerable.Range(1, 33)
            .Select(number => $"Sentence number {number:00} talks about the budget of a project."));

        var passages = HistoryPassageChunker.Passages(text, HistoryPassageKind.Result);

        Assert.Equal(3, passages.Count);
        Assert.All(passages, passage =>
        {
            Assert.Equal(HistoryPassageKind.Result, passage.Kind);
            Assert.InRange(passage.Text.Length, 400, HistoryPassageChunker.MaximumLength);
            Assert.EndsWith(".", passage.Text, StringComparison.Ordinal);
        });
        // The last passage took sentences from the one before it instead of staying short.
        Assert.True(Math.Abs(passages[1].Text.Length - passages[2].Text.Length) < 120);
    }

    [Fact]
    public void ASentenceLongerThanAPassageIsCutBetweenWords()
    {
        var passages = HistoryPassageChunker.Passages(string.Concat(Enumerable.Repeat("abcdefghi ", 150)));

        Assert.Equal(2, passages.Count);
        Assert.All(passages, passage =>
        {
            Assert.True(passage.Text.Length <= HistoryPassageChunker.MaximumLength);
            Assert.All(passage.Text.Split(' '), word => Assert.Equal("abcdefghi", word));
        });
    }

    [Fact]
    public void AWordLongerThanAPassageIsNeverCutInsideAnEmoji()
    {
        var passages = HistoryPassageChunker.Passages(new string('a', 899) + "😀" + new string('b', 200));

        Assert.Equal(2, passages.Count);
        Assert.Equal(new string('a', 899), passages[0].Text);
        Assert.StartsWith("😀", passages[1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ARunOfSentenceEndsEndsASentenceWhenAnyOfItEndsOneAtOnce()
    {
        var first = string.Join(' ', Enumerable.Repeat("word", 120)) + ".。";
        var second = string.Join(' ', Enumerable.Repeat("next", 120)) + "!";

        Assert.Equal([first, second], HistoryPassageChunker.Passages(first + second).Select(passage => passage.Text));
    }

    [Fact]
    public void ALongRunOfPeriodsIsReadOnce()
    {
        var text = new string('.', 100_000) + "x";
        var watch = Stopwatch.StartNew();

        var passages = HistoryPassageChunker.Passages(text);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Took {watch.Elapsed}.");
        Assert.Equal(text, string.Concat(passages.Select(passage => passage.Text)));
    }

    [Fact]
    public void LineBreaksEndSentences()
    {
        var text = string.Join('\n', Enumerable.Range(1, 30).Select(number => $"Line {number:00} has no full stop but ends here"));

        var passages = HistoryPassageChunker.Passages(text);

        Assert.True(passages.Count >= 2);
        Assert.All(passages, passage => Assert.EndsWith("ends here", passage.Text, StringComparison.Ordinal));
    }
}

public sealed class HistoryFullTextQueryTests
{
    [Fact]
    public void WordsAreLettersAndDigitsLowercased()
    {
        Assert.Equal(["hello", "world", "grüße", "42x", "日本語"], HistoryFullTextQuery.Words("Hello, WORLD! Grüße — 42x 日本語"));
    }

    [Fact]
    public void QueryOperatorsInTheSearchTextHaveNoEffect()
    {
        Assert.Equal("\"near\"* OR \"a\" OR \"b\" OR \"x\" OR \"y\"", HistoryFullTextQuery.Expression(["NEAR(a b)", "\"x\" -y"]));
    }

    [Fact]
    public void LongWordsAlsoFindLongerWordsAndGermanSpellingsFindEachOther()
    {
        Assert.Equal("\"the\" OR \"budget\"*", HistoryFullTextQuery.Expression(["the budget"]));
        Assert.Equal("\"muller\"* OR \"mueller\"*", HistoryFullTextQuery.Expression(["Müller"]));
        Assert.Equal("strasse", HistoryFullTextQuery.GermanSpelling("straße"));
        Assert.Null(HistoryFullTextQuery.GermanSpelling("strasse"));
        Assert.Null(HistoryFullTextQuery.GermanSpelling("budget"));
    }

    [Fact]
    public void TheTypedWordDecidesWhetherItsGermanSpellingIsAPrefix()
    {
        // "bär" is too short to be a prefix, so "baer" is not one either, although it is long enough.
        Assert.Equal("\"bar\" OR \"baer\"", HistoryFullTextQuery.Expression(["Bär"]));
        Assert.Equal("\"baer\"*", HistoryFullTextQuery.Expression(["baer"]));
        // A plain spelling is searched as typed: the index holds the German spelling beside the umlaut word.
        Assert.Equal("\"poems\"*", HistoryFullTextQuery.Expression(["poems"]));
    }

    [Fact]
    public void TheIndexedTextHasNoAccentsInAnyScriptAndEndsWithTheGermanSpellings()
    {
        Assert.Equal("Herr Muller trinkt καφε. Muller!\nmueller", HistoryFullTextQuery.Indexed("Herr Müller trinkt καφέ. Müller!"));
        Assert.Equal("Plain text.", HistoryFullTextQuery.Indexed("Plain text."));
    }

    [Fact]
    public void AccentsWrittenAsSeparateMarksStayInTheirWord()
    {
        Assert.Equal(["na\u00efve", "caf\u00e9"], HistoryFullTextQuery.Words("nai\u0308ve, cafe\u0301!"));
        Assert.Equal("\"naive\"*", HistoryFullTextQuery.Expression(["NAI\u0308VE"]));
    }

    [Fact]
    public void MarksThatMakeAnotherLetterStayWhileAccentsGo()
    {
        Assert.Equal("\u304c\u3063\u3053\u3046 \u3071\u3093", HistoryFullTextQuery.Folded("\u304b\u3099\u3063\u3053\u3046 \u3071\u3093"));
        Assert.Equal("\u304c", HistoryFullTextQuery.Folded("\u304c"));
        Assert.Equal("\u30ab\u30ca", HistoryFullTextQuery.Folded("\u30ab\u309a\u30ca"));
        Assert.Equal("мой Й ў", HistoryFullTextQuery.Folded("мои\u0306 Й ў"));
        Assert.Equal("cafe καφε кофе", HistoryFullTextQuery.Folded("café καφέ ко\u0301фе"));
        Assert.Equal("еж", HistoryFullTextQuery.Folded("ёж"));
    }

    [Fact]
    public void NothingToSearchForGivesNoQueryAndLongSearchesAreCapped()
    {
        Assert.Null(HistoryFullTextQuery.Expression(["...", "  ", "-"]));
        var expression = HistoryFullTextQuery.Expression([string.Join(' ', Enumerable.Range(0, 40).Select(number => "w" + number))]);
        Assert.Equal(HistoryFullTextQuery.MaximumWords, expression!.Split(" OR ").Length);
    }
}

public sealed class HistorySearchRecordTests
{
    [Fact]
    public void ATextMadeFromTheDictationIsAResultBesideWhatWasSaid()
    {
        var record = HistorySearchTestData.Record("a", "please write an email to anna about the budget") with
        {
            FinalText = "Dear Anna,\n\nHere is the plan for next quarter's spending.",
        };

        var indexed = HistorySearchRecord.From(record)!;

        Assert.Equal([HistoryPassageKind.Transcript, HistoryPassageKind.Result], indexed.Passages.Select(passage => passage.Kind));
        Assert.Equal(record.RawText, indexed.Passages[0].Text);
    }

    [Fact]
    public void ACleanedUpTextReplacesWhatWasSaid()
    {
        var record = HistorySearchTestData.Record("a", "the quarterly budget review is on monday morning") with
        {
            FinalText = "The quarterly budget review is on Monday morning.",
        };

        var indexed = HistorySearchRecord.From(record)!;

        Assert.Equal(["The quarterly budget review is on Monday morning."], indexed.Passages.Select(passage => passage.Text));
    }

    [Fact]
    public void AWordOfTheFinalTextMatchesOneSpokenWordOnly()
    {
        var record = HistorySearchTestData.Record("a", "go go go go Köln") with { FinalText = "Go to Berlin." };

        var indexed = HistorySearchRecord.From(record)!;

        Assert.Equal([HistoryPassageKind.Transcript, HistoryPassageKind.Result], indexed.Passages.Select(passage => passage.Kind));
    }

    [Fact]
    public void FailedRecordsAreNotIndexedAndTheHashFollowsTheText()
    {
        var record = HistorySearchTestData.Record("a", "text");

        Assert.Null(HistorySearchRecord.From(record with { Status = TranscriptionRecordStatus.TranscriptionFailed }));
        Assert.Equal(HistorySearchRecord.HashOf(record), HistorySearchRecord.HashOf(record with { }));
        Assert.NotEqual(HistorySearchRecord.HashOf(record), HistorySearchRecord.HashOf(record with { FinalText = "other" }));
        Assert.NotEqual(HistorySearchRecord.HashOf(record), HistorySearchRecord.HashOf(record with { RawText = "other" }));
        // Text the index does not hold leaves the hash alone, so such an edit is not indexed again.
        Assert.Equal(HistorySearchRecord.HashOf(record), HistorySearchRecord.HashOf(record with { AppName = "Mail" }));
    }
}

// The index folder's mode and the blocked deletion use Unix file modes.
[SupportedOSPlatform("linux")]
public sealed class HistorySearchIndexTests : IDisposable
{
    private readonly string _root = TestPaths.CreateTempDirectory("tw-history-search");
    private readonly string _directory;
    private readonly HistorySearchIndex _index;

    public HistorySearchIndexTests()
    {
        _directory = Path.Join(_root, HistorySearchIndex.DirectoryName);
        _index = new HistorySearchIndex(_directory);
    }

    public void Dispose()
    {
        _index.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static HistorySearchRecord Indexed(string id, string text, long recordedAt = 1_000) =>
        HistorySearchRecord.From(HistorySearchTestData.Record(id, text, recordedAt))!;

    private string[] Found(string text) => _index.Search(text, 100).Select(match => match.RecordId).ToArray();

    [Fact]
    public void RecordsAreFoundByTheirWordsUntilTheyAreReplacedOrRemoved()
    {
        _index.Upsert([Indexed("a", "We talked about the budget."), Indexed("b", "Über den Müller wurde gesprochen.")]);

        Assert.Equal(["a"], Found("budgets budget"));
        Assert.Equal(["a"], Found("budg"));
        Assert.Equal(["b"], Found("uber"));
        Assert.Equal(["b"], Found("mueller"));

        _index.Upsert([Indexed("a", "We talked about the weather.")]);
        Assert.Empty(Found("budget"));
        Assert.Equal(["a"], Found("weather"));

        _index.Remove(["a"]);
        Assert.Empty(Found("weather"));
        Assert.Equal((1, 1), _index.Counts());
    }

    [Fact]
    public void ARecordRanksByItsBestPassageAndNewerRecordsWinATie()
    {
        _index.Upsert(
        [
            Indexed("long", "The weather report mentions the budget once among many other words about rain, wind, sunshine and the coming weekend."),
            Indexed("short", "Budget, budget, budget."),
            Indexed("older", "Nothing about money.", recordedAt: 500),
            Indexed("newer", "Nothing about money.", recordedAt: 2_000),
        ]);

        Assert.Equal(["short", "long"], Found("budget"));
        Assert.Equal(["newer", "older"], Found("money"));

        // Many weak passages do not add up to beat one strong passage.
        var several = Indexed("several", string.Join(' ', Enumerable.Range(1, 4).Select(number =>
            $"Part {number} mentions the budget once among " + string.Join(' ', Enumerable.Repeat("rain wind sunshine weekend", 40)) + ".")));
        Assert.True(several.Passages.Count >= 4);
        _index.Upsert([several]);
        Assert.Equal(["short", "long", "several"], Found("budget"));
        Assert.Equal(["short"], _index.Search("budget", 1).Select(match => match.RecordId));
    }

    [Fact]
    public void ARecordWithManyPassagesIsFoundOnce()
    {
        var text = string.Join(' ', Enumerable.Range(1, 60).Select(number => $"Sentence {number} is about the budget."));
        _index.Upsert([Indexed("many", text), Indexed("one", "The budget.")]);

        Assert.Equal(2, Found("budget").Length);
        Assert.Contains("many", Found("budget"));
    }

    [Fact]
    public void AMatchCarriesTheHashOfTheIndexedContent()
    {
        var record = HistorySearchTestData.Record("a", "budget");
        _index.Upsert([HistorySearchRecord.From(record)!]);

        Assert.Equal(new HistorySearchMatch("a", HistorySearchRecord.HashOf(record)), Assert.Single(_index.Search("budget", 10)));
    }

    [Fact]
    public void AccentsCaseAndSeparateMarksMatchAsTyped()
    {
        _index.Upsert([Indexed("a", "Ein naïve Ansatz."), Indexed("b", "ÜBERWEISUNG an die KINDERZAHNÄRZTIN")]);

        Assert.Equal(["a"], Found("nai\u0308ve"));
        Assert.Equal(["b"], Found("uberweisung"));
        Assert.Equal(["b"], Found("kinderzahnarzt"));
    }

    [Fact]
    public void AccentsAreIgnoredInEveryScript()
    {
        _index.Upsert([Indexed("greek", "Ένας καφέ, παρακαλώ."), Indexed("russian", "Чашка ко\u0301фе.")]);

        Assert.Equal(["greek"], Found("καφε"));
        Assert.Equal(["greek"], Found("ΚΑΦΈ"));
        Assert.Equal(["greek"], Found("ενας"));
        Assert.Equal(["russian"], Found("кофе"));
    }

    [Fact]
    public void LettersMadeWithMarksAreNotTheirBareLetters()
    {
        _index.Upsert([Indexed("voiced", "\u304c\u3063\u3053\u3046"), Indexed("plain", "\u304b\u3063\u3053\u3046"), Indexed("mine", "мой дом")]);

        Assert.Equal(["voiced"], Found("\u304c\u3063\u3053\u3046"));
        Assert.Equal(["plain"], Found("\u304b\u3063\u3053\u3046"));
        Assert.Equal(["mine"], Found("МОЙ"));
        Assert.Empty(Found("мои"));
    }

    [Fact]
    public void GermanSpellingsFindUmlautWordsButNotPlainWords()
    {
        _index.Upsert(
        [
            Indexed("bears", "Die Bären schlafen."),
            Indexed("plain", "The POMS report and Muller's notes."),
            Indexed("written", "Herr Mueller kommt."),
        ]);

        Assert.Equal(["bears"], Found("baer"));
        Assert.Equal(["bears"], Found("Bären"));
        Assert.Empty(Found("poems"));
        Assert.Equal(["written"], Found("mueller"));
        Assert.Equal(["plain", "written"], Found("Müller").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WordsMostPassagesHoldAreLeftOutOnceTheIndexIsLarge()
    {
        _index.Upsert([.. Enumerable.Range(0, 600).Select(number => Indexed("r" + number, $"the meeting number {number}"))]);
        _index.Upsert([Indexed("dentist", "the dentist appointment")]);

        // "the" is in every passage, so it does not pull in all 601 records.
        Assert.Equal(["dentist"], Found("the dentist"));
        // A search made of common words only still looks for them.
        Assert.Equal(100, Found("the").Length);
    }

    [Fact]
    public void CommonWordFilteringDoesNotPromoteWordsBeyondTheQueryLimit()
    {
        _index.Upsert([.. Enumerable.Range(0, 500).Select(number => Indexed("r" + number, "the meeting"))]);
        _index.Upsert([Indexed("budget", "budget"), Indexed("dentist", "dentist")]);
        var common = string.Join(' ', Enumerable.Repeat("the", HistoryFullTextQuery.MaximumWords - 1));

        Assert.Equal(["budget"], Found($"{common} budget dentist"));
        // If all 32 words are common, keep the usual fallback to those words.
        Assert.Equal(100, Found($"{common} the dentist").Length);
    }

    [Fact]
    public void ReadingWithoutAnIndexCreatesNoFile()
    {
        Assert.Empty(Found("budget"));
        Assert.Empty(_index.ContentHashes());
        Assert.False(_index.Exists);
        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public void TheIndexFolderIsOwnerOnly()
    {
        _index.Create();

        Assert.Equal(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(_directory));
    }

    [Fact]
    public void ADamagedFileIsDeletedWhenReadAndBuiltAgainWhenWritten()
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Path.Join(_directory, HistorySearchIndex.FileName), Encoding.ASCII.GetBytes(new string('x', 8192)));
        var damaged = 0;
        _index.Damaged += () => damaged++;

        Assert.Empty(Found("budget"));
        Assert.Equal(1, damaged);
        Assert.False(_index.Exists);

        _index.Upsert([Indexed("a", "budget")]);
        Assert.Equal(["a"], Found("budget"));
    }

    [Fact]
    public void AnIndexOfAnotherFormatIsReplaced()
    {
        _index.Upsert([Indexed("a", "budget")]);
        _index.Close();
        using (var connection = new SqliteConnection($"Data Source={Path.Join(_directory, HistorySearchIndex.FileName)};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE index_meta SET value = '0' WHERE key = 'format'";
            command.ExecuteNonQuery();
        }

        var damaged = 0;
        _index.Damaged += () => damaged++;

        Assert.Empty(_index.ContentHashes());
        Assert.Equal(1, damaged);
        _index.Create();
        Assert.True(_index.Exists);
        Assert.Equal((0, 0), _index.Counts());
    }

    [Fact]
    public void RemovedTextIsGoneFromTheFileAndDestroyDeletesTheFolder()
    {
        _index.Upsert([Indexed("keep", "ordinary words"), Indexed("gone", "Zyxwvutsrq is a secret word.")]);
        _index.Remove(["gone"]);
        _index.Close();

        var bytes = File.ReadAllBytes(Path.Join(_directory, HistorySearchIndex.FileName));
        Assert.Equal(-1, bytes.AsSpan().IndexOf("yxwvutsrq"u8));

        Assert.True(_index.Destroy());
        Assert.False(Directory.Exists(_directory));
    }
}

[SupportedOSPlatform("linux")]
public sealed class HistorySearchIndexerTests : IDisposable
{
    private readonly List<string> _failures = [];
    private readonly HistorySearchTestData.FakeHistory _history = new();
    private readonly string _root = TestPaths.CreateTempDirectory("tw-history-search");
    private readonly string _directory;
    private readonly HistorySearchIndex _index;
    private HistorySearchIndexer? _indexer;

    public HistorySearchIndexerTests()
    {
        _directory = Path.Join(_root, HistorySearchIndex.DirectoryName);
        _index = new HistorySearchIndex(_directory);
    }

    public void Dispose()
    {
        _indexer?.StopAsync().GetAwaiter().GetResult();
        _index.Dispose();
        Unblock();
        Directory.Delete(_root, recursive: true);
    }

    private HistorySearchIndexer Started(TimeSpan? upsertDelay = null, Func<bool>? isBusy = null,
        TimeSpan? startupDelay = null)
    {
        _indexer = new HistorySearchIndexer(_history, _index, (stage, _) =>
            {
                lock (_failures)
                {
                    _failures.Add(stage);
                }
            },
            isBusy, upsertDelay ?? TimeSpan.Zero, TimeSpan.FromMilliseconds(20), startupDelay ?? TimeSpan.Zero);
        _indexer.Start();
        return _indexer;
    }

    private int Failures(string stage)
    {
        lock (_failures)
        {
            return _failures.Count(failure => failure == stage);
        }
    }

    private IReadOnlyList<string> Indexed() => [.. _index.ContentHashes().Keys.Order(StringComparer.Ordinal)];

    private static async Task Eventually(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 200 && !condition(); attempt++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition());
    }

    // Linux deletes a file another program holds open, so a read-only file in a read-only folder stands in for one
    // that cannot be deleted or emptied.
    private void Block()
    {
        File.SetUnixFileMode(Path.Join(_directory, HistorySearchIndex.FileName), UnixFileMode.UserRead);
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    private void Unblock()
    {
        if (!Directory.Exists(_directory))
        {
            return;
        }

        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = Path.Join(_directory, HistorySearchIndex.FileName);
        if (File.Exists(file))
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // The indexer deletes the old file before it creates the new one, so the file can be missing for a moment.
    private static bool IsReadable(string file)
    {
        try
        {
            return (File.GetUnixFileMode(file) & UnixFileMode.UserRead) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    // A record the index file refuses to take, while every other write still works.
    private void RefuseToIndex(string id)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Join(_directory, HistorySearchIndex.FileName)};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            $"CREATE TRIGGER refuse BEFORE INSERT ON records WHEN new.record_id = '{id}' BEGIN SELECT RAISE(ABORT, 'refused'); END";
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task StartingIndexesHistoryAndChangesFollow()
    {
        _history.Replace(HistorySearchTestData.Record("a", "budget"), HistorySearchTestData.Record("b", "weather"),
            HistorySearchTestData.Record("failed", "budget") with { Status = TranscriptionRecordStatus.ProcessingFailed });
        var indexer = Started();

        await indexer.WaitForQueuedWorkAsync();

        Assert.True(indexer.IsEnabled);
        Assert.Equal(["a", "b"], Indexed());
        _history.Replace(HistorySearchTestData.Record("a", "holiday"), _history.Records[1], HistorySearchTestData.Record("c", "new"));
        await indexer.WaitForQueuedWorkAsync();
        Assert.Equal(["a", "b", "c"], Indexed());
        Assert.Equal(["a"], _index.Search("holiday", 10).Select(match => match.RecordId));
        Assert.Empty(_index.Search("budget", 10));
        lock (_failures)
        {
            Assert.Empty(_failures);
        }
    }

    [Fact]
    public async Task RemovalsDoNotWaitForChangedRecordsOrADictation()
    {
        var busy = false;
        _history.Replace(HistorySearchTestData.Record("a", "budget"), HistorySearchTestData.Record("b", "weather"));
        // ReSharper disable once AccessToModifiedClosure -- the test flips busy to stand in for a dictation that starts.
        var indexer = Started(TimeSpan.FromMinutes(5), () => busy);
        await indexer.WaitForQueuedWorkAsync();
        busy = true;

        _history.Replace(_history.Records[1], HistorySearchTestData.Record("c", "new"));

        await Eventually(() => !Indexed().Contains("a"));
        Assert.Equal(["b"], Indexed());
    }

    [Fact]
    public async Task ClearingHistoryReplacesTheIndexFileWithAnEmptyOne()
    {
        _history.Replace(HistorySearchTestData.Record("a", "Zyxwvutsrq budget"));
        var indexer = Started();
        await indexer.WaitForQueuedWorkAsync();

        _history.Replace();
        await indexer.WaitForQueuedWorkAsync();

        Assert.True(indexer.IsEnabled);
        Assert.Equal((0, 0), _index.Counts());
        _index.Close();
        Assert.Equal(-1, (await File.ReadAllBytesAsync(Path.Join(_directory, HistorySearchIndex.FileName))).AsSpan().IndexOf("yxwvutsrq"u8));
    }

    [Fact]
    public async Task ClearingHistoryDeletesTheIndexFileAlsoWhenARecordFollowsAtOnce()
    {
        _history.Replace(HistorySearchTestData.Record("a", "Zyxwvutsrq budget"));
        var indexer = Started();
        await indexer.WaitForQueuedWorkAsync();
        // Only deleting the folder removes this file; removing rows from the index leaves it.
        var marker = Path.Join(_directory, "marker");
        await File.WriteAllTextAsync(marker, "");

        _history.ClearThenReplace(HistorySearchTestData.Record("b", "weather"));
        await indexer.WaitForQueuedWorkAsync();

        Assert.False(File.Exists(marker));
        Assert.Equal(["b"], Indexed());
    }

    [Fact]
    public async Task RemovalsStillFollowHistoryAfterTheIndexerGaveUpOnAWrite()
    {
        var gone = HistorySearchTestData.Record("gone", "budget");
        var refused = HistorySearchTestData.Record("refused", "weather");
        _index.Upsert([HistorySearchRecord.From(gone)!]);
        _index.Close();
        RefuseToIndex("refused");
        _history.Replace(gone, refused);
        var checks = 0;

        // History drops "gone" during the last write the indexer tries before it gives up.
        Started(isBusy: () =>
        {
            if (Interlocked.Increment(ref checks) == 4)
            {
                _history.Replace(refused);
            }

            return false;
        });

        await Eventually(() => Failures("history-search.update-failed") == 4);
        await Eventually(() => Indexed().Count == 0);
    }

    [Fact]
    public async Task StartingWithAnIndexCatchesUpWithHistory()
    {
        _index.Upsert(
        [
            HistorySearchRecord.From(HistorySearchTestData.Record("gone", "budget"))!,
            HistorySearchRecord.From(HistorySearchTestData.Record("kept", "weather"))!,
        ]);
        _index.Close();
        _history.Replace(HistorySearchTestData.Record("kept", "weather"), HistorySearchTestData.Record("new", "holiday"));

        var indexer = Started();

        Assert.True(indexer.IsEnabled);
        await Eventually(() => Indexed().SequenceEqual(["kept", "new"]));
    }

    [Fact]
    public async Task UnreadableHistoryLeavesTheIndexAloneUntilItCanBeRead()
    {
        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        var indexer = Started();
        await indexer.WaitForQueuedWorkAsync();

        // A corrupt history.json reads as empty; that must not count as clearing History.
        _history.Readable = false;
        _history.Replace();
        await Assert.ThrowsAsync<InvalidOperationException>(() => indexer.WaitForQueuedWorkAsync());
        Assert.Equal(["a"], Indexed());
        Assert.True(Failures("history-search.history-unavailable") > 0);

        _history.Readable = true;
        _history.Replace(HistorySearchTestData.Record("a", "budget"), HistorySearchTestData.Record("b", "weather"));
        await indexer.WaitForQueuedWorkAsync();
        Assert.Equal(["a", "b"], Indexed());
    }

    [Fact]
    public async Task AnIndexThatCannotBeDeletedAfterClearingHistoryIsTriedAgainUntilItIsGone()
    {
        // File modes do not stop root.
        if (Environment.UserName == "root")
        {
            return;
        }

        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        var indexer = Started();
        await indexer.WaitForQueuedWorkAsync();
        _index.Close();
        Block();

        _history.Replace();
        await Assert.ThrowsAsync<InvalidOperationException>(() => indexer.WaitForQueuedWorkAsync());
        // The index still holds text History dropped, so searches leave it alone.
        Assert.False(indexer.IsEnabled);
        // Several tries pass while the file is blocked, and only the first failure is reported.
        await Task.Delay(300);
        Assert.Equal(1, Failures("history-search.delete-failed"));

        Unblock();
        await Eventually(() => indexer.IsEnabled);
        Assert.Equal((0, 0), _index.Counts());
        Assert.Equal(1, Failures("history-search.delete-failed"));
    }

    [Fact]
    public async Task AnUnopenableIndexOfAClearedHistoryIsDeletedAtStart()
    {
        if (Environment.UserName == "root")
        {
            return;
        }

        _index.Upsert([HistorySearchRecord.From(HistorySearchTestData.Record("a", "Zyxwvutsrq budget"))!]);
        _index.Close();
        var file = Path.Join(_directory, HistorySearchIndex.FileName);
        File.SetUnixFileMode(file, UnixFileMode.None);

        var indexer = Started();

        await Eventually(() => IsReadable(file));
        await indexer.WaitForQueuedWorkAsync();
        Assert.Equal((0, 0), _index.Counts());
        _index.Close();
        Assert.Equal(-1, (await File.ReadAllBytesAsync(file)).AsSpan().IndexOf("yxwvutsrq"u8));
    }

    [Fact]
    public async Task NothingWaitsForAnIndexerThatStopped()
    {
        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        var indexer = Started();
        await indexer.WaitForQueuedWorkAsync();

        await indexer.StopAsync();

        await indexer.WaitForQueuedWorkAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(indexer.IsEnabled);
    }

    [Fact]
    public async Task StoppingBeforeTheIndexCaughtUpRemovesWhatHistoryDropped()
    {
        _index.Upsert(
        [
            HistorySearchRecord.From(HistorySearchTestData.Record("gone", "budget"))!,
            HistorySearchRecord.From(HistorySearchTestData.Record("kept", "weather"))!,
        ]);
        _index.Close();
        _history.Replace(HistorySearchTestData.Record("kept", "weather"));
        var indexer = Started(startupDelay: TimeSpan.FromHours(1));

        await indexer.StopAsync();

        Assert.Equal(["kept"], Indexed());
    }

    [Fact]
    public async Task StoppingRightAfterHistoryIsClearedDeletesTheIndex()
    {
        // History cleared on close, before the indexer got to it.
        _index.Upsert([HistorySearchRecord.From(HistorySearchTestData.Record("a", "budget"))!]);
        _index.Close();
        var indexer = Started(startupDelay: TimeSpan.FromHours(1));

        await indexer.StopAsync();

        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task StoppingAgainWaitsForTheRunningStop()
    {
        using var stopping = new ManualResetEventSlim();
        using var finish = new ManualResetEventSlim();
        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        // ReSharper disable AccessToDisposedClosure -- the indexer has stopped before the test disposes the events.
        var indexer = Started(isBusy: () =>
        {
            stopping.Set();
            finish.Wait(TimeSpan.FromSeconds(10));
            return false;
        });
        // ReSharper restore AccessToDisposedClosure
        Assert.True(stopping.Wait(TimeSpan.FromSeconds(10)));

        var first = indexer.StopAsync();
        var second = indexer.StopAsync();
        await Task.Delay(50);
        Assert.False(second.IsCompleted);
        finish.Set();
        await second.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(first.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task StoppingRightAfterHistoryIsClearedAndARecordAddedDeletesTheIndex()
    {
        _index.Upsert([HistorySearchRecord.From(HistorySearchTestData.Record("a", "budget"))!]);
        _index.Close();
        _history.ClearThenReplace(HistorySearchTestData.Record("b", "weather"));
        var indexer = Started(startupDelay: TimeSpan.FromHours(1));

        await indexer.StopAsync();

        Assert.False(Directory.Exists(_directory));
    }

    [Fact]
    public async Task ADamagedIndexIsBuiltAgainInFull()
    {
        _history.Replace([.. Enumerable.Range(0, 120).Select(number => HistorySearchTestData.Record("r" + number, "budget " + number))]);
        var indexer = Started();
        await indexer.WaitForQueuedWorkAsync();
        _index.Close();
        await File.WriteAllBytesAsync(Path.Join(_directory, HistorySearchIndex.FileName), Encoding.ASCII.GetBytes(new string('x', 8192)));

        _history.Replace([.. _history.Records, HistorySearchTestData.Record("extra", "budget")]);
        await Eventually(() => Indexed().Count == 121);
    }
}

[SupportedOSPlatform("linux")]
public sealed class HistorySearchServiceTests : IDisposable
{
    private readonly HistorySearchTestData.FakeHistory _history = new();
    private readonly HistorySearchIndex _index;
    private readonly HistorySearchIndexer _indexer;
    private readonly string _root = TestPaths.CreateTempDirectory("tw-history-search");
    private readonly HistorySearchService _search;
    private volatile bool _busy;

    public HistorySearchServiceTests()
    {
        _index = new HistorySearchIndex(Path.Join(_root, HistorySearchIndex.DirectoryName));
        _indexer = new HistorySearchIndexer(_history, _index, (_, _) => { }, () => _busy, TimeSpan.Zero,
            TimeSpan.FromMilliseconds(20), TimeSpan.Zero);
        _search = new HistorySearchService(_index, _indexer, (_, _) => { });
    }

    public void Dispose()
    {
        _indexer.StopAsync().GetAwaiter().GetResult();
        _index.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private string[] Found(string query) =>
        _search.Search(_history.Records, query).Select(record => record.Id).ToArray();

    [Fact]
    public async Task RankedMatchesComeFirstThenTheRecordsThatHoldTheTextAsWritten()
    {
        _history.Replace(
            HistorySearchTestData.Record("mention", "The report mentions the budget once among many other words about rain and wind."),
            HistorySearchTestData.Record("app", "nothing here") with { AppName = "Budget Planner" },
            HistorySearchTestData.Record("focus", "Budget, budget, budget."),
            HistorySearchTestData.Record("failed", "budget") with { Status = TranscriptionRecordStatus.TranscriptionFailed });
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();

        // The index ranks; the app name and the failed record still match as written, in History's order.
        Assert.Equal(["focus", "mention", "app", "failed"], Found("budget"));
        // Folded and German spellings come from the index alone.
        Assert.Equal(["focus", "mention"], Found("BÜDGET"));
    }

    [Fact]
    public async Task AnUnreadableIndexFallsBackToThePlainSearch()
    {
        if (Environment.UserName == "root")
        {
            return;
        }

        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();
        _index.Close();
        var file = Path.Join(_root, HistorySearchIndex.DirectoryName, HistorySearchIndex.FileName);
        File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            Assert.Equal(["a"], Found("budg"));
            // Only the index finds this spelling, so finding nothing shows the plain search ran.
            Assert.Empty(Found("BÜDGET"));
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void BeforeTheIndexIsBuiltTheSearchIsThePlainOne()
    {
        _history.Replace(HistorySearchTestData.Record("a", "budget"), HistorySearchTestData.Record("b", "weather"));

        Assert.Equal(["a"], Found("budg"));
        Assert.Empty(Found("BÜDGET"));
        Assert.Equal(["a", "b"], Found("  "));
    }

    [Fact]
    public async Task RecordsLeftOutOfTheSearchDoNotCrowdOutTheRankedMatches()
    {
        // More better matches from other apps than one search ranks, ahead of the one record the search covers.
        var others = Enumerable.Range(0, 1000)
            .Select(number => HistorySearchTestData.Record("other" + number, "budget budget") with { AppName = "Other" });
        var mine = HistorySearchTestData.Record("mine", "The budget among many other words about rain and wind.");
        _history.Replace([.. others, mine]);
        _index.Upsert([.. _history.Records.Select(record => HistorySearchRecord.From(record)!)]);
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();

        Assert.Equal(["mine"], _search.Search([mine], "BÜDGET").Select(record => record.Id));
    }

    [Fact]
    public async Task ARecordEditedSinceItWasIndexedIsNotFoundByItsOldText()
    {
        _history.Replace(HistorySearchTestData.Record("a", "budget meeting"));
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();
        Assert.Equal(["a"], Found("meeting"));

        // A dictation holds the new text back, so the index still has the old one, whose hash no longer matches.
        _busy = true;
        _history.Replace(HistorySearchTestData.Record("a", "weather report"));

        Assert.True(_indexer.IsEnabled);
        Assert.Single(_index.Search("meeting", 10));
        Assert.Empty(Found("meeting"));
        Assert.Equal(["a"], Found("weather"));
    }

    [Fact]
    public async Task OnlyRecordsWhoseTextTheIndexIsStillToTakeUpAwaitIt()
    {
        _history.Replace(
            HistorySearchTestData.Record("a", "budget meeting"),
            HistorySearchTestData.Record("failed", "budget") with { Status = TranscriptionRecordStatus.TranscriptionFailed });
        // Not started, the index takes nothing up.
        Assert.Empty(_search.AwaitingIndex(_history.Records)!);
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();
        Assert.Empty(_search.AwaitingIndex(_history.Records)!);

        _busy = true;
        _history.Replace(
            HistorySearchTestData.Record("a", "weather report"),
            HistorySearchTestData.Record("b", "new"),
            HistorySearchTestData.Record("failed", "budget") with { Status = TranscriptionRecordStatus.TranscriptionFailed });

        Assert.Equal(["a", "b"], _search.AwaitingIndex(_history.Records));
    }

    [Fact]
    public async Task AnUnreadableIndexCannotTellWhatAwaitsIt()
    {
        if (Environment.UserName == "root")
        {
            return;
        }

        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();
        _index.Close();
        var file = Path.Join(_root, HistorySearchIndex.DirectoryName, HistorySearchIndex.FileName);
        File.SetUnixFileMode(file, UnixFileMode.None);
        try
        {
            Assert.Null(_search.AwaitingIndex(_history.Records));
        }
        finally
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public async Task AnIndexTurnedOffForRepeatedDamageAnnouncesThatNothingAwaitsIt()
    {
        _history.Replace(HistorySearchTestData.Record("a", "budget"));
        _indexer.Start();
        await _indexer.WaitForQueuedWorkAsync();
        var updates = 0;
        // ReSharper disable once AccessToModifiedClosure -- the handler counts updates while the test runs.
        _indexer.Updated += () => Interlocked.Increment(ref updates);
        var file = Path.Join(_root, HistorySearchIndex.DirectoryName, HistorySearchIndex.FileName);

        // Three damaged files are built again, the fourth turns the index off.
        for (var damaged = 1; damaged <= 4; damaged++)
        {
            Assert.True(_indexer.IsEnabled);
            _index.Close();
            await File.WriteAllBytesAsync(file, Encoding.ASCII.GetBytes(new string('x', 8192)));
            Assert.Empty(_index.ContentHashes());
            await _indexer.WaitForQueuedWorkAsync();
            Assert.Equal(damaged, Volatile.Read(ref updates));
        }

        Assert.False(_indexer.IsEnabled);
        Assert.Empty(_search.AwaitingIndex(_history.Records)!);
    }
}

internal static class HistorySearchTestData
{
    internal static TranscriptionRecord Record(string id, string text, long recordedAt = 1_000) => new()
    {
        Id = id,
        Timestamp = DateTimeOffset.FromUnixTimeSeconds(recordedAt).UtcDateTime,
        RawText = text,
        FinalText = text,
    };

    // Raises RecordsChanged like History: once per saved change, on the saving thread.
    internal sealed class FakeHistory : IHistoryService
    {
        private volatile TranscriptionRecord[] _records = [];

        private long _clearCount;

        public volatile bool Readable = true;

        public IReadOnlyList<TranscriptionRecord> Records => [.. _records];
        public int TotalRecords => _records.Length;
        public int TotalWords => 0;
        public double TotalDuration => 0;
        public event Action? RecordsChanged;

        public bool TryGetRecords(out IReadOnlyList<TranscriptionRecord> records)
        {
            records = Readable ? Records : [];
            return Readable;
        }

        public long ClearCount => Interlocked.Read(ref _clearCount);

        public void Replace(params TranscriptionRecord[] records)
        {
            _records = records;
            RecordsChanged?.Invoke();
        }

        // History cleared and the records added before anyone reads it.
        public void ClearThenReplace(params TranscriptionRecord[] records)
        {
            Interlocked.Increment(ref _clearCount);
            Replace(records);
        }

        public Task EnsureLoadedAsync() => Task.CompletedTask;
        public void AddRecord(TranscriptionRecord record) => throw new NotSupportedException();
        public void UpdateRecord(string id, string finalText) => throw new NotSupportedException();

        public void SetPendingCorrectionSuggestions(string id, IReadOnlyList<CorrectionSuggestion> suggestions) =>
            throw new NotSupportedException();

        public void DeleteRecord(string id) => throw new NotSupportedException();
        public void ClearAll() => throw new NotSupportedException();
        public (IReadOnlyList<TranscriptionRecord> Records, HistoryFileProblem? Problem) SearchWithStatus(string query) => throw new NotSupportedException();
        public void PurgeOldRecords(TimeSpan? retention) => throw new NotSupportedException();
        public IReadOnlyList<string> GetDistinctApps() => [];

        public string ExportToText(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null) =>
            throw new NotSupportedException();

        public string ExportToCsv(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null) =>
            throw new NotSupportedException();

        public string ExportToMarkdown(IReadOnlyList<TranscriptionRecord> records, ExportLabels? labels = null) =>
            throw new NotSupportedException();

        public string ExportToJson(IReadOnlyList<TranscriptionRecord> records) => throw new NotSupportedException();
    }
}
