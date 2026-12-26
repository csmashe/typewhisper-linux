using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace TypeWhisper.Cli.Output;

/// <summary>
///     Writes to an interactive terminal without control characters. History text, model
///     names and server messages are printed as they arrive, and escape sequences in them
///     could otherwise retitle the terminal, rewrite the screen or set the clipboard (OSC 52).
///     Tab, line feed and carriage return pass; C0, DEL and C1 become U+FFFD.
/// </summary>
internal sealed class TerminalWriter(TextWriter inner) : TextWriter
{
    private const char Replacement = '�';

    public override Encoding Encoding => inner.Encoding;

    public override IFormatProvider FormatProvider => inner.FormatProvider;

    [AllowNull]
    public override string NewLine
    {
        get => inner.NewLine;
        set => inner.NewLine = value;
    }

    /// <summary>
    ///     Wraps <paramref name="writer" /> only for a terminal, so redirected output stays
    ///     byte for byte.
    /// </summary>
    public static TextWriter ForConsole(TextWriter writer, bool redirected)
    {
        return redirected ? writer : new TerminalWriter(writer);
    }

    public static string Clean(string value)
    {
        var index = 0;
        while (index < value.Length && !IsControl(value[index]))
        {
            index++;
        }

        if (index == value.Length)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length);
        builder.Append(value, 0, index);
        for (; index < value.Length; index++)
        {
            builder.Append(IsControl(value[index]) ? Replacement : value[index]);
        }

        return builder.ToString();
    }

    private static bool IsControl(char value)
    {
        return value is < ' ' and not ('\t' or '\n' or '\r') or '\u007F' or >= '\u0080' and <= '\u009F';
    }

    public override void Write(char value)
    {
        inner.Write(IsControl(value) ? Replacement : value);
    }

    public override void Write(string? value)
    {
        if (value is not null)
        {
            inner.Write(Clean(value));
        }
    }

    public override void Write(char[] buffer, int index, int count)
    {
        Write(new string(buffer, index, count));
    }

    public override void WriteLine(string? value)
    {
        Write(value);
        inner.WriteLine();
    }

    public override void Flush()
    {
        inner.Flush();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Flush();
        }

        base.Dispose(disposing);
    }
}
