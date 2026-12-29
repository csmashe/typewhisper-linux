using TypeWhisper.Cli.Output;
using Xunit;

namespace TypeWhisper.Cli.Tests;

public sealed class TerminalWriterTests
{
    [Theory]
    [InlineData("\e]0;pwned\a", "�]0;pwned�")]
    [InlineData("\e]52;c;ZXZpbA==\e\\", "�]52;c;ZXZpbA==�\\")]
    [InlineData("a\u009b2Jb", "a�2Jb")]
    [InlineData("del\u007f", "del�")]
    [InlineData("nul\0bell\a", "nul�bell�")]
    public void Clean_replaces_terminal_control_characters(string input, string expected)
    {
        Assert.Equal(expected, TerminalWriter.Clean(input));
    }

    [Fact]
    public void Clean_keeps_tab_newlines_and_printable_unicode()
    {
        const string text = "col1\tcol2\r\nGrüße 👋  end\n";

        Assert.Same(text, TerminalWriter.Clean(text));
    }

    [Fact]
    public void Every_write_path_is_cleaned()
    {
        using var inner = new StringWriter();
        inner.NewLine = "\n";
        using var writer = new TerminalWriter(inner);

        writer.Write('\e');
        writer.Write("[2J");
        writer.Write("x\ey".ToCharArray(), 0, 3);
        writer.Write("x\u009by".AsSpan());
        writer.WriteLine("line\e");

        Assert.Equal("�[2Jx�yx�yline�\n", inner.ToString());
    }

    [Fact]
    public async Task Async_writes_through_the_console_are_cleaned()
    {
        var originalOut = Console.Out;
        await using var inner = new StringWriter();
        try
        {
            Console.SetOut(TerminalWriter.ForConsole(inner, redirected: false));
            await Console.Out.WriteAsync("id\e]0;x\a\n");
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.Equal("id�]0;x�\n", inner.ToString());
    }

    [Fact]
    public void Redirected_output_is_left_byte_for_byte()
    {
        using var inner = new StringWriter();

        var writer = TerminalWriter.ForConsole(inner, redirected: true);
        writer.Write("raw\e[0m");

        Assert.Same(inner, writer);
        Assert.Equal("raw\e[0m", inner.ToString());
    }
}
