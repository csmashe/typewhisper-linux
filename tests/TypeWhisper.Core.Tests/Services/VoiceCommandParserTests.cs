using TypeWhisper.Core.Models;
using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

/// <summary>Covers <see cref="VoiceCommandParser" />: trailing voice commands (press enter, new line/paragraph, cancel) vs. literal text.</summary>
public sealed class VoiceCommandParserTests
{
    [Theory]
    [InlineData("Hello world press enter", "Hello world")]
    [InlineData("Hello world, press enter.", "Hello world")]
    [InlineData("Hello world PRESS ENTER!", "Hello world")]
    public void Parse_PressEnterSuffix_RemovesCommandAndSetsAutoEnter(
        string input,
        string expectedText
    )
    {
        var result = VoiceCommandParser.Parse(input);

        Assert.Equal(expectedText, result.Text);
        Assert.True(result.AutoEnter);
        Assert.False(result.CancelInsertion);
    }

    [Fact]
    public void Parse_PressEnterAlone_SendsEnterWithoutText()
    {
        var result = VoiceCommandParser.Parse("press enter");

        Assert.Equal("", result.Text);
        Assert.True(result.AutoEnter);
        Assert.False(result.CancelInsertion);
    }

    [Theory]
    [InlineData("Hello world press enter", "Hello world press enter")]
    [InlineData("Hello press enter new line", "Hello press enter\n")]
    public void Parse_PressEnterNotRecognized_KeepsThePhraseAsWords(string input, string expectedText)
    {
        var result = VoiceCommandParser.Parse(input, recognizePressEnter: false);

        Assert.Equal(expectedText, result.Text);
        Assert.False(result.AutoEnter);
    }

    [Theory]
    [InlineData("Hello new line", "Hello\n")]
    [InlineData("Hello new paragraph", "Hello\n\n")]
    public void Parse_LineBreakSuffixes_ConvertToNewlines(string input, string expectedText)
    {
        var result = VoiceCommandParser.Parse(input);

        Assert.Equal(expectedText, result.Text);
        Assert.False(result.AutoEnter);
    }

    [Fact]
    public void Parse_ChainedSuffixCommands_AppliesAllSuffixes()
    {
        var result = VoiceCommandParser.Parse("Hello new paragraph press enter");

        Assert.Equal("Hello\n\n", result.Text);
        Assert.True(result.AutoEnter);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("cancel.")]
    [InlineData("press enter cancel")]
    public void Parse_CancelWithoutMeaningfulContent_CancelsInsertion(string input)
    {
        var result = VoiceCommandParser.Parse(input);

        Assert.Equal("", result.Text);
        Assert.True(result.CancelInsertion);
    }

    [Theory]
    [InlineData("hello cancel cancel", "hello", false)]
    [InlineData("new line cancel press enter cancel", "", true)]
    public void Parse_StackedCancels_KeepContentOrCancel(string input, string expected, bool cancels)
    {
        var result = VoiceCommandParser.Parse(input);

        Assert.Equal(expected, result.Text);
        Assert.Equal(cancels, result.CancelInsertion);
    }

