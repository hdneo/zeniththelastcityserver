using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ZenithClientMod;

internal sealed class VoiceAudio : IAsyncDisposable
{
    private readonly VoiceDevices _devices;
    private readonly Action<byte[]> _captured;
    private readonly GameVoiceControls _controls;
    private readonly Action<string> _status;
    private readonly MixingSampleProvider _mixer = new(WaveFormat.CreateIeeeFloatWaveFormat(48000, 2)) { ReadFully = true };
    private readonly object _streamsLock = new();
    private readonly List<SpatialVoiceStream> _streams = new();
    private readonly CancellationTokenSource _ending = new();
    private readonly Task _deviceLoop;
    private WasapiCapture? _capture;
    private WasapiOut? _output;
    private MMDevice? _inputDevice;
    private MMDevice? _outputDevice;
    private string? _inputId;
    private string? _outputId;
    private volatile bool _inputFailed;
    private volatile bool _outputFailed;

    public VoiceAudio(VoiceDevices devices, GameVoiceControls controls, Action<byte[]> captured, Action<string> status)
    {
        _devices = devices;
        _controls = controls;
        _captured = captured;
        _status = status;
        _controls.Changed += ControlsChanged;
        _deviceLoop = Task.Run(() => DevicesAsync(_ending.Token));
    }

    public SpatialVoiceStream AddSpeaker(Func<StereoGain> gain)
    {
        var stream = new SpatialVoiceStream(gain);
        lock (_streamsLock)
        {
            _streams.Add(stream);
            _mixer.AddMixerInput(stream);
        }
        return stream;
    }

    public void RemoveSpeaker(SpatialVoiceStream stream)
    {
        lock (_streamsLock)
        {
            _mixer.RemoveMixerInput(stream);
            _streams.Remove(stream);
        }
    }

    public void Clear()
    {
        lock (_streamsLock)
            foreach (var stream in _streams) stream.Clear();
    }

    private void ControlsChanged()
    {
        if (!_controls.CanHear) Clear();
    }

    private async Task DevicesAsync(CancellationToken stopping)
    {
        var lastEnumeration = 0L;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                if (Environment.TickCount64 - lastEnumeration > 2000)
                {
                    try { _devices.Refresh(); }
                    catch (Exception ex) { _status($"Could not enumerate voice devices ({ex.GetType().Name})."); }
                    lastEnumeration = Environment.TickCount64;
                }
                var devices = _devices.Snapshot;
                if (_inputId != devices.InputId || _capture is null || _inputFailed)
                {
                    try { OpenInput(devices.InputId); }
                    catch (Exception ex)
                    {
                        CloseInput();
                        _inputFailed = true;
                        _status($"Could not open the selected microphone ({ex.GetType().Name}). Retrying.");
                    }
                }
                if (_outputId != devices.OutputId || _output is null || _outputFailed)
                {
                    try { OpenOutput(devices.OutputId); }
                    catch (Exception ex)
                    {
                        CloseOutput();
                        _outputFailed = true;
                        _status($"Could not open the selected voice output ({ex.GetType().Name}). Retrying.");
                    }
                }
                await Task.Delay(_inputFailed || _outputFailed ? 2000 : 250, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            CloseInput();
            CloseOutput();
        }
    }

    private void OpenInput(string? id)
    {
        CloseInput();
        if (id is null) return;
        using var enumerator = new MMDeviceEnumerator();
        _inputDevice = enumerator.GetDevice(id);
        _capture = new WasapiCapture(_inputDevice, true, 20) { WaveFormat = new WaveFormat(48000, 16, 1) };
        _capture.DataAvailable += Capture;
        _capture.RecordingStopped += InputStopped;
        _inputFailed = false;
        _capture.StartRecording();
        _inputId = id;
        _status("Voice microphone ready.");
    }

    private void OpenOutput(string? id)
    {
        CloseOutput();
        if (id is null) return;
        using var enumerator = new MMDeviceEnumerator();
        _outputDevice = enumerator.GetDevice(id);
        _output = new WasapiOut(_outputDevice, AudioClientShareMode.Shared, true, 80);
        _output.Init(new SampleToWaveProvider(new LimitedVoiceMix(_mixer, _controls)));
        _output.PlaybackStopped += OutputStopped;
        _outputFailed = false;
        Clear();
        _output.Play();
        _outputId = id;
        _status("Positional voice output ready.");
    }

    private void Capture(object? sender, WaveInEventArgs args)
    {
        if (args.BytesRecorded > 0 && !_ending.IsCancellationRequested)
            _captured(args.Buffer.AsSpan(0, args.BytesRecorded).ToArray());
    }

    private void InputStopped(object? sender, StoppedEventArgs args) => _inputFailed = true;
    private void OutputStopped(object? sender, StoppedEventArgs args) => _outputFailed = true;

    private void CloseInput()
    {
        if (_capture is not null)
        {
            _capture.RecordingStopped -= InputStopped;
            _capture.DataAvailable -= Capture;
            _capture.Dispose();
            _capture = null;
        }
        _inputDevice?.Dispose();
        _inputDevice = null;
        _inputId = null;
    }

    private void CloseOutput()
    {
        if (_output is not null)
        {
            _output.PlaybackStopped -= OutputStopped;
            _output.Dispose();
            _output = null;
        }
        _outputDevice?.Dispose();
        _outputDevice = null;
        _outputId = null;
    }

    public async ValueTask DisposeAsync()
    {
        _controls.Changed -= ControlsChanged;
        _ending.Cancel();
        try { await _deviceLoop.ConfigureAwait(false); }
        finally { _ending.Dispose(); }
    }

    private sealed class LimitedVoiceMix(ISampleProvider source, GameVoiceControls controls) : ISampleProvider
    {
        public WaveFormat WaveFormat => source.WaveFormat;

        public int Read(float[] buffer, int offset, int count)
        {
            var samples = source.Read(buffer, offset, count);
            if (!controls.CanHear) Array.Clear(buffer, offset, samples);
            else
                for (var i = offset; i < offset + samples; i++)
                    buffer[i] = Math.Clamp(buffer[i], -1, 1);
            return samples;
        }
    }
}
