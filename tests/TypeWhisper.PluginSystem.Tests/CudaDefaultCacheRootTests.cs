using TypeWhisper.Plugins.Shared.Cuda;

namespace TypeWhisper.PluginSystem.Tests;

/// <summary>
///     Env vars are mutated in place, safe only because the assembly disables test
///     parallelization.
/// </summary>
public sealed class CudaDefaultCacheRootTests : IDisposable
{
    private readonly string? _originalDataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", _originalDataHome);
    }

    [Fact]
    public void DataHomeThatDoesNotExistYetIsStillUsed()
    {
        var dataHome = Path.Join(Path.GetTempPath(), "tw-missing-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);

        Assert.Equal(
            Path.Join(dataHome, "TypeWhisper", "Runtimes", "cuda"),
            CudaRuntimeProvisioner.DefaultCacheRoot()
        );
    }
}
