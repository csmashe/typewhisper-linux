using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Dialogs;
using Avalonia.Headless;
using TypeWhisper.Linux;

namespace TypeWhisper.UiTests;

/// <summary>
///     The production <see cref="App" /> styles and theme, without its desktop bootstrap
///     (tray, hotkeys, plugins, main window). Tests build their own service graph.
/// </summary>
public sealed class UiTestApp : App
{
#pragma warning disable CA1416 // Linux-only test project.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<UiTestApp>()
            .UseSkia()
            .UseHarfBuzz()
            .WithInterFont()
            .UseManagedSystemDialogs()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
#pragma warning restore CA1416

    public override void RegisterServices()
    {
        // Lets a test name its window as the main window that owns confirmation dialogs.
        ApplicationLifetime = new ClassicDesktopStyleApplicationLifetime();
        base.RegisterServices();
    }

    public override void OnFrameworkInitializationCompleted()
    {
    }

    // Message dialogs need a modal owner. Reuse the headless session's lifetime
    // so clearing the main window does not discard the lifetime itself.
    internal static void SetMainWindow(Window? window) =>
        ((IClassicDesktopStyleApplicationLifetime)Current!.ApplicationLifetime!).MainWindow = window;
}
