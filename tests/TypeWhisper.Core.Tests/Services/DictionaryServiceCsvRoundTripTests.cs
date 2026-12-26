using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>An unchanged export imports as "nothing changed" over the same dictionary and restores every entry into an empty one.</summary>
public sealed class DictionaryServiceCsvRoundTripTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("tw-dictionary-csv-").FullName;
    private readonly DictionaryService _sut;

    public DictionaryServiceCsvRoundTripTests()
    {
        _sut = EmptyProfile();
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void RoundTrip_CaseSensitivePair()
    {
        AddCasePair();

        AssertRoundTrips(expectedRestored: 2);
        Assert.Equal("United States and you and me", _sut.PreviewCorrections("US and us"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData(" ")]
    [InlineData(" -- ")]
    [InlineData("two\nlines\n")]
    public void RoundTrip_ReplacementFromTheApi(string replacement)
    {
        _sut.UpsertCorrection("dash", replacement, caseSensitive: false);

        AssertRoundTrips(expectedRestored: 1);
    }

    [Fact]
    public void RoundTrip_OriginalWithOuterSpacesFromTheApi()
    {
        _sut.UpsertCorrection(" dash ", "x", caseSensitive: false);

        AssertRoundTrips(expectedRestored: 1);
    }

    // The page stores a blank replacement as null, which never applies; it must not come back as "delete this phrase".
    [Fact]
    public void RoundTrip_CorrectionWithoutReplacementStaysInert()
    {
        AddCorrection("dash", null);

        AssertRoundTrips(expectedRestored: 1);
        Assert.Equal("a dash b", _sut.PreviewCorrections("a dash b"));
    }

    [Fact]
    public void RoundTrip_EntriesThePageAcceptsTwice()
    {
        AddCasePair();
        AddCorrection("US", "any case");
        AddCorrection("foo", "first");
        AddCorrection("foo", "second", enabled: false);
        AddCorrection("Bar", "case", caseSensitive: true);
        AddCorrection("bar", "any");
        AddCorrection("bar", "regex", isRegex: true);
        AddTerm("Polish", enabled: false);
        AddTerm("polish");
        AddTerm("polish");

        AssertRoundTrips(expectedRestored: 11);
    }

    [Fact]
    public void RoundTrip_EveryExportedField()
    {
        _sut.AddEntries([
            Entry(DictionaryEntryType.Correction, "a, \"b\"", "c, \"d\"\ne") with
            {
                CaseSensitive = true, IsEnabled = false, IsStarred = true, Priority = 999, ExpandEscapes = true,
                Source = DictionaryEntrySource.AutoLearned,
            },
            Entry(DictionaryEntryType.Correction, @"x\s+ ", "") with { IsRegex = true, Priority = 3 },
            Entry(DictionaryEntryType.Term, "React", null) with
            {
                CaseSensitive = true, IsStarred = true, Priority = 7, CtcMinSimilarity = .65f,
                Source = DictionaryEntrySource.CorrectionSuggestion,
            },
        ]);

        AssertRoundTrips(expectedRestored: 3);
    }

    [Fact]
    public void RoundTrip_TermWithAReplacement()
    {
        _sut.AddEntry(Entry(DictionaryEntryType.Term, "React", "stray"));

        AssertRoundTrips(expectedRestored: 1);
    }

    [Fact]
    public void Import_RestoresTheMissingCopyOfATerm()
    {
        AddTerm("React", enabled: false);
        AddTerm("React");
        var csv = _sut.ExportToCsv();
        _sut.DeleteEntry(_sut.Entries[1].Id);

        Assert.Equal(1, _sut.ImportFromCsv(csv));
        Assert.Equal([false, true], _sut.Entries.Select(entry => entry.IsEnabled));
    }

    [Fact]
    public void Import_RestoresTheMissingThresholdOfATerm()
    {
        _sut.AddEntries([
            Entry(DictionaryEntryType.Term, "React", null) with { CtcMinSimilarity = .65f },
            Entry(DictionaryEntryType.Term, "React", null) with { CtcMinSimilarity = .8f },
        ]);
        var csv = _sut.ExportToCsv();
        _sut.DeleteEntry(_sut.Entries[0].Id);

        Assert.Equal(1, _sut.ImportFromCsv(csv));
        Assert.Equal([.8f, .65f], _sut.Entries.Select(entry => entry.CtcMinSimilarity));
    }

    [Fact]
    public void Import_RestoresExactSpellingOfCaseInsensitiveCorrections()
    {
        AddCorrection("Polish", "replacement");
        AddCorrection("polish", "replacement");
        var csv = _sut.ExportToCsv();
        _sut.DeleteEntry(_sut.Entries[0].Id);

        Assert.Equal(1, _sut.ImportFromCsv(csv));
        Assert.Equal(["polish", "Polish"], _sut.Entries.Select(entry => entry.Original));
        Assert.Equal(0, _sut.ImportFromCsv(csv));
    }

    [Fact]
    public void Import_ReservesEditedExactMatchBeforeFallingBackToAnotherSpelling()
    {
        AddCorrection("Polish", "language");
        AddCorrection("polish", "shine");
        var csv = _sut.ExportToCsv().Replace("shine", "buff");
        _sut.DeleteEntry(_sut.Entries[0].Id);

        Assert.Equal(2, _sut.ImportFromCsv(csv));
        Assert.Equal(["polish", "Polish"], _sut.Entries.Select(entry => entry.Original));
        Assert.Equal(["buff", "language"], _sut.Entries.Select(entry => entry.Replacement));
        Assert.Equal(0, _sut.ImportFromCsv(csv));
    }

    [Fact]
    public void Import_CasingOnlyChangeOfAnInsensitiveCorrectionIsANoOp()
    {
        AddCorrection("polish", "shine");
        var csv = _sut.ExportToCsv().Replace("polish", "Polish");

        Assert.Equal(0, _sut.ImportFromCsv(csv));
        Assert.Equal("polish", Assert.Single(_sut.Entries).Original);
    }

    [Fact]
    public void Import_RestoresTheMissingSpellingOfATerm()
    {
        AddTerm("Polish");
        AddTerm("polish");
        var csv = _sut.ExportToCsv();
        _sut.DeleteEntry(_sut.Entries[0].Id);

        Assert.Equal(1, _sut.ImportFromCsv(csv));
        Assert.Equal(["polish", "Polish"], _sut.Entries.Select(entry => entry.Original));
    }

    [Theory]
    [InlineData("Correction,us,all of us")]
    [InlineData("Correction,us,all of us,True,True,False,0,Import,False,False,,")]
    public void Import_RowAddedToAnExportReplacesTheRowForTheSameText(string row)
    {
        AddCasePair();
        var csv = _sut.ExportToCsv() + row;

        Assert.Equal(1, _sut.ImportFromCsv(csv));
        Assert.Equal("United States and all of us", _sut.PreviewCorrections("US and us"));
        Assert.Equal(2, _sut.Entries.Count);
        Assert.Equal(0, _sut.ImportFromCsv(csv));

        var restored = EmptyProfile();
        Assert.Equal(2, restored.ImportFromCsv(csv));
        Assert.Equal("United States and all of us", restored.PreviewCorrections("US and us"));
    }

    [Theory]
    [InlineData("Correction,foo,")]
    [InlineData("Correction,foo,,False,True,False,0,Import,False,False,,")]
    public void Import_BlankRowAddedToAnExportChangesNothing(string row)
    {
        AddCorrection("foo", "bar");
        var csv = _sut.ExportToCsv() + row;

        Assert.Equal(0, _sut.ImportFromCsv(csv));

        var restored = EmptyProfile();
        Assert.Equal(1, restored.ImportFromCsv(csv));
        Assert.Equal("a bar b", restored.PreviewCorrections("a foo b"));
    }

    [Fact]
    public void Import_KeepsAnOriginalWithOuterSpacesApart()
    {
        _sut.UpsertCorrection(" dash ", "x", caseSensitive: false);

        Assert.Equal(1, _sut.ImportFromCsv("Correction,dash,y"));
        Assert.Equal([" dash ", "dash"], _sut.Entries.Select(entry => entry.Original));
        Assert.Equal(["x", "y"], _sut.Entries.Select(entry => entry.Replacement));
    }

    [Theory]
    [InlineData("a.b", "a.b", true)]
    [InlineData("foo", "FOO", false)]
    public void Import_FileWithoutExactTextKeepsTheLastRowAcrossCaseSensitivity(string first, string last, bool isRegex)
    {
        _sut.ImportFromCsv(
            $"Correction,{first},one,False,True,False,0,Import,False,{isRegex}\n"
            + $"Correction,{last},two,True,True,False,0,Import,False,{isRegex}"
        );

        Assert.Equal("two", Assert.Single(_sut.Entries).Replacement);
    }

    [Theory]
    [InlineData("Reviewed", "True")]
    [InlineData("ExactText", "True")]
    [InlineData("ExactText", "False")]
    [InlineData("ExactText", "")]
    public void Import_ClearedReplacementNeverDeletesThePhrase(string column, string value)
    {
        var csv = "EntryType,Original,Replacement,CaseSensitive,IsEnabled,IsStarred,Priority,Source,ExpandEscapes,"
            + $"IsRegex,CtcMinSimilarity,{column}\nCorrection,foo,,False,True,False,0,Import,False,False,,{value}";
        _sut.ImportFromCsv(csv);
        Assert.Equal("a foo b", _sut.PreviewCorrections("a foo b"));

        AddCorrection("foo", "bar");
        _sut.ImportFromCsv(csv);
        Assert.Equal("a bar b", _sut.PreviewCorrections("a foo b"));
    }

    [Fact]
    public void Import_ExportFromBeforeTheExactTextColumnKeepsCasePair()
    {
        const string csv = """
            EntryType,Original,Replacement,CaseSensitive,IsEnabled,IsStarred,Priority,Source,ExpandEscapes,IsRegex,CtcMinSimilarity
            Correction,US,United States,True,True,False,0,Manual,True,False,
            Correction,us,you and me,True,True,False,0,Manual,True,False,
            """;

        Assert.Equal(2, _sut.ImportFromCsv(csv));
        Assert.Equal("United States and you and me", _sut.PreviewCorrections("US and us"));
        Assert.Equal(0, _sut.ImportFromCsv(csv));
        Assert.Equal(2, _sut.Entries.Count);
    }

    [Fact]
    public void Import_EditedExportUpdatesOnlyTheEditedEntry()
    {
        AddCasePair();
        AddCorrection("dash", " -- ");
        var before = _sut.Entries;
        var csv = _sut.ExportToCsv().Replace("you and me", "all of us");

        Assert.Equal(1, _sut.ImportFromCsv(csv));

        Assert.Equal(before.Select(entry => entry.Id), _sut.Entries.Select(entry => entry.Id));
        Assert.Equal(
            ["United States", "all of us", " -- "],
            _sut.Entries.Select(entry => entry.Replacement)
        );
        Assert.Equal(0, _sut.ImportFromCsv(csv));
    }

    [Fact]
    public void Import_EditedCaseSensitiveFlagUpdatesTheEntry()
    {
        AddCorrection("us", "you and me");
        var id = Assert.Single(_sut.Entries).Id;
        var csv = _sut.ExportToCsv().Replace("you and me,False", "you and me,True");

        Assert.Equal(1, _sut.ImportFromCsv(csv));

        var entry = Assert.Single(_sut.Entries);
        Assert.Equal(id, entry.Id);
        Assert.True(entry.CaseSensitive);
        Assert.Equal(0, _sut.ImportFromCsv(csv));
    }

    [Theory]
    [InlineData("Correction,foo,")]
    [InlineData("Correction,foo,\"\"")]
    [InlineData("Correction,foo, ")]
    [InlineData("\"Correction\",\"foo\",\"\",\"False\",\"True\",\"False\",\"0\",\"Import\",\"False\",\"False\",\"\"")]
    [InlineData("Correction,foo,,False,True,False,0,Import,False,False,,")]
    public void Import_MissingReplacementNeverDeletesThePhrase(string row)
    {
        _sut.ImportFromCsv(row);
        Assert.Equal("a foo b", _sut.PreviewCorrections("a foo b"));

        AddCorrection("foo", "bar");
        _sut.ImportFromCsv(row);
        Assert.Equal("a bar b", _sut.PreviewCorrections("a foo b"));
    }

    [Fact]
    public void Import_HandMadeFileWithSpacesAfterCommasIsTrimmed()
    {
        Assert.Equal(1, _sut.ImportFromCsv("EntryType, Original, Replacement\nCorrection, foo, bar \n"));

        Assert.Equal("a bar b", _sut.PreviewCorrections("a foo b"));
    }

    private void AddCasePair()
    {
        AddCorrection("US", "United States", caseSensitive: true);
        AddCorrection("us", "you and me", caseSensitive: true);
    }

    private void AddCorrection(
        string original,
        string? replacement,
        bool caseSensitive = false,
        bool enabled = true,
        bool isRegex = false
    ) =>
        _sut.AddEntry(
            Entry(DictionaryEntryType.Correction, original, replacement) with
            {
                CaseSensitive = caseSensitive, IsEnabled = enabled, IsRegex = isRegex,
            }
        );

    private void AddTerm(string term, bool enabled = true) =>
        _sut.AddEntry(Entry(DictionaryEntryType.Term, term, null) with { IsEnabled = enabled });

    private static DictionaryEntry Entry(DictionaryEntryType type, string original, string? replacement) =>
        new() { Id = Guid.NewGuid().ToString(), EntryType = type, Original = original, Replacement = replacement };

    private DictionaryService EmptyProfile() => new(Path.Join(_directory, $"{Guid.NewGuid():N}.json"));

    private void AssertRoundTrips(int expectedRestored)
    {
        var csv = _sut.ExportToCsv();
        var before = _sut.Entries;

        var changedInPlace = _sut.ImportFromCsv(csv);
        Assert.Equal(before, _sut.Entries);
        Assert.Equal(0, changedInPlace);

        var restored = EmptyProfile();
        var added = restored.ImportFromCsv(csv);
        Assert.Equal(Exported(before), Exported(restored.Entries));
        Assert.Equal(expectedRestored, added);
        Assert.Equal(csv, restored.ExportToCsv());
        Assert.Equal(0, restored.ImportFromCsv(csv));
        Assert.Equal(expectedRestored, restored.Entries.Count);
    }

    // The export doesn't carry ids, dates or usage counts, and sorts its rows.
    private static IEnumerable<DictionaryEntry> Exported(IEnumerable<DictionaryEntry> entries) =>
        entries
            .Select(entry => entry with
            {
                Id = "", CreatedAt = default, LastUsedAt = null, LastCorrectedAt = null, UsageCount = 0,
                TimesApplied = 0, TimesCorrected = 0,
            })
            .OrderBy(entry => entry.EntryType)
            .ThenBy(entry => entry.Original, StringComparer.OrdinalIgnoreCase);
}
