using System.Numerics;
using NAudio.Wave;

namespace ZenithClientMod;

internal readonly record struct StereoGain(float Left, float Right);

internal static class VoiceSpatialAudio
{
    // Unity world coordinates are in metres. Keep voices conversational at close range,
    // fade smoothly to silence at the area's audible distance.
    public static StereoGain Calculate(Vector3 listener, Vector3 right, Vector3 speaker,
        float conversationalDistance, float audibleDistance, float volume)
    {
        if (!Finite(listener) || !Finite(right) || !Finite(speaker) || !float.IsFinite(volume) ||
            !float.IsFinite(conversationalDistance) || !float.IsFinite(audibleDistance) || audibleDistance <= 0)
            return default;
        var offset = speaker - listener;
        var distance = offset.Length();
        if (!float.IsFinite(distance) || distance >= audibleDistance || volume <= 0)
            return default;
        var near = Math.Clamp(conversationalDistance, 0, Math.Max(0, audibleDistance - .01f));
        var attenuation = distance <= near ? 1f : 1f - (distance - near) / (audibleDistance - near);
        var pan = distance < .001f || right.LengthSquared() < .001f
            ? 0 : Math.Clamp(Vector3.Dot(offset / distance, Vector3.Normalize(right)), -1, 1);
        var gain = Math.Max(volume, 0) * attenuation;
        return new(gain * MathF.Sqrt((1 - pan) / 2), gain * MathF.Sqrt((1 + pan) / 2));
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}

internal sealed class SpatialVoiceStream : ISampleProvider
{
    private readonly Func<StereoGain> _gain;
    private readonly object _sync = new();
    private readonly BufferedWaveProvider _pcm = new(new WaveFormat(48000, 16, 1))
    {
        BufferDuration = TimeSpan.FromMilliseconds(160),
        DiscardOnBufferOverflow = true,
        ReadFully = true,
    };
    private readonly ISampleProvider _mono;
    private float[] _samples = Array.Empty<float>();
    private StereoGain _previous;

    public SpatialVoiceStream(Func<StereoGain> gain)
    {
        _gain = gain;
        _mono = _pcm.ToSampleProvider();
    }

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public void Push(byte[] pcm)
    {
        lock (_sync) _pcm.AddSamples(pcm, 0, pcm.Length);
    }

    public void Clear()
    {
        lock (_sync) _pcm.ClearBuffer();
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var frames = count / 2;
        if (_samples.Length < frames) _samples = new float[frames];
        lock (_sync) _mono.Read(_samples, 0, frames);
        var target = _gain();
        // Interpolate across the audio block to avoid clicks when the listener turns.
        for (var frame = 0; frame < frames; frame++)
        {
            var blend = (frame + 1f) / frames;
            buffer[offset + frame * 2] = _samples[frame] * (_previous.Left + (target.Left - _previous.Left) * blend);
            buffer[offset + frame * 2 + 1] = _samples[frame] * (_previous.Right + (target.Right - _previous.Right) * blend);
        }
        _previous = target;
        return frames * 2;
    }
}
