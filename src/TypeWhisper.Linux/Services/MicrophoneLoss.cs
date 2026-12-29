using System.Diagnostics;
using System.Globalization;

namespace TypeWhisper.Linux.Services;

/// <summary>The microphone a capture was using is gone.</summary>
/// <param name="SourceName">The lost source's sound-server name, when known.</param>
/// <param name="Replacement">Display name of the source the sound server records from instead, if any.</param>
public sealed record MicrophoneLoss(string? SourceName, string? Replacement);

internal sealed record CaptureSource(string Index, string Name, string Description, bool IsMonitor);

/// <summary>The sound server's sources, and the one this process records from (null when it has none).</summary>
internal sealed record CaptureSources(IReadOnlyList<CaptureSource> All, CaptureSource? Current);

internal interface ICaptureSourceProbe
{
    /// <summary>Null when the sound server could not be asked.</summary>
    Task<CaptureSources?> QueryAsync();

    IDisposable Subscribe(Action onChanged);
}

/// <summary>
///     Decides from one observation per second whether the microphone is gone. Silence never counts:
///     a muted or noise-gated microphone sends exact zeros too.
/// </summary>
internal sealed class MicrophoneLossDetector(MicrophoneLoss? resumedFrom = null)
{
    // Counted in checks rather than elapsed time, so a stalled process cannot reach them in one step.
    private const int DetachedChecks = 3;
    private const int UnconfirmedChecks = 10;

    private CaptureSource? _source;
    private string? _movedTo;
    private string? _replacement;
    private long _samples;
    private int _stalled;
    private int _attachChecks;
    private bool _stopped;
    private bool _missing;
    private bool _sourceLost;

    internal MicrophoneLoss? Loss { get; private set; }

    /// <summary>Whether the next check needs the sources even without a change event.</summary>
    internal bool NeedsSources =>
        (_source is null && _attachChecks < UnconfirmedChecks)
        || (_missing && !_sourceLost)
        || _movedTo is not null
        || (_stalled > 0 && Loss is null);

    internal void Observe(long capturedSamples, CaptureSources? sources)
    {
        if (sources is not null)
        {
            ObserveSources(sources);
        }

        // A slow Bluetooth start has no frames yet either, so before the first one only a resume can stall.
        var expectsFrames = capturedSamples > 0 || resumedFrom is not null;
        var attached = sources?.Current is not null;
        _stalled = expectsFrames && capturedSamples == _samples && !attached ? _stalled + 1 : 0;
        _samples = capturedSamples;
        _attachChecks++;

        // Missing frames alone are a suspicion: a busy computer causes them too. The sound server must
        // say that the stream lost its source, or stay without an answer for much longer.
        var limit = sources is not null && _source is not null ? DetachedChecks : UnconfirmedChecks;
        _stopped = _stalled > 0 && (_stopped || _stalled >= limit);

        var sourceName = _source?.Name ?? resumedFrom?.SourceName;
        Loss = _sourceLost ? new MicrophoneLoss(sourceName, _replacement)
            : _stopped ? new MicrophoneLoss(sourceName, null)
            : null;
    }

    private void ObserveSources(CaptureSources sources)
    {
        var current = sources.Current;
        if (_source is null)
        {
            // Resumed while the microphone is still away: the fallback monitor is not a microphone.
            if (current is { IsMonitor: true } && resumedFrom is not null && current.Name != resumedFrom.SourceName)
            {
                MarkMissing(current);
            }
            else if (current is not null)
            {
                Attach(current);
            }

            return;
        }

        if (current?.Name == _source.Name)
        {
            Attach(current);
        }
        else if (sources.All.All(source => source.Index != _source.Index))
        {
            _movedTo = null;
            MarkMissing(current);
        }
        else if (current is null || current.Index == _movedTo)
        {
            // Moved while the old source still exists: the user or a new default chose it.
            Attach(current ?? _source);
        }
        else
        {
            // Look again first: PulseAudio moves the stream just before it removes the source.
            _movedTo = current.Index;
        }
    }

    private void Attach(CaptureSource source)
    {
        _source = source;
        _movedTo = null;
        _missing = false;
        _sourceLost = false;
    }

    // The second look skips a source that is only being recreated, as on a profile switch.
    private void MarkMissing(CaptureSource? replacement)
    {
        _sourceLost |= _missing;
        _missing = true;
        _replacement = replacement?.Description;
    }
}

/// <summary>Watches one capture until it ends and reports when its microphone is lost or returns.</summary>
internal sealed class MicrophoneWatch : IDisposable
{
    private readonly CancellationTokenSource _ended = new();
    private readonly IDisposable? _subscription;
    private int _sourcesChanged;

    internal MicrophoneWatch(
        Func<long?> capturedSamples,
        ICaptureSourceProbe? probe,
        MicrophoneLoss? resumedFrom,
        Action<MicrophoneLoss?> onChanged,
        TimeSpan interval
    )
    {
        _subscription = probe?.Subscribe(() => Volatile.Write(ref _sourcesChanged, 1));
        _ = Task.Run(() =>
            RunAsync(capturedSamples, probe, new MicrophoneLossDetector(resumedFrom), onChanged, interval)
        );
    }

    public void Dispose()
    {
        _ended.Cancel();
        _subscription?.Dispose();
    }

