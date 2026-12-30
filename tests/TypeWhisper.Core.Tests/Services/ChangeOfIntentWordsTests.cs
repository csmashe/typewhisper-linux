using TypeWhisper.Core.Services;

namespace TypeWhisper.Core.Tests.Services;

public class ChangeOfIntentWordsTests
{
    [Theory]
    [InlineData("15", "16")]
    [InlineData("15", "15th")]
    [InlineData("15th", "16th")]
    [InlineData("21st", "22nd")]
    [InlineData("GPT4", "GPT5")]
    [InlineData("million", "billion")]
    [InlineData("either", "neither")]
    [InlineData("fourteenth", "fifteenth")]
    [InlineData("июню", "июлю")]
    [InlineData("июнем", "июлем")]
    [InlineData("семьсот", "восемьсот")]
    [InlineData("won", "1")]
    [InlineData("fifteen", "sixteen")]
    [InlineData("twenty-one", "twenty-two")]
    [InlineData("sechzehn", "siebzehn")]
    [InlineData("quince", "quinto")]
    [InlineData("Monday", "Sunday")]
    [InlineData("Monday", "Sunda")]
    [InlineData("Juni", "Juli")]
    [InlineData("martes", "marzo")]
    [InlineData("среду", "среда")]
    [InlineData("Now", "not")]
    [InlineData("nicht", "nichts")]
    public void NumbersDatesAndEverydayWords_AreChangesOfIntent(string original, string replacement)
    {
        Assert.True(ChangeOfIntentWords.IsChangeOfIntent(original, replacement));
    }

    [Theory]
    [InlineData("kubernets", "Kubernetes")]
    [InlineData("postgress", "Postgres")]
    [InlineData("bare", "bear")]
    [InlineData("gpt4o", "GPT-4o")]
    [InlineData("GPT-40", "GPT-4o")]
    [InlineData("Quen", "Qwen3")]
    [InlineData("teh", "the")]
    public void RecognitionFixes_AreNotChangesOfIntent(string original, string replacement)
    {
        Assert.False(ChangeOfIntentWords.IsChangeOfIntent(original, replacement));
    }
}
