using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using LiveKit.Rtc;
using AudioFrame = LiveKit.Rtc.AudioFrame;
using DisconnectReason = LiveKit.Proto.DisconnectReason;
using TrackSource = LiveKit.Proto.TrackSource;

namespace ZenithClientMod;

internal sealed class VoiceClient : IAsyncDisposable
{
    private const int SampleRate = 48000;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Uri _apiOrigin;
    private readonly string? _session;
    private readonly GameVoiceControls _controls;
    private readonly Action<string> _status;
    private readonly Action<string> _log;
    private readonly VoiceDevices _devices;
    private readonly GameVoicePanel _panel;
    private readonly VoiceScene _scene;
    private Task? _loop;

    public VoiceClient(Uri apiOrigin, string? session, GameVoiceControls controls, VoiceDevices devices,
        GameVoicePanel panel, VoiceScene scene, Action<string> status, Action<string> log)
    {
        _apiOrigin = apiOrigin;
        _session = session;
        _controls = controls;
        _status = status;
        _log = log;
        _devices = devices;
        _panel = panel;
        _scene = scene;
    }

    public void Start()
    {
        Uri? proxy = null;
        if (_session is null && (!Uri.TryCreate(Environment.GetEnvironmentVariable("HTTPS_PROXY"), UriKind.Absolute, out proxy) ||
            proxy.Scheme != "http" || !proxy.IsLoopback))
            throw new InvalidOperationException("Community voice requires the authenticated launcher tunnel.");
        NativeLibrary.SetDllImportResolver(typeof(Room).Assembly, (name, _, _) =>
            name == "livekit_ffi"
                ? NativeLibrary.Load(Path.Combine(Path.GetDirectoryName(typeof(VoiceClient).Assembly.Location)!, "livekit_ffi.dll"))
                : IntPtr.Zero);
        _loop = RunAsync(proxy, _stopping.Token);
    }

    public void Stop() => _stopping.Cancel();

