using Avalonia.Platform.Storage;
using TypeWhisper.Linux.Services.Localization;

namespace TypeWhisper.Linux.Views;

internal static class ExportFilePicker
{
    /// <summary>
    ///     Shows the Save dialog for an export and asks before an existing file is replaced. Returns
    ///     <c>null</c> when the user cancels either one.
    /// </summary>
    /// <remarks>
    ///     The desktop's own question can't be relied on: portals check the name before Avalonia adds the
    ///     extension, and the GTK dialog used without a portal doesn't ask by default.
    /// </remarks>
    public static async Task<string?> PickExportPathAsync(this IStorageProvider storage, FilePickerSaveOptions options)
    {
        var file = await storage.SaveFilePickerAsync(options);
        var path = file?.TryGetLocalPath();
        if (path is null || !File.Exists(path))
        {
            return path;
        }

        var replace = await new MessageDialogWindow().ShowConfirmationAsync(
            options.Title ?? Loc.Instance["Common.Export"],
            Loc.Instance.GetString("Common.ReplaceFileConfirm", Path.GetFileName(path)),
            Loc.Instance["Common.Replace"]
        );
        return replace ? path : null;
    }
}
