using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

public sealed class DictionaryCsvImportTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
    private DictionaryService Open() => new(Path.Join(_directory.FullName, "dictionary.json"));

    public void Dispose() => _directory.Delete(recursive: true);

    [Theory]
    [InlineData("1,Alice Smith,Berlin\n2,Bob,Paris\n10,Charlie,London")]
    [InlineData("EntryType;Original;Replacement\nCorrection;old;bad")]
    [InlineData("EntryType,Replacement,Original\nCorrection,old,bad")]
    [InlineData("Correction,old,bad\nTerm,\"unclosed\nTerm,hidden")]
    [InlineData("Term,first\nCorrection,o\"ld\",bad")]
    [InlineData("Term,first\nCorrection,\"old\"wrong,bad")]
    [InlineData("Term,first\nTerm,second\0binary")]
    [InlineData("Term,first\nTerm,second\u0001binary")]
    [InlineData("EntryType,Original\nTerm,second\0binary")]
    public void InvalidFileNeverCommitsAPrefixOrNotifies(string csv)
    {
        var service = Open();
        service.UpsertCorrection("old", "safe", false);
        var changed = 0;
        service.EntriesChanged += () => changed++;

        Assert.Equal(0, service.ImportFromCsv(csv));

        Assert.Equal(0, changed);
        Assert.Equal("safe", Assert.Single(Open().Entries).Replacement);
    }

    [Theory]
    [InlineData("yes", true)]
    [InlineData(" NO ", false)]
    [InlineData("1", true)]
    [InlineData("0", false)]
    [InlineData("", true)]
    [InlineData("  ", true)]
    [InlineData("TRUE", true)]
    [InlineData("false", false)]
    public void SpreadsheetEnabledValuesHaveExplicitMeanings(string value, bool expected)
    {
        var service = Open();
        Assert.Equal(1, service.ImportFromCsv($"Term,example,,,{value}"));
        Assert.Equal(expected, Assert.Single(service.Entries).IsEnabled);
    }

    [Fact]
    public void UnknownFlagsCannotDisableOrOverwriteAnExistingCorrection()
    {
        var service = Open();
        service.UpsertCorrection("old", "safe", false);
        Assert.Equal(0, service.ImportFromCsv("Correction,old,bad,,maybe"));
        Assert.Equal("safe", Assert.Single(service.Entries).Replacement);
    }

    [Fact]
    public void MixedFileReportsEverySkippedRowOnceAndCommitsValidChangesTogether()
    {
        var service = Open();
        var changes = 0;
        service.EntriesChanged += () => changes++;
        var report = service.ImportCsv("""
            EntryType,Original,Replacement,CaseSensitive,Enabled,IsStarred,Priority,Source

            Term,coffee
            Term,coffee
            Term
            1,Alice Smith,Berlin
            10,invalid
            Invalid,wrong
            Term,   ,
            Correction,word,
            Correction,word,replacement,,maybe
            Correction,word,replacement,,,,bad
            Correction,word,replacement,,,,,123
            Correction,word,replacement,YES,1,no,5,Manual
            Correction,word,replacement,YES,1,no,5,Manual
            """);

        Assert.Null(report.Error);
        Assert.Equal(2, report.Imported);
        Assert.Equal(11, report.Skipped);
        Assert.Equal(2, report.SkippedByReason[DictionaryCsvSkip.Duplicate]);
        Assert.Equal(1, report.SkippedByReason[DictionaryCsvSkip.Columns]);
        Assert.Equal(3, report.SkippedByReason[DictionaryCsvSkip.EntryType]);
        Assert.Equal(1, report.SkippedByReason[DictionaryCsvSkip.Original]);
        Assert.Equal(1, report.SkippedByReason[DictionaryCsvSkip.Replacement]);
        Assert.Equal(1, report.SkippedByReason[DictionaryCsvSkip.Boolean]);
        Assert.Equal(2, report.SkippedByReason[DictionaryCsvSkip.Metadata]);
        Assert.Equal(1, changes);
        Assert.Equal(2, Open().Entries.Count);
        var correction = Assert.Single(service.Entries, entry => entry.EntryType == DictionaryEntryType.Correction);
        Assert.True(correction.CaseSensitive);
        Assert.True(correction.IsEnabled);
        Assert.False(correction.IsStarred);
    }

    [Fact]
    public void QuotedFieldsKeepCommasQuotesAndLineBreaksAcrossLegacyAndModernRows()
    {
        var service = Open();
        var report = service.ImportCsv(
            "\uFEFFterm,\"a,b\"\rcorrection,\"say \"\"hello\"\"\",\"first\r\nsecond\"\r\nTerm,last");
        Assert.Equal(3, report.Imported);
        Assert.Equal(0, report.Skipped);
        Assert.Contains(service.Entries, entry => entry.Original == "a,b");
        Assert.Contains(service.Entries, entry => entry is { Original: "say \"hello\"", Replacement: "first\r\nsecond" });
        var repeated = service.ImportCsv(service.ExportToCsv());
        Assert.Equal(0, repeated.Imported);
        Assert.Equal(3, repeated.SkippedByReason[DictionaryCsvSkip.Duplicate]);
    }

    [Fact]
    public void ExportWithControlCharactersImportsAgain()
    {
        var source = Open();
        source.UpsertCorrection("first\vsecond", "one\u0001two\v", false);
        var csv = source.ExportToCsv();

        var target = new DictionaryService(Path.Join(_directory.FullName, "target.json"));
        var result = target.ImportCsv("\uFEFF" + csv);

        Assert.Null(result.Error);
        Assert.Equal(csv, target.ExportToCsv());
        Assert.Equal("one\u0001two\v", Assert.Single(target.Entries).Replacement);
    }

    [Theory]
    [InlineData("", DictionaryCsvError.NotDictionary)]
    [InlineData("EntryType;Original\nTerm;hello", DictionaryCsvError.NotDictionary)]
    [InlineData("1,Alice,Berlin", DictionaryCsvError.NotDictionary)]
    [InlineData("Term,valid\nTerm,\"lost", DictionaryCsvError.InvalidQuotes)]
    public void WholeFileRefusalGivesAReason(string csv, DictionaryCsvError expected)
    {
        var service = Open();
        var result = service.ImportCsv(csv);
        Assert.Equal(expected, result.Error);
        Assert.Equal(0, result.Imported);
        Assert.Empty(service.Entries);
    }
}
