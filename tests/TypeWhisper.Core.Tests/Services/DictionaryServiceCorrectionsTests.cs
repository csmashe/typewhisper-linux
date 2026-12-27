using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Covers the corrections/terms surface of <see cref="DictionaryService" /> (upsert, delete, enabled-only filtering).</summary>
public sealed class DictionaryServiceCorrectionsTests : IDisposable
{
    private readonly string _filePath;
    private readonly DictionaryService _sut;

    public DictionaryServiceCorrectionsTests()
    {
        _filePath = Path.GetTempFileName();
        _sut = new DictionaryService(_filePath);
    }

    public void Dispose()
    {
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }
    }

    [Fact]
    public void GetCorrections_ReturnsEnabledOnly()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Correction,
            Original = "teh",
            Replacement = "the",
            IsEnabled = true,
        });
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "2",
            EntryType = DictionaryEntryType.Correction,
            Original = "recieve",
            Replacement = "receive",
            IsEnabled = false,
        });
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "3",
            EntryType = DictionaryEntryType.Term,
            Original = "React",
        });

        var corrections = _sut.GetCorrections();

        Assert.Single(corrections);
        Assert.Equal("teh", corrections[0].Original);
        Assert.Equal("the", corrections[0].Replacement);
    }

    [Fact]
    public void UpsertCorrection_Insert()
    {
        var added = _sut.UpsertCorrection("teh", "the", caseSensitive: false);

        Assert.Equal("teh", added.Original);
        Assert.Equal("the", added.Replacement);
        Assert.Single(_sut.GetCorrections());
    }

    [Fact]
    public void UpsertCorrection_UpdatesExistingCaseInsensitive()
    {
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);
        _sut.UpsertCorrection("TEH", "THE", caseSensitive: true);

        var corrections = _sut.GetCorrections();
        Assert.Single(corrections);
        Assert.Equal("THE", corrections[0].Replacement);
        Assert.True(corrections[0].CaseSensitive);
    }

    [Fact]
    public void UpsertCorrection_IdenticalReupsert_DoesNotRaiseEntriesChanged()
    {
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);
        var changes = 0;
        _sut.EntriesChanged += () => changes++;

        _sut.UpsertCorrection("teh", "the", caseSensitive: false);
        Assert.Equal(0, changes);

        _sut.UpsertCorrection("teh", "THE", caseSensitive: false);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void DeleteCorrection_Match()
    {
        _sut.UpsertCorrection("teh", "the", false);

        var deleted = _sut.DeleteCorrection("teh");

        Assert.True(deleted);
        Assert.Empty(_sut.GetCorrections());
    }

    [Fact]
    public void DeleteCorrection_NoMatch()
    {
        _sut.UpsertCorrection("teh", "the", false);

        var deleted = _sut.DeleteCorrection("xyz");

        Assert.False(deleted);
        Assert.Single(_sut.GetCorrections());
    }

    [Fact]
    public void DeleteTerm_Match()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "FooCorp",
        });

        var deleted = _sut.DeleteTerm("foocorp");

        Assert.True(deleted);
        Assert.Empty(_sut.GetEnabledTerms());
    }

    [Fact]
    public void DeleteTerm_NoMatch_ReturnsFalse()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "FooCorp",
        });

        var deleted = _sut.DeleteTerm("BarCorp");

        Assert.False(deleted);
        Assert.Single(_sut.GetEnabledTerms());
    }

    [Fact]
    public void DeleteTerm_LeavesCorrectionsAlone()
    {
        _sut.UpsertCorrection("teh", "the", false);
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "1",
            EntryType = DictionaryEntryType.Term,
            Original = "teh",
        });

        var deleted = _sut.DeleteTerm("teh");

        Assert.True(deleted);
        Assert.Single(_sut.GetCorrections());
    }

    [Fact]
    public void ApplyCorrections_SkipsARuleThatWouldMultiplyTheText()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "everywhere", EntryType = DictionaryEntryType.Correction,
            Original = "(?:)", Replacement = new string('x', 10_000), IsRegex = true,
        });
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);

        Assert.Equal("the text stays short", _sut.ApplyCorrections("teh text stays short"));
        Assert.Equal(0, _sut.SuspendedCorrectionCount);
    }

    [Fact]
    public void ApplyCorrections_KeepsALongReplacementOfAShortDictation()
    {
        var signature = new string('s', 10_000);
        _sut.UpsertCorrection("my signature", signature, caseSensitive: false);

        Assert.Equal(signature, _sut.ApplyCorrections("my signature"));
    }

    [Fact]
    public void ApplyCorrections_KeepsAResultUnderTheLimitWhenALaterMatchShrinksTheText()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "mixed", EntryType = DictionaryEntryType.Correction,
            Original = "a|b+", Replacement = new string('x', 1_000), IsRegex = true,
        });

        var result = _sut.ApplyCorrections(new string('a', 34) + new string('b', 5_000));

        Assert.Equal(new string('x', 35_000), result);
    }

    [Fact]
    public void PreviewCorrections_DoesNotSetATimedOutRuleAside()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "slow", EntryType = DictionaryEntryType.Correction,
            Original = "(a+)+$", Replacement = "b", IsRegex = true,
        });

        _sut.PreviewCorrections(new string('a', 40) + "!");

        Assert.Equal(0, _sut.SuspendedCorrectionCount);
    }

    [Fact]
    public void ApplyCorrections_SetsATimedOutRuleAsideUntilTheDictionaryChanges()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "slow", EntryType = DictionaryEntryType.Correction,
            Original = "(a+)+$", Replacement = "b", IsRegex = true,
        });
        _sut.UpsertCorrection("teh", "the", caseSensitive: false);
        var input = "teh " + new string('a', 40) + "!";
        var expected = "the " + new string('a', 40) + "!";

        Assert.Equal(expected, _sut.ApplyCorrections(input));
        Assert.Equal(1, _sut.SuspendedCorrectionCount);
        Assert.Equal(expected, _sut.ApplyCorrections(input));
        Assert.Equal(1, _sut.SuspendedCorrectionCount);

        _sut.UpsertCorrection("recieve", "receive", caseSensitive: false);

        Assert.Equal(0, _sut.SuspendedCorrectionCount);
        Assert.Equal(expected, _sut.ApplyCorrections(input));
        Assert.Equal(1, _sut.SuspendedCorrectionCount);
    }

    [Fact]
    public void AnEditPublishedWithoutADirectorySyncLiftsATimedOutRule()
    {
        var syncFails = false;
        var sut = new DictionaryService(
            _filePath,
            (file, json) =>
            {
                AtomicFileWrite.WriteAllText(file, json);
                // ReSharper disable once AccessToModifiedClosure -- the test flips syncFails between writes on purpose.
                if (syncFails)
                {
                    throw new AtomicFileWriteIndeterminateCommitException(
                        file,
                        Path.GetDirectoryName(file)!,
                        new IOException("fsync failed")
                    );
                }
            }
        );
        var slow = new DictionaryEntry
        {
            Id = "slow", EntryType = DictionaryEntryType.Correction,
            Original = "(a+)+$", Replacement = "b", IsRegex = true,
        };
        sut.AddEntry(slow);
        sut.UpsertCorrection("teh", "the", caseSensitive: false);
        sut.ApplyCorrections(new string('a', 40) + "!");
        Assert.Equal(1, sut.SuspendedCorrectionCount);
        syncFails = true;

        // Usage counters don't change any pattern, so they keep the rule set aside.
        Assert.Equal("the", sut.ApplyCorrections("teh"));
        Assert.Equal(1, sut.SuspendedCorrectionCount);

        Assert.Throws<AtomicFileWriteIndeterminateCommitException>(() =>
            sut.UpdateEntry(slow with { Replacement = "c" })
        );

        Assert.Equal(0, sut.SuspendedCorrectionCount);
        Assert.Equal("c", sut.ApplyCorrections("aaa"));
    }

    [Fact]
    public void ApplyCorrections_StopsOnceTheTimeBudgetIsSpent()
    {
        _sut.AddEntries(Enumerable.Range(0, 8).Select(index => new DictionaryEntry
        {
            Id = "slow" + index, EntryType = DictionaryEntryType.Correction,
            Original = "(a+)+" + new string('$', index + 1), Replacement = "b", IsRegex = true,
        }));

        _sut.ApplyCorrections(new string('a', 40) + "!");

        // Each rule may take 250 ms, so the one-second budget leaves some of the eight unrun.
        Assert.InRange(_sut.SuspendedCorrectionCount, 1, 6);
    }

    [Fact]
    public void PreviewSegmentCorrections_SharesOneBudgetAndCorrectsEverySegmentByPriority()
    {
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "first", EntryType = DictionaryEntryType.Correction,
            Original = "teh", Replacement = "the", Priority = 1,
        });
        _sut.AddEntries(Enumerable.Range(0, 8).Select(index => new DictionaryEntry
        {
            Id = "slow" + index, EntryType = DictionaryEntryType.Correction,
            Original = "(a+)+" + new string('$', index + 1), Replacement = "b", IsRegex = true,
        }));
        _sut.AddEntry(new DictionaryEntry
        {
            Id = "last", EntryType = DictionaryEntryType.Correction,
            Original = "adn", Replacement = "and", Priority = -1,
        });
        var tail = new string('a', 40) + "!";

        var result = _sut.PreviewSegmentCorrections(["teh adn " + tail, "adn teh " + tail]);

        // The slow rules spend the budget, so only the rule before them runs, on every segment.
        Assert.Equal(["the adn " + tail, "adn the " + tail], result);
        Assert.Equal(0, _sut.SuspendedCorrectionCount);
        Assert.All(_sut.Entries, entry => Assert.Equal(0, entry.UsageCount));
    }
}
