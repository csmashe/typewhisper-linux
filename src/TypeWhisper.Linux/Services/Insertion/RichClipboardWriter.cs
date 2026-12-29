using System.Diagnostics;
using System.Reflection;
using System.Text;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace TypeWhisper.Linux.Services.Insertion;

/// <summary>One clipboard target and the exact bytes its owner served for it.</summary>
public sealed record ClipboardFormatData(string MimeType, byte[] Data);

/// <summary>How a rich clipboard restore ended.</summary>
internal enum RichClipboardRestoreResult
{
    Restored,

    /// <summary>A newer copy took the clipboard first, so there was nothing to restore over.</summary>
    Superseded,

    /// <summary>The clipboard's formats could not be listed, so the restore was not attempted.</summary>
    OwnershipUnknown,

    Failed,
}

/// <summary>
///     Puts a multi-format clipboard back through Avalonia's X11 clipboard, which (unlike
///     xclip, which serves a single target) answers TARGETS with every format at once.
/// </summary>
internal static class RichClipboardWriter
{
    private static readonly UTF8Encoding s_strictUtf8 = new(false, true);

    // A 16 MiB capture could hold over a million short paths. Bound the number
    // of storage items independently of the byte budget.
    private const int MaxFileCount = 65_536;

    public static async Task<RichClipboardRestoreResult> TrySetAsync(
        string? text, IReadOnlyList<ClipboardFormatData> formats, Func<Task<bool?>> stillOwnsClipboard)
    {
        if (Application.Current is null)
        {
            return RichClipboardRestoreResult.Failed;
        }

        try
        {
            var item = new DataTransferItem();
            if (text is not null)
            {
                item.SetText(text);
            }

            // A large list can take time to prepare. Build it off the UI thread.
            var hasFileList = formats.Any(format => format.MimeType == "text/uri-list");
            var transfer = hasFileList
                ? await Task.Run(() => CreateTransfer(item, formats)).ConfigureAwait(false)
                : CreateTransfer(item, formats);
            if (transfer.Formats.Count == 0)
            {
                return RichClipboardRestoreResult.Failed;
            }

            return await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (GetClipboard() is not { } clipboard)
                {
                    return RichClipboardRestoreResult.Failed;
                }

                // Recheck after dispatch so a copy made while the UI was busy wins.
                if (hasFileList)
                {
                    switch (await stillOwnsClipboard())
                    {
                        case false:
                            return RichClipboardRestoreResult.Superseded;
                        case null:
                            return RichClipboardRestoreResult.OwnershipUnknown;
                    }
                }

                await clipboard.SetDataAsync(transfer);
                return RichClipboardRestoreResult.Restored;
            });
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[TextInsertionService] rich clipboard restore failed: {ex.Message}");
            return RichClipboardRestoreResult.Failed;
        }
    }

    internal static DataTransfer CreateTransfer(DataTransferItem item, IReadOnlyList<ClipboardFormatData> formats)
    {
        var transfer = new DataTransfer();
        foreach (var format in formats)
        {
            // Avalonia X11 translates a text/uri-list request to DataFormat.File.
            // A byte format with that name would appear in TARGETS but serve nothing.
            if (format.MimeType == "text/uri-list")
            {
                foreach (var uri in ReadFileUris(format.Data))
                {
                    transfer.Add(DataTransferItem.CreateFile(ClipboardFile.Create(uri)));
                }
                continue;
            }

            item.Set(DataFormat.CreateBytesPlatformFormat(format.MimeType), format.Data);
        }

        if (item.Formats.Count > 0)
        {
            transfer.Add(item);
        }

        return transfer;
    }

    // Never offer a partial file list if one of the entries is malformed.
    private static List<Uri> ReadFileUris(byte[] data)
    {
        string list;
        try
        {
            list = s_strictUtf8.GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return [];
        }

        var uris = new List<Uri>();
        // X11 writes Path.AbsoluteUri with CRLF. Keep the owner's escapes intact.
        var options = new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true };
        using var reader = new StringReader(list);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (uris.Count == MaxFileCount || !line.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                || !ValidEscapes(line)
                || !Uri.TryCreate(line, options, out var uri) || !uri.IsFile)
            {
                return [];
            }

            uris.Add(uri);
        }

        return uris;
    }

    private static bool ValidEscapes(string line)
    {
        for (var i = 0; i < line.Length; i++)
        {
            if (line[i] == '%')
            {
                if (!Uri.IsHexEncoding(line, i))
                    return false;
                i += 2;
            }
            else if (char.IsControl(line[i]) || char.IsWhiteSpace(line[i]) || line[i] == '\\')
            {
                return false;
            }
        }

        return true;
    }

    // Avalonia 12's reference assembly prevents direct implementations of IStorageItem.
    // Its X11 serializer needs only Path. A proxy avoids resolving clipboard paths
    // through a storage provider, even for metadata or existence checks.
    private class ClipboardFile : DispatchProxy
    {
        private Uri _path = null!;

        public static IStorageItem Create(Uri path)
        {
            var item = Create<IStorageItem, ClipboardFile>();
            // ReSharper disable once SuspiciousTypeConversion.Global -- DispatchProxy generates the subclass implementing IStorageItem at runtime.
            ((ClipboardFile)item)._path = path;
            return item;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            "get_Path" => _path,
            nameof(IDisposable.Dispose) => null,
            _ => throw new NotSupportedException(),
        };
    }

    private static IClipboard? GetClipboard()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return null;
        }

        return desktop.MainWindow?.Clipboard
               ?? desktop.Windows.Select(window => window.Clipboard).FirstOrDefault(clipboard => clipboard is not null);
    }
}
