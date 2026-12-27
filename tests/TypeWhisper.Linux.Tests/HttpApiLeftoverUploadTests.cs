using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class HttpApiLeftoverUploadTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("typewhisper-upload-cleanup-").FullName;

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void RemovesOnlyThisUsersUploadsWrittenBeforeTheCutoff()
    {
        var cutoff = DateTime.UtcNow;
        var leftover = Write("typewhisper-api-0123.wav", cutoff.AddMinutes(-5));
        var inFlight = Write("typewhisper-api-4567.wav", cutoff.AddSeconds(1));
        var unrelated = Write("other-file.wav", cutoff.AddMinutes(-5));
        var target = Write("target.wav", cutoff.AddMinutes(-5));
        var link = Path.Join(_directory, "typewhisper-api-link.wav");
        File.CreateSymbolicLink(link, target);
        var directory = Directory.CreateDirectory(Path.Join(_directory, "typewhisper-api-dir")).FullName;

        var removed = HttpApiService.RemoveLeftoverUploads(_directory, cutoff);

        Assert.Equal(1, removed);
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(inFlight));
        Assert.True(File.Exists(unrelated));
        Assert.True(File.Exists(target));
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.True(Directory.Exists(directory));
    }

    [Fact]
    public void MissingDirectoryIsIgnored()
    {
        Assert.Equal(0, HttpApiService.RemoveLeftoverUploads(Path.Join(_directory, "missing"), DateTime.UtcNow));
    }

    private string Write(string name, DateTime lastWriteUtc)
    {
        var path = Path.Join(_directory, name);
        File.WriteAllBytes(path, [1]);
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
        return path;
    }
}
