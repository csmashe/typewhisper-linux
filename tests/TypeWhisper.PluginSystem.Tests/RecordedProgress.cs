namespace TypeWhisper.PluginSystem.Tests;

/// <summary>Collects progress that arrives on other threads.</summary>
internal sealed class RecordedProgress : IProgress<double>
{
    private readonly List<double> _values = [];

    public void Report(double value)
    {
        lock (_values)
            _values.Add(Math.Round(value, 3));
    }

    /// <summary>The first <paramref name="count" /> reports in ascending order.</summary>
    public async Task<double[]> WaitForAsync(int count)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            lock (_values)
            {
                if (_values.Count >= count)
                    return [.. _values.Take(count).Order()];
            }

            await Task.Delay(10);
        }

        throw new TimeoutException($"Fewer than {count} progress reports arrived.");
    }
}
