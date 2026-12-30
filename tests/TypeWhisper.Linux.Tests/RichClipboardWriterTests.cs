using System.Text;
using Avalonia.Input;
using TypeWhisper.Linux.Services.Insertion;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class RichClipboardWriterTests
{
    [Theory]
    [InlineData("file:///missing/a%20b.txt\r\n")]
    [InlineData("file:///missing/%7E%41%2F.txt\r\n")]
    [InlineData("file:///missing/a%20b.txt\r\nfile:///missing/%E6%96%87%23%25.txt\r\n")]
    public void CopiedFilesServeTheOriginalUrisAlongsideTextAndOtherTargets(string list)
    {
        var original = Encoding.UTF8.GetBytes(list);
        var gnome = Encoding.UTF8.GetBytes("copy\n" + list);
        using var transfer = RichClipboardWriter.CreateTransfer(DataTransferItem.CreateText("copied files"),
        [
            new ClipboardFormatData("text/uri-list", original),
            new ClipboardFormatData("x-special/gnome-copied-files", gnome),
        ]);

        // Avalonia X11 requests DataFormat.File for text/uri-list and writes each AbsoluteUri with CRLF.
        var files = transfer.TryGetFiles();
        Assert.NotNull(files);
        var served = string.Concat(files.Select(file => file.Path.AbsoluteUri + "\r\n"));
        Assert.Equal(original, Encoding.UTF8.GetBytes(served));
        Assert.Equal("copied files", transfer.TryGetText());
        Assert.Equal(gnome, transfer.TryGetValue(DataFormat.CreateBytesPlatformFormat("x-special/gnome-copied-files")));
        Assert.DoesNotContain(DataFormat.CreateBytesPlatformFormat("text/uri-list"), transfer.Formats);
    }

    [Fact]
    public void UriListAloneSupportsCommentsAndLfWithoutAddingText()
    {
        using var transfer = RichClipboardWriter.CreateTransfer(new DataTransferItem(),
            [new ClipboardFormatData("text/uri-list", "# comment\n\nfile:///missing/folder/\nfile:///missing/file"u8.ToArray())]);

        var files = transfer.TryGetFiles();
        Assert.NotNull(files);
        Assert.Equal(["file:///missing/folder/", "file:///missing/file"], files.Select(file => file.Path.AbsoluteUri));
        Assert.Null(transfer.TryGetText());
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("/absolute/path")]
    [InlineData("file:///bad%escape")]
    [InlineData("file:///raw space")]
    [InlineData("https://example.org/")]
    public void InvalidFileListKeepsTheOtherFormatsWithoutOfferingAPartialList(string invalid)
    {
        var bytes = Encoding.UTF8.GetBytes($"file:///missing/one\r\n{invalid}\r\n");
        using var transfer = RichClipboardWriter.CreateTransfer(DataTransferItem.CreateText("original"),
            [
                new ClipboardFormatData("text/uri-list", bytes),
                new ClipboardFormatData("text/html", "<b>original</b>"u8.ToArray()),
            ]);

        Assert.Null(transfer.TryGetFiles());
        Assert.Equal("original", transfer.TryGetText());
        Assert.Equal("<b>original</b>"u8.ToArray(), transfer.TryGetValue(DataFormat.CreateBytesPlatformFormat("text/html")));
    }

    [Fact]
    public void InvalidUtf8DoesNotInventAFileName()
    {
        using var transfer = RichClipboardWriter.CreateTransfer(new DataTransferItem(),
            [new ClipboardFormatData("text/uri-list", [.. "file:///missing/"u8, 0xff])]);
        Assert.Empty(transfer.Formats);
    }

    [Fact]
    public void ExcessiveFileCountDoesNotPublishATruncatedList()
    {
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("file:///missing\r\n", 65_537)));
        using var transfer = RichClipboardWriter.CreateTransfer(new DataTransferItem(), [new ClipboardFormatData("text/uri-list", bytes)]);
        Assert.Empty(transfer.Formats);
    }
}
