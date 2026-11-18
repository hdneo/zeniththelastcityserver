using System.Numerics;
using ZenithClientMod;
using Xunit;

public sealed class VoiceSpatialAudioTests
{
    [Fact]
    public void HeadTurnReversesWhichEarHearsTheSpeaker()
    {
        var speaker = Vector3.UnitX;
        var right = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, speaker, 2, 25, 1);
        var turned = VoiceSpatialAudio.Calculate(Vector3.Zero, -Vector3.UnitX, speaker, 2, 25, 1);
        Assert.Equal(0, right.Left);
        Assert.Equal(1, right.Right);
        Assert.Equal(1, turned.Left);
        Assert.Equal(0, turned.Right);
    }

    [Fact]
    public void DistanceFadeUsesTheAreasConversationalAndAudibleDistances()
    {
        var close = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, new Vector3(0, 0, 2), 2, 25, 1);
        var halfway = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, new Vector3(0, 0, 13.5f), 2, 25, 1);
        var edge = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, new Vector3(0, 0, 25), 2, 25, 1);
        Assert.Equal(close.Left / 2, halfway.Left, 5);
        Assert.Equal(close.Right / 2, halfway.Right, 5);
        Assert.Equal(default, edge);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void UnusableAudibleDistanceProducesSilence(float audibleDistance)
    {
        var gain = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 2, audibleDistance, 1);
        Assert.Equal(default, gain);
    }

    [Fact]
    public void VoiceVolumeAdjustsBothEarsAndCanBoostAboveUnityGain()
    {
        var normal = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 2, 25, 1);
        var boosted = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 2, 25, 2);
        var muted = VoiceSpatialAudio.Calculate(Vector3.Zero, Vector3.UnitX, Vector3.UnitZ, 2, 25, 0);
        Assert.Equal(normal.Left * 2, boosted.Left);
        Assert.Equal(normal.Right * 2, boosted.Right);
        Assert.Equal(default, muted);
    }

    [Fact]
    public void EachMonoVoiceBecomesInterleavedStereoWithItsOwnPan()
    {
        var stream = new SpatialVoiceStream(() => new StereoGain(0, 1));
        var bytes = new byte[960];
        for (var frame = 0; frame < 480; frame++)
            BitConverter.TryWriteBytes(bytes.AsSpan(frame * 2, 2), (short)16384);
        stream.Push(bytes);
        var stereo = new float[960];
        Assert.Equal(stereo.Length, stream.Read(stereo, 0, stereo.Length));
        Assert.All(stereo.Where((_, index) => index % 2 == 0), value => Assert.Equal(0, value));
        Assert.Equal(.5f, stereo[^1], 5);
    }

    [Fact]
    public void ClearingAStreamDiscardsQueuedSpeech()
    {
        var stream = new SpatialVoiceStream(() => new StereoGain(1, 1));
        stream.Push(Enumerable.Repeat((byte)0x7f, 960).ToArray());
        stream.Clear();
        var stereo = new float[960];
        stream.Read(stereo, 0, stereo.Length);
        Assert.All(stereo, sample => Assert.Equal(0, sample));
    }
}
