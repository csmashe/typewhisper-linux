using TypeWhisper.Linux.Services.ActiveWindow;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class AtSpiTextEditTests
{
    [Theory]
    [InlineData("insert", true)]
    [InlineData("delete", false)]
    [InlineData("delete:system", false)]
    public void ToTextEdit_ReadsInsertionsAndDeletions(string detail, bool isInsertion)
    {
        Assert.Equal(
            new AtSpiTextEdit(isInsertion, 3, "word"),
            AtSpiEventClient.ToTextEdit(detail, 3, "word")
        );
    }

    [Theory]
    [InlineData("", 0, "word")]
    [InlineData("insert", -1, "word")]
    [InlineData("insert", 0, "")]
    [InlineData("insert", 0, null)]
    public void ToTextEdit_WithoutUsableText_ReturnsNull(string detail, int offset, string? text)
    {
        Assert.Null(AtSpiEventClient.ToTextEdit(detail, offset, text));
    }
}
