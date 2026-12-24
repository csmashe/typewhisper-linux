namespace TypeWhisper.Linux.Services;

/// <summary>
///     Keeps the first live audio of a dictation in memory until it is known which model may have it.
/// </summary>
internal sealed class LiveStreamAudioHold
{
    // Matching ends after about 5 s; a hold that outlives this has no stream to go to.
    private const double MaxSeconds = 15;

    private readonly Queue<(float[] Samples, int SampleRate)> _frames = new();
    private readonly Lock _lock = new();
    private bool _dropped;
    private Action<float[], int>? _receiver;
    private double _seconds;

    /// <summary>Called from the audio thread, one frame at a time.</summary>
    public void Accept(float[] samples, int sampleRate)
    {
        Action<float[], int>? receiver;
        lock (_lock)
        {
            if (_dropped)
            {
                return;
            }

            receiver = _receiver;
            if (receiver is null)
            {
                _frames.Enqueue((samples, sampleRate));
                _seconds += samples.Length / (double)Math.Max(1, sampleRate);
                if (_seconds > MaxSeconds)
                {
                    DropLocked();
                }

                return;
            }
        }

        receiver(samples, sampleRate);
    }

    /// <summary>
    ///     Hands over the held frames in order, then every later one directly. Returns false when the
    ///     audio was already dropped.
    /// </summary>
    public bool ForwardTo(Action<float[], int> receiver)
    {
        while (true)
        {
            (float[] Samples, int SampleRate) frame;
            lock (_lock)
            {
                if (_dropped)
                {
                    return false;
                }

                if (!_frames.TryDequeue(out frame))
                {
                    _receiver = receiver;
                    return true;
                }
            }

            // Outside the lock, so the audio thread never waits for the whole backlog.
            receiver(frame.Samples, frame.SampleRate);
        }
    }

    public void Drop()
    {
        lock (_lock)
        {
            DropLocked();
        }
    }

    private void DropLocked()
    {
        _dropped = true;
        _receiver = null;
        _frames.Clear();
    }
}
