using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;

namespace TypeWhisper.UiTests;

internal static class Snapshots
{
    // Without a reference held until Save returns, the finalizer can free the pixels while they are
    // encoded, which crashes the test process.
    public static void SaveSnapshot(this TopLevel window, string path, BitmapEncoderOptions options)
    {
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(path, options);
    }
}