    private async Task RunAsync(
        Func<long?> capturedSamples,
        ICaptureSourceProbe? probe,
        MicrophoneLossDetector detector,
        Action<MicrophoneLoss?> onChanged,
        TimeSpan interval
    )
    {
        try
        {
            // The first look comes at once, before a fallback could be taken for the original microphone.
            for (var delay = TimeSpan.Zero; ; delay = interval)
            {
                await Task.Delay(delay, _ended.Token).ConfigureAwait(false);
                CaptureSources? sources = null;
                if (probe is not null
                    && (Interlocked.Exchange(ref _sourcesChanged, 0) == 1 || detector.NeedsSources))
                {
                    sources = await probe.QueryAsync().ConfigureAwait(false);
                    if (sources is null)
                    {
                        Volatile.Write(ref _sourcesChanged, 1);
                    }
                }

                if (capturedSamples() is not { } samples)
                {
                    return;
                }

                var previous = detector.Loss;
                detector.Observe(samples, sources);
                if (detector.Loss == previous)
                {
                    continue;
                }

                Trace.WriteLine(
                    $"[MicrophoneWatch] {(detector.Loss is null ? "Microphone returned." : "Microphone lost.")}"
                );
                onChanged(detector.Loss);
            }
        }
        catch (OperationCanceledException)
        {
            // Disposed.
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[MicrophoneWatch] Stopped: {ex.Message}");
        }
        finally
        {
            _subscription?.Dispose();
        }
    }
}

/// <summary>
///     Finds this process's capture stream and its source through <c>pactl</c>, on PipeWire and
///     PulseAudio alike. Without <c>pactl</c> it has no answers, and only stopped audio is noticed.
/// </summary>
internal sealed class PactlCaptureSourceProbe(SystemCommandAvailabilityService commands, IProcessRunner runner)
    : ICaptureSourceProbe
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromMilliseconds(1500);
    private static readonly Dictionary<string, string> s_environment = new() { ["LC_ALL"] = "C" };

    public async Task<CaptureSources?> QueryAsync()
    {
        // Streams first: a stream already moved off a removed source must not be paired with an older source list.
        return await ListAsync("source-outputs").ConfigureAwait(false) is { } outputs
            && await ListAsync("sources").ConfigureAwait(false) is { } sources
            && await ListAsync("clients").ConfigureAwait(false) is { } clients
                ? Parse(outputs, sources, clients, Environment.ProcessId)
                : null;
    }

    public IDisposable Subscribe(Action onChanged)
    {
        var watcher = new PactlDefaultDeviceWatcher(
            commands,
            runner,
            IsRelevant,
            debounce: TimeSpan.FromMilliseconds(100),
            maxDelay: TimeSpan.FromMilliseconds(500)
        );
        watcher.Start(onChanged);
        return watcher;
    }

    internal static bool IsRelevant(string? line) =>
        line is not null
        && (line.StartsWith("Event 'new' on source #", StringComparison.Ordinal)
            || line.StartsWith("Event 'remove' on source #", StringComparison.Ordinal)
            || line.StartsWith("Event 'new' on source-output #", StringComparison.Ordinal)
            || line.StartsWith("Event 'change' on source-output #", StringComparison.Ordinal));

    internal static CaptureSources Parse(string outputs, string sources, string clients, int processId)
    {
        var all = Blocks(sources, "Source #")
            .Select(block => new CaptureSource(
                block.Index,
                Field(block.Lines, "\tName: ") ?? "",
                Field(block.Lines, "\tDescription: ") ?? "",
                Field(block.Lines, "\tMonitor of Sink: ") is not (null or "n/a")
            ))
            .ToArray();

        var processProperty =
            $"\t\tapplication.process.id = \"{processId.ToString(CultureInfo.InvariantCulture)}\"";
        // PipeWire lists the process on the stream's client, not on the stream.
        var ownClients = Blocks(clients, "Client #")
            .Where(block => block.Lines.Contains(processProperty))
            .Select(block => block.Index)
            .ToArray();
        var own = Blocks(outputs, "Source Output #")
            .Where(block => ownClients.Contains(Field(block.Lines, "\tClient: ")))
            .Select(block => Field(block.Lines, "\tSource: "))
            .ToArray();
        return new CaptureSources(
            all,
            own.Length == 1 ? all.FirstOrDefault(source => source.Index == own[0]) : null
        );
    }

    private static IEnumerable<(string Index, List<string> Lines)> Blocks(string output, string header)
    {
        string? index = null;
        List<string> lines = [];
        foreach (var line in output.Split('\n'))
        {
            if (!line.StartsWith(header, StringComparison.Ordinal))
            {
                lines.Add(line);
                continue;
            }

            if (index is not null)
            {
                yield return (index, lines);
            }

            index = line[header.Length..].Trim();
            lines = [];
        }

        if (index is not null)
        {
            yield return (index, lines);
        }
    }

    private static string? Field(List<string> lines, string prefix) =>
        lines.Find(line => line.StartsWith(prefix, StringComparison.Ordinal)) is { } match
            ? match[prefix.Length..].Trim()
            : null;

    private async Task<string?> ListAsync(string kind)
    {
        if (!commands.HasPactl)
        {
            return null;
        }

        var result = await runner
            .RunAsync("pactl", ["list", kind], environment: s_environment, timeout: s_timeout)
            .ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput : null;
    }
}