    private async Task RunAsync(Uri? proxy, CancellationToken stopping)
    {
        using var http = new HttpClient(new HttpClientHandler { Proxy = proxy is null ? null : new WebProxy(proxy), AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(5),
        };
        var tokenUrl = new Uri(_apiOrigin, "/api/voice/token");
        VoiceRoom? active = null;
        string? previousRoom = null;
        _status("Community voice waiting for the game world.");
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    var grant = await RequestGrantAsync(http, tokenUrl, stopping).ConfigureAwait(false);
                    if (_controls.LoggedOut) previousRoom = null;

                    if (active is not null && (grant is null || !active.Matches(grant)))
                    {
                        await active.DisposeAsync().ConfigureAwait(false);
                        active = null;
                    }

                    if (grant is not null)
                    {
                        if (!Uri.TryCreate(grant.Url, UriKind.Absolute, out var url) || url.Scheme != "wss" ||
                            string.IsNullOrEmpty(grant.Token) || string.IsNullOrEmpty(grant.Room) || string.IsNullOrEmpty(grant.Identity))
                            throw new InvalidOperationException("Invalid voice grant.");
                        if (active is null)
                        {
                            if (previousRoom is not null && previousRoom != grant.Room)
                                _controls.AnnounceRoomChange();
                            _status(previousRoom is null ? "Connecting community voice…" : "Reconnecting community voice…");
                            var next = new VoiceRoom(grant, _controls, _devices, _panel, _scene, _status);
                            try { await next.ConnectAsync(stopping).ConfigureAwait(false); }
                            catch
                            {
                                await next.DisposeAsync().ConfigureAwait(false);
                                throw;
                            }
                            active = next;
                            _log(previousRoom is not null && previousRoom != grant.Room
                                ? $"LiveKit room switched from {previousRoom} to {grant.Room}."
                                : $"LiveKit room joined: {grant.Room}.");
                            previousRoom = grant.Room;
                        }
                        active.UpdateGrant(grant);
                    }
                }
                catch (Exception ex) when (!stopping.IsCancellationRequested)
                {
                    if (active is not null) await active.DisposeAsync().ConfigureAwait(false);
                    active = null;
                    var cause = ex is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" : ex.GetType().Name;
                    _status($"Community voice unavailable ({cause}). Retrying.");
                    await _controls.WaitForWorldChangeAsync(TimeSpan.FromSeconds(5), stopping).ConfigureAwait(false);
                }

                await _controls.WaitForWorldChangeAsync(TimeSpan.FromSeconds(2), stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally
        {
            if (active is not null) await active.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<Grant?> RequestGrantAsync(HttpClient http, Uri tokenUrl, CancellationToken stopping)
    {
        if (_controls.LoggedOut) return null;
        using var request = new HttpRequestMessage(HttpMethod.Post, tokenUrl);
        if (_session is not null) request.Headers.Add(ApiRedirect.SessionHeader, _session);
        using var response = await http.SendAsync(request, stopping).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Conflict || _controls.LoggedOut) return null;
        return await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Grant>(cancellationToken: stopping)
            .ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        try { if (_loop is not null) await _loop.ConfigureAwait(false); }
        finally { _stopping.Dispose(); }
    }

    private sealed record Grant(
        [property: JsonPropertyName("server_url")] string Url,
        [property: JsonPropertyName("participant_token")] string Token,
        [property: JsonPropertyName("room")] string Room,
        [property: JsonPropertyName("identity")] string Identity,
        [property: JsonPropertyName("peers")] VoicePeer[]? Peers,
        [property: JsonPropertyName("muted_identities")] string[] MutedIdentities);

    private sealed record VoicePeer(
        [property: JsonPropertyName("identity")] string Identity,
        [property: JsonPropertyName("playfab_id")] string PlayFabId);

    private sealed class VoiceRoom : IAsyncDisposable
    {
        private readonly Grant _grant;
        private readonly GameVoiceControls _controls;
        private readonly Action<string> _status;
        private readonly VoiceAudio _audio;
        private readonly GameVoicePanel _panel;
        private readonly VoiceScene _scene;
        private readonly Room _room = new();
        private readonly CancellationTokenSource _ending = new();
        private readonly CancellationToken _ended;
        private readonly Channel<(AudioFrame Frame, int State)> _microphone = Channel.CreateBounded<(AudioFrame, int)>(
            new BoundedChannelOptions(4) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
        private readonly object _audioLock = new();
        private readonly List<Task> _playback = new();
        private AudioSource? _source;
        private LocalAudioTrack? _track;
        private Task? _sending;
        private volatile HashSet<string> _muted;
        private IReadOnlyDictionary<string, string> _accounts = new Dictionary<string, string>();

        public VoiceRoom(Grant grant, GameVoiceControls controls, VoiceDevices devices,
            GameVoicePanel panel, VoiceScene scene, Action<string> status)
        {
            _grant = grant;
            _controls = controls;
            _status = status;
            _panel = panel;
            _scene = scene;
            _ended = _ending.Token;
            _controls.Changed += ApplyMuteState;
            _muted = new HashSet<string>(grant.MutedIdentities ?? Array.Empty<string>(), StringComparer.Ordinal);
            _audio = new VoiceAudio(devices, controls, Capture, status);
            UpdateGrant(grant);
        }

        public bool Matches(Grant grant) =>
            _room.IsConnected && !_ended.IsCancellationRequested && grant.Room == _grant.Room &&
            grant.Identity == _grant.Identity && grant.Url == _grant.Url;

        public void UpdateGrant(Grant grant)
        {
            var excluded = new HashSet<string>(grant.MutedIdentities ?? Array.Empty<string>(), StringComparer.Ordinal);
            var changed = !_muted.SetEquals(excluded);
            _muted = excluded;
            var accounts = (grant.Peers ?? Array.Empty<VoicePeer>()).GroupBy(peer => peer.Identity, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last().PlayFabId, StringComparer.Ordinal);
            Volatile.Write(ref _accounts, accounts);
            if (changed) _audio.Clear();
            ApplyMuteState();
        }

        public async Task ConnectAsync(CancellationToken stopping)
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(stopping, _ended);
            connect.CancelAfter(TimeSpan.FromSeconds(10));
            _room.TrackSubscribed += (_, args) =>
            {
                if (args.Track is not RemoteAudioTrack track) return;
                lock (_audioLock)
                {
                    if (_ended.IsCancellationRequested) return;
                    _playback.RemoveAll(task => task.IsCompleted);
                    _playback.Add(PlayAsync(track, args.Participant.Identity));
                }
            };
            _room.Disconnected += Disconnected;
            await _room.ConnectAsync(_grant.Url, _grant.Token, cancellationToken: connect.Token).ConfigureAwait(false);

            lock (_audioLock)
                _source = new AudioSource(SampleRate, 1, queueSizeMs: 80);
            _track = LocalAudioTrack.Create("microphone", _source);
            await _room.LocalParticipant!.PublishTrackAsync(_track,
                new TrackPublishOptions { Source = TrackSource.SourceMicrophone }, connect.Token).ConfigureAwait(false);
            _status("Community positional voice connected.");
            _sending = SendAsync(_source);
        }

        private void Disconnected(object? sender, DisconnectReason reason) => _ending.Cancel();

        private void Capture(byte[] pcm)
        {
            var state = _controls.Snapshot;
            if (pcm.Length > 0 && !_ended.IsCancellationRequested && !_controls.LoggedOut && GameVoiceControls.CanTalk(state))
            {
                _microphone.Writer.TryWrite((new AudioFrame(pcm, SampleRate, 1, pcm.Length / sizeof(short)), state));
            }
        }

        private async Task SendAsync(AudioSource source)
        {
            try
            {
                await foreach (var capture in _microphone.Reader.ReadAllAsync(_ended).ConfigureAwait(false))
                {
                    if (!_controls.LoggedOut && GameVoiceControls.CanTalk(capture.State) && capture.State == _controls.Snapshot)
                        await source.CaptureFrameAsync(capture.Frame, _ended).ConfigureAwait(false);
                    if (_controls.LoggedOut || !GameVoiceControls.CanTalk(_controls.Snapshot))
                        source.ClearQueue();
                }
            }
            catch (OperationCanceledException) when (_ended.IsCancellationRequested) { }
            catch (Exception ex) { _status($"Community microphone stopped ({ex.GetType().Name})."); }
        }

        private async Task PlayAsync(RemoteAudioTrack track, string identity)
        {
            try
            {
                await using var frames = AudioStream.FromTrack(track, SampleRate, 1, capacity: 8);
                var pcm = _audio.AddSpeaker(() => Gains(identity));
                try
                {
                    while (await frames.ReadAsync(_ended).ConfigureAwait(false) is { } next)
                    {
                        if (CanHear(identity))
                        {
                            var bytes = MemoryMarshal.AsBytes(next.Frame.Data).ToArray();
                            pcm.Push(bytes);
                        }
                        else pcm.Clear();
                    }
                }
                finally
                {
                    _audio.RemoveSpeaker(pcm);
                }
            }
            catch (OperationCanceledException) when (_ended.IsCancellationRequested) { }
            catch (Exception ex) { _status($"Community audio playback stopped ({ex.GetType().Name})."); }
        }

        private void ApplyMuteState()
        {
            lock (_audioLock)
            {
                if (_controls.LoggedOut || !GameVoiceControls.CanTalk(_controls.Snapshot))
                    _source?.ClearQueue();
            }
        }

        private bool CanHear(string identity) => _controls.CanHear && !_muted.Contains(identity);

        private StereoGain Gains(string identity) =>
            CanHear(identity) && Volatile.Read(ref _accounts).TryGetValue(identity, out var account)
                ? _scene.Gains(account, _panel.Volume) : default;

        public async ValueTask DisposeAsync()
        {
            _ending.Cancel();
            _controls.Changed -= ApplyMuteState;
            await _audio.DisposeAsync().ConfigureAwait(false);
            _microphone.Writer.TryComplete();
            if (_sending is not null) await _sending.ConfigureAwait(false);
            Task[] playback;
            lock (_audioLock) playback = _playback.ToArray();
            await Task.WhenAll(playback).ConfigureAwait(false);
            _room.Disconnected -= Disconnected;
            try { await _room.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (Exception ex) { _status($"Community voice cleanup ({ex.GetType().Name})."); }
            finally
            {
                _room.Dispose();
                _track?.Dispose();
                lock (_audioLock)
                {
                    _source?.Dispose();
                    _source = null;
                }
                _ending.Dispose();
            }
        }
    }

}