    [Fact]
    public void Parse_ManyStackedCancels_FinishesQuickly()
    {
        var input = "hello" + string.Concat(Enumerable.Repeat(" cancel", 200));

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = VoiceCommandParser.Parse(input);

        Assert.Equal("hello", result.Text);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Parse_NonSuffixPhrasesRemainNormalText()
    {
        var result = VoiceCommandParser.Parse("Please write the words press enter in the note");

        Assert.Equal("Please write the words press enter in the note", result.Text);
        Assert.False(result.AutoEnter);
        Assert.False(result.CancelInsertion);
    }

    [Theory]
    [InlineData("How are you? Press enter.", "How are you?")]
    [InlineData("Stop! press enter", "Stop!")]
    [InlineData("I am done. Press enter.", "I am done.")]
    [InlineData("Is it, press enter", "Is it")]
    [InlineData("Items: \t; press enter", "Items")]
    [InlineData("How are you?, press enter", "How are you?")]
    [InlineData("How are you? Cancel.", "How are you?")]
    [InlineData("How are you? New line.", "How are you?\n")]
    [InlineData("How are you? New paragraph press enter", "How are you?\n\n")]
    public void Parse_CommandAfterSentence_KeepsTheSentenceEnding(string input, string expectedText)
    {
        Assert.Equal(expectedText, VoiceCommandParser.Parse(input).Text);
    }

    [Theory]
    [InlineData("Hello there\n", "Hello there\n", false)]
    [InlineData("Hello there\n\n", "Hello there\n\n", false)]
    [InlineData("Hello there,\n", "Hello there\n", false)]
    [InlineData("How are you?\n", "How are you?\n", false)]
    [InlineData("Hello \npress enter", "Hello\n", true)]
    [InlineData("Hello\n\npress enter", "Hello\n\n", true)]
    [InlineData("Hello\ncancel", "Hello\n", false)]
    [InlineData("Hello press enter\n", "Hello\n", true)]
    [InlineData("Hello\n! press enter", "Hello\n", true)]
    [InlineData("Hello\n!\n\npress enter", "Hello\n\n\n", true)]
    [InlineData("Hello\r\n!\r\npress enter", "Hello\r\n\r\n", true)]
    [InlineData("How are you?\n\npress enter", "How are you?\n\n", true)]
    [InlineData("  \nhello  ", "\nhello", false)]
    [InlineData("\npress enter", "\n", true)]
    public void Parse_ConvertedLineBreaks_Survive(string input, string expectedText, bool autoEnter)
    {
        var result = VoiceCommandParser.Parse(input);

        Assert.Equal(expectedText, result.Text);
        Assert.Equal(autoEnter, result.AutoEnter);
        Assert.False(result.CancelInsertion);
    }

    [Theory]
    [InlineData("\ncancel press enter cancel")]
    [InlineData("\n? cancel")]
    [InlineData("? cancel")]
    public void Parse_CancelAfterOnlyBreaksOrPunctuation_CancelsInsertion(string input)
    {
        Assert.True(VoiceCommandParser.Parse(input).CancelInsertion);
    }

    [Theory]
    [InlineData("  Hello there,  ", "Hello there,")]
    [InlineData("Hello\n!", "Hello\n!")]
    public void Parse_NoCommand_KeepsPunctuation(string input, string expectedText)
    {
        Assert.Equal(expectedText, VoiceCommandParser.Parse(input).Text);
    }

    [Theory]
    [InlineData("Regards,\n", "Regards,\n")]
    [InlineData(" \nif ready: \n ", "\nif ready:\n")]
    [InlineData("  Hello there,  ", "Hello there,")]
    public void TrimEdges_KeepsPunctuationAndLineBreaks(string input, string expectedText)
    {
        Assert.Equal(expectedText, VoiceCommandParser.TrimEdges(input));
    }

    [Theory]
    [InlineData("hello presenter", "hello", true, false)]
    [InlineData("hello new line presenter.", "hello\n", true, false)]
    [InlineData("hello press center", "hello", true, false)]
    [InlineData("hello press enter, uh", "hello", true, false)]
    [InlineData("hello press enter new paragraph", "hello\n\n", true, false)]
    [InlineData("press enter cancel", "", false, true)]
    [InlineData("uh cancel", "", false, true)]
    [InlineData("uh press enter", "", true, false)]
    // A longer correction or a snippet trigger claims the words.
    [InlineData("please do not cancel", "please do not cancel", false, false)]
    [InlineData("order cancel", "order cancel", false, false)]
    [InlineData("order cancel press enter", "order cancel", true, false)]
    [InlineData("presenter mode", "presenter mode", false, false)]
    public void ParseSpoken_ReadsTheEndingAsLaterStepsWill(string input, string expectedText, bool enter, bool cancel)
    {
        var result = VoiceCommandParser.ParseSpoken(
            input,
            recognizePressEnter: true,
            words => words.Replace("presenter", "press enter").Replace("press center", "press enter")
                .Replace("do not cancel", "keep"),
            words => words.Replace("uh", "").Trim(),
            (words, start) => words.EndsWith("order cancel") && start < words.Length
        );

        Assert.Equal(new VoiceCommandParseResult(expectedText, enter, cancel), result);
    }
}
