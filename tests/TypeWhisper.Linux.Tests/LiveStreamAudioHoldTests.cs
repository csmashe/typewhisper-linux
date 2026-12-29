using TypeWhisper.Linux.Services;
using Xunit;

namespace TypeWhisper.Linux.Tests;

public sealed class LiveStreamAudioHoldTests
{
    [Fact]
    public void ForwardTo_HandsOverHeldAudioFirstAndThenLaterAudio()
    {
        var hold = new LiveStreamAudioHold();
        var received = new List<float>();
        hold.Accept([1], 16000);
        hold.Accept([2], 16000);

        Assert.True(hold.ForwardTo((samples, _) => received.AddRange(samples)));
        hold.Accept([3], 16000);

        Assert.Equal([1, 2, 3], received);
    }

    [Fact]
    public void AudioBeyondTheLimit_DropsTheStreamInsteadOfItsFirstWords()
    {
        var hold = new LiveStreamAudioHold();
        var received = 0;
        for (var second = 0; second <= 15; second++)
        {
            hold.Accept(new float[16000], 16000);
        }

        Assert.False(hold.ForwardTo((_, _) => received++));
        hold.Accept([1], 16000);

        Assert.Equal(0, received);
    }
}
