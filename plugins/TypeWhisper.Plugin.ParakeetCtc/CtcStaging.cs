namespace TypeWhisper.Plugin.ParakeetCtc;

// Only used under .ctc-assets.lock. Downloads survive a broken connection, but the
// expanded tar and model are always rebuilt from verified bytes.
internal static class CtcStaging
{
    private const string Marker = ".typewhisper-ctc";
    private const string TemporaryPrefix = ".ctc-staging-";
    private const string StageName = TemporaryPrefix + "current";

    internal static string Prepare(string parent)
    {
        var stage = new DirectoryInfo(Path.Join(parent, StageName));
        if (stage is { Exists: false, LinkTarget: null })
        {
            // A crash must never leave the reusable path without its ownership marker.
            var pending = Directory.CreateDirectory(TemporaryPath(parent));
            File.Open(Path.Join(pending.FullName, Marker), FileMode.CreateNew, FileAccess.Write).Dispose();
            Directory.Move(pending.FullName, stage.FullName);
        }
        else if (!Clean(stage, keepDownloads: true))
        {
            throw new IOException("The dictionary boosting staging folder contains unrecognized files or links.");
        }

        return stage.FullName;
    }

    private static string TemporaryPath(string parent) =>
        Path.Join(parent, TemporaryPrefix + Guid.NewGuid().ToString("N"));

    internal static void CleanAbandoned(string parent, string destination, bool installed)
    {
        DirectoryInfo[] stages;
        try
        {
            stages = new DirectoryInfo(parent).GetDirectories(".ctc-staging*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var stage in stages)
        {
            if (stage.FullName == destination)
                continue;
            try
            {
                if (installed && stage.Name == StageName)
                    Clean(stage, keepDownloads: false);
                else if (stage.Name.Length == TemporaryPrefix.Length + 32
                         && stage.Name.StartsWith(TemporaryPrefix, StringComparison.Ordinal)
                         && Guid.TryParseExact(stage.Name.AsSpan(TemporaryPrefix.Length), "N", out _))
                    Clean(stage, keepDownloads: false, temporary: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // One read-only leftover must not block cleanup of the others.
            }
        }
    }

    internal static void Finish(string path, bool keepDownloads)
    {
        try
        {
            Clean(new DirectoryInfo(path), keepDownloads);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Do not mask the setup result. The next activation retries cleanup.
        }
    }

    private static bool Clean(DirectoryInfo stage, bool keepDownloads, bool temporary = false)
    {
        if (stage.LinkTarget is not null || !stage.Exists)
            return false;

        // Old random stages have no marker. Require the installer's archive and
        // exact two-level layout. Refuse the whole tree before touching any file.
        var entries = stage.GetFileSystemInfos();
        var model = entries.OfType<DirectoryInfo>().FirstOrDefault(entry => entry.Name == "model");
        if (entries.Any(entry => entry.LinkTarget is not null || entry != model
                && (entry is not FileInfo || entry.Name is not (Marker or "model.archive" or "model.archive.partial"
                    or "model.archive.tar" or "tokenizer.json" or "tokenizer.json.partial"))))
            return false;

        // A temporary directory containing only the marker was interrupted during a rename.
        var marked = entries.Any(entry => entry is FileInfo { Name: Marker, Length: 0 });
        if (temporary && !(marked && entries.Length == 1))
        {
            // Only the archive and its tar were siblings of the model directory.
            // After publication both are present but the model has moved away.
            if (entries.Any(entry => entry.Name is Marker or "tokenizer.json" or "tokenizer.json.partial")
                || !entries.Any(entry => entry.Name is "model.archive" or "model.archive.partial")
                || (model is null && entries.All(entry => entry.Name != "model.archive.tar")))
                return false;
        }
        else if (!marked)
            return false;

        var extracted = model?.GetFileSystemInfos() ?? [];
        if (extracted.Any(entry => entry is not FileInfo || entry.LinkTarget is not null
                || entry.Name is not ("model.int8.onnx" or "tokens.txt" or "tokenizer.json"
                    or "tokenizer.json.partial" or "verified-assets.json")))
            return false;

        foreach (var file in extracted)
            file.Delete();
        model?.Delete();
        foreach (var file in entries.OfType<FileInfo>())
        {
            if (file.Name != Marker && (!keepDownloads || file.Name == "model.archive.tar"))
                file.Delete();
        }
        if (keepDownloads)
            return true;

        if (!temporary)
            stage.MoveTo(TemporaryPath(stage.Parent!.FullName));
        if (marked)
            File.Delete(Path.Join(stage.FullName, Marker));
        stage.Delete();
        return true;
    }
}
