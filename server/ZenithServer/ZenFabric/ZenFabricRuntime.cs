using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LiteNetLib;
using Zenith.Protocol.Components;
using Zenith.Protocol.ZenFabric;
using ZenithServer.Accounts;
using ZenithServer.Storage;

namespace ZenithServer.ZenFabric;

/// <summary>
/// Re-implementation of the "ZenFabric" runtime (Ramen VR's replacement for the SpatialOS runtime).
/// Manages worker connections (LiteNetLib/UDP), entities, components, authority and commands.
///
/// After startup, the runtime thread owns the world state and processes network events.
/// Access the running world from other threads via <see cref="Post"/>.
/// </summary>
public sealed class ZenFabricRuntime : BackgroundService, INetEventListener
{
    /// <summary>Virtual worker entity ID of the built-in server game logic (C#).</summary>
    public const long InternalWorkerEntityId = 1;
    internal const int TickPeriodMs = 100;
    private const int SceneEntryDelayMs = 100;
    private const int EnemyHudReadyDelayMs = 750;
    private const int EnemyHudLateReadyDelayMs = 2_500;
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(TickPeriodMs);
    private static readonly TimeSpan WorkBudget = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan WorldSaveInterval = TimeSpan.FromSeconds(30);
    private static readonly Meter TickMeter = new("Zenith.ZenFabric");
    private static readonly Histogram<double> TickIntervalMs = TickMeter.CreateHistogram<double>("zenith.tick.interval", "ms");
    private static readonly Histogram<double> TickDurationMs = TickMeter.CreateHistogram<double>("zenith.tick.duration", "ms");

    private readonly ServerOptions _opts;
    private readonly AccountStore _accounts;
    private readonly IGameLogic _logic;
    private readonly ILogger<ZenFabricRuntime> _log;
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly Dictionary<int, WorkerConnection> _workers = new();
    private readonly Dictionary<long, WorkerConnection> _readyWorkers = new();
    private readonly Dictionary<(string Realm, string Area), HashSet<WorkerConnection>> _workersByArea = new();
    private readonly Dictionary<long, (WorkerConnection Caller, long OriginalRequestId, uint ComponentId, uint CommandIndex)> _pendingCommands = new();
    private readonly RSA _rsa;
    private ZfCaptureWriter? _capture;
    private readonly IGameStorage _storage;
    private NetManager? _net;
    private Task _worldSave = Task.CompletedTask;
    private long _nextServerRequestId = 1_000_000;

    public EntityStore Entities { get; } = new();
    public IEnumerable<WorkerConnection> Workers => _workers.Values;
    public IEnumerable<WorkerConnection> ReadyWorkers => _readyWorkers.Values;

    internal IReadOnlyCollection<WorkerConnection> WorkersInArea((string Realm, string Area)? space) =>
        space is { } key && _workersByArea.TryGetValue(key, out var workers) ? workers : Array.Empty<WorkerConnection>();

    public ZenFabricRuntime(ServerOptions opts, AccountStore accounts, IGameStorage storage, IGameLogic logic,
        ILogger<ZenFabricRuntime> log)
    {
        _opts = opts;
        _accounts = accounts;
        _storage = storage;
        _logic = logic;
        _log = log;
        _rsa = ZfCodec.LoadOrCreateRsa(Path.Combine(opts.DataDirectory, "zenfabric_rsa.pem"));
        if (opts.ZenFabric.CapturePackets)
        {
            var path = Path.Combine(opts.DataDirectory, "logs", $"zenfabric-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}.zfcap");
            try
            {
                _capture = new ZfCaptureWriter(path);
                _log.LogInformation("Recording {Mode} ZenFabric packets to {Path}",
                    opts.Auth.RequireLauncherSignIn ? "selected gameplay" : "all", path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogWarning(ex, "Could not start ZenFabric packet capture at {Path}", path);
            }
        }
    }

    /// <summary>Runs an action on the runtime thread.</summary>
    public void Post(Action a) => _queue.Enqueue(a);

    internal void DisconnectBannedAccount(string accountId)
    {
        if (!_accounts.IsBanned(accountId)) return;
        foreach (var worker in ReadyWorkers.Where(w => w.Session?.PlayFabId == accountId).ToArray())
            DisconnectBannedWorker(worker);
    }

    private void DisconnectBannedWorker(WorkerConnection worker)
    {
        Send(worker, new DisconnectOp { ConnectionStatusCode = 1, Reason = "Account is banned" });
        worker.Peer.Disconnect();
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Entities.RestoreSnapshot(_storage.LoadWorld());
        _logic.OnStart(this);
        cancellationToken.ThrowIfCancellationRequested();

        _net = new NetManager(this)
        {
            DisconnectTimeout = _opts.ZenFabric.DisconnectTimeoutMs,
            AutoRecycle = true,
            UnconnectedMessagesEnabled = false,
        };
        var bindAddress = IPAddress.Parse(_opts.ZenFabric.BindAddress);
        if (!bindAddress.Equals(IPAddress.Any)) _net.IPv6Mode = IPv6Mode.Disabled;
        if (!_net.Start(bindAddress, IPAddress.IPv6Any, _opts.ZenFabric.Port))
            throw new InvalidOperationException($"ZenFabric UDP port {_opts.ZenFabric.Port} could not be opened.");
        _log.LogInformation("ZenFabric runtime listening on UDP {Port} (LiteNetLib, protocol 13, window 512). Public address: {Host}", _opts.ZenFabric.Port, _opts.PublicHost);
        return base.StartAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Factory.StartNew(() => Loop(_net!, stoppingToken), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Loop(NetManager net, CancellationToken ct)
    {
        try
        {
            var lastSave = Stopwatch.GetTimestamp();
            var lastTick = lastSave;
            long? lastWarning = null;
            var longestPoll = TimeSpan.Zero;
            var longestActionBatch = TimeSpan.Zero;
            var captureTime = TimeSpan.Zero;
            while (!ct.IsCancellationRequested)
            {
                var now = Stopwatch.GetTimestamp();
                var interval = Stopwatch.GetElapsedTime(lastTick, now);
                if (interval >= TickInterval)
                {
                    lastTick = now;
                    try
                    {
                        RevealSceneAnchors();
                        _logic.Tick(this);
                    }
                    catch (Exception ex) { _log.LogError(ex, "Error in GameLogic.Tick"); }

                    var duration = Stopwatch.GetElapsedTime(now);
                    TickIntervalMs.Record(interval.TotalMilliseconds);
                    TickDurationMs.Record(duration.TotalMilliseconds);
                    if ((interval.TotalMilliseconds >= 150 || duration.TotalMilliseconds >= 50) &&
                        (lastWarning is null || Stopwatch.GetElapsedTime(lastWarning.Value, now) >= TimeSpan.FromSeconds(10)))
                    {
                        lastWarning = now;
                        _log.LogWarning(
                            "Slow ZenFabric tick: interval {IntervalMs:F1} ms, work {TickMs:F1} ms, longest network poll {PollMs:F1} ms, longest posted work {ActionMs:F1} ms, snapshot capture {SnapshotMs:F1} ms, {Workers} ready workers in {Areas} areas",
                            interval.TotalMilliseconds, duration.TotalMilliseconds, longestPoll.TotalMilliseconds,
                            longestActionBatch.TotalMilliseconds, captureTime.TotalMilliseconds, _readyWorkers.Count, _workersByArea.Count);
                    }
                    longestPoll = longestActionBatch = captureTime = TimeSpan.Zero;
                }

                var pollStart = Stopwatch.GetTimestamp();
                var networkBusy = PollNetwork(net, pollStart);
                var actionsStart = Stopwatch.GetTimestamp();
                var pollTime = Stopwatch.GetElapsedTime(pollStart, actionsStart);
                if (pollTime > longestPoll) longestPoll = pollTime;
                var actionsBusy = RunPostedActions(actionsStart);
                var actionTime = Stopwatch.GetElapsedTime(actionsStart);
                if (actionTime > longestActionBatch) longestActionBatch = actionTime;

                if (_worldSave.IsCompleted && Stopwatch.GetElapsedTime(lastSave) >= WorldSaveInterval)
                {
                    lastSave = Stopwatch.GetTimestamp();
                    SaveWorld(inBackground: true);
                    captureTime = Stopwatch.GetElapsedTime(lastSave);
                }
                if (!networkBusy && !actionsBusy) Thread.Sleep(1);
            }
        }
        finally
        {
            net.Stop();
            _worldSave.GetAwaiter().GetResult();
            SaveWorld(inBackground: false);
            CloseCapture();
        }
    }

    private static bool PollNetwork(NetManager net, long started)
    {
        while (net.PollEvents(1) != 0)
            if (Stopwatch.GetElapsedTime(started) >= WorkBudget) return true;
        return false;
    }

    private bool RunPostedActions(long started)
    {
        while (_queue.TryDequeue(out var action))
        {
            try { action(); } catch (Exception ex) { _log.LogError(ex, "Error in runtime action"); }
            if (Stopwatch.GetElapsedTime(started) >= WorkBudget) return true;
        }
        return false;
    }

    private void SaveWorld(bool inBackground)
    {
        try
        {
            var snapshot = Entities.WriteSnapshot();
            if (inBackground) _worldSave = Task.Run(() => WriteWorld(snapshot));
            else WriteWorld(snapshot);
        }
        catch (Exception ex) { _log.LogWarning(ex, "World snapshot could not be captured"); }
    }

    private void WriteWorld(string snapshot)
    {
        try { _storage.SaveWorld(snapshot); }
        catch (Exception ex) { _log.LogWarning(ex, "World could not be saved"); }
    }

    // =====================================================================
    //  Senden
    // =====================================================================

    public void Send(WorkerConnection w, ZfOp op)
    {
        if (w.State == WorkerState.Closed) return;
        SendPayload(w, op, op.Serialize());
    }

    private void SendPayload(WorkerConnection w, ZfOp op, byte[] payload)
    {
        if (_capture is not null && (!_opts.Auth.RequireLauncherSignIn ||
            w.State == WorkerState.Ready && GameplayCapture.Includes(Direction.ServerToClient, op)))
            WriteCapture(Direction.ServerToClient, w.Id, payload);
        if (_opts.ZenFabric.VerboseOps && op.Code is not (OpCode.Pong or OpCode.Ping))
            _log.LogInformation("  -> {Worker}: {Op}", w.Id, DescribeOutgoing(op));
        var frameLength = sizeof(int) + payload.Length;
        Span<byte> frame = frameLength <= 512 ? stackalloc byte[frameLength] : new byte[frameLength];
        ZfCodec.WriteFrame(payload, w.Key, frame);
        w.Peer.Send(frame, DeliveryMethod.ReliableOrdered);
    }

    private void WriteCapture(Direction direction, int workerId, byte[] payload)
    {
        try { _capture?.Write(direction, workerId, payload); }
        catch (IOException ex)
        {
            _log.LogWarning(ex, "ZenFabric packet capture stopped after a write failure");
            CloseCapture();
        }
    }

    private void CloseCapture()
    {
        var capture = _capture;
        _capture = null;
        try { capture?.Dispose(); }
        catch (IOException ex) { _log.LogWarning(ex, "Could not close the ZenFabric packet capture"); }
    }

    private string DescribeOutgoing(ZfOp op)
    {
        var summary = OpDescriber.Summary(op);
        if (op is AddEntityOp added && Entities.Get(added.EntityId) is { IsAreaOwned: true, EntityType: { } prefab })
            return $"{summary} prefab={prefab}";
        if (op is not ComponentUpdateOp { Data.Length: >= 6 } update) return summary;

        // Read the count or health value only when it is the first field in this delta.
        var field = BinaryPrimitives.ReadUInt16LittleEndian(update.Data);
        var body = update.Data.AsSpan(2);
        return (update.ComponentId, field) switch
        {
            (CharacterEntities.PlayerAggroMap, 1) => $"{summary} targets={BinaryPrimitives.ReadInt32LittleEndian(body)}",
            (CharacterEntities.PublicActorStats, 9) => $"{summary} health={BinaryPrimitives.ReadInt32LittleEndian(body)}",
            (CharacterEntities.Combat, 1007) when body.Length >= 10 &&
                BinaryPrimitives.ReadInt32LittleEndian(body) == body.Length - 4 &&
                BinaryPrimitives.ReadUInt16LittleEndian(body[4..]) == 1 =>
                $"{summary} attack={BinaryPrimitives.ReadInt32LittleEndian(body[6..])}",
            _ => summary,
        };
    }

    public void Broadcast(ZfOp op, WorkerConnection? except = null, Func<WorkerConnection, bool>? filter = null)
    {
        byte[]? payload = null;
        foreach (var w in ReadyWorkers)
            if (w != except && (filter is null || filter(w)))
                SendPayload(w, op, payload ??= op.Serialize());
    }

    // Global entities go to all workers. Area entities and player entities go to their current audiences.
    private IEnumerable<WorkerConnection> EntityAudience(StoredEntity entity)
    {
        var ownerId = entity.VisibleToWorker ?? (entity.Components.ContainsKey(Ids.Worker) ? entity.Id : (long?)null);
        if (ownerId is null && entity.SharedSpace is null)
        {
            foreach (var worker in ReadyWorkers) yield return worker;
            yield break;
        }

        if (ownerId is { } id && _readyWorkers.TryGetValue(id, out var owner))
            yield return owner;
        foreach (var peer in WorkersInArea(entity.SharedSpace))
            if (peer.WorkerEntityId != ownerId) yield return peer;
    }

    private void BroadcastComponent(StoredEntity entity, uint componentId, ZfOp op, WorkerConnection? except = null)
    {
        byte[]? payload = null;
        foreach (var worker in EntityAudience(entity))
            if (worker != except && worker.VisibleEntities.Contains(entity.Id) && CanSeeComponent(entity, worker, componentId))
                SendPayload(worker, op, payload ??= op.Serialize());
    }

    // =====================================================================
    //  LiteNetLib-Events
    // =====================================================================

    public void OnConnectionRequest(ConnectionRequest request)
    {
        // The client connects with NetManager.Connect(host, port, key: joinToken).
        string key;
        try { key = request.Data.GetString(); }
        catch { key = ""; }
        var peer = request.Accept();
        var w = new WorkerConnection { Peer = peer, JoinToken = key };
        _workers[peer.Id] = w;
        _log.LogInformation("ZenFabric: connection from {Remote}", w.Remote);
    }

    public void OnPeerConnected(NetPeer peer)
    {
        if (!_workers.TryGetValue(peer.Id, out var w)) return;
        // Handshake step 1: send the RSA public key unencrypted.
        Send(w, ZfCodec.MakeProtocolSettings(_rsa));
    }

    public void OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
    {
        if (!_workers.Remove(peer.Id, out var w)) return;
        var wasReady = w.State == WorkerState.Ready;
        w.State = WorkerState.Closed;
        _log.LogInformation("ZenFabric: {Worker} disconnected ({Reason})", w.Display, info.Reason);
        if (wasReady)
        {
            _readyWorkers.Remove(w.WorkerEntityId);
            RemoveAreaWorker(w, w.SharedSpace);
            try { _logic.OnWorkerDisconnected(this, w); } catch (Exception ex) { _log.LogError(ex, "OnWorkerDisconnected"); }
            if (Entities.Get(w.WorkerEntityId) is not null) DeleteEntity(w.WorkerEntityId, null);
            foreach (var key in _pendingCommands.Where(p => p.Value.Caller == w).Select(p => p.Key).ToList())
                _pendingCommands.Remove(key);
        }
    }

    public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) =>
        _log.LogWarning("ZenFabric network error {EndPoint}: {Error}", endPoint, socketError);

    public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) { }

    public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

    public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
    {
        if (!_workers.TryGetValue(peer.Id, out var w)) return;
        byte[] payload;
        try
        {
            payload = ZfCodec.Unframe(reader.GetRemainingBytesSegment().AsSpan(), w.Key);
        }
        catch (Exception ex)
        {
            _log.LogWarning("ZenFabric: invalid frame from {Worker}: {Msg}", w.Display, ex.Message);
            return;
        }
        if (!_opts.Auth.RequireLauncherSignIn) WriteCapture(Direction.ClientToServer, w.Id, payload);

        ZfOp op;
        try { op = ZfOps.Parse(payload); }
        catch (Exception)
        {
            _log.LogWarning("ZenFabric: could not parse op from {Worker} ({Length} bytes)", w.Display, payload.Length);
            return;
        }

        if (_capture is not null && _opts.Auth.RequireLauncherSignIn && w.State == WorkerState.Ready &&
            GameplayCapture.Includes(Direction.ClientToServer, op))
            WriteCapture(Direction.ClientToServer, w.Id, payload);

        if (_opts.ZenFabric.VerboseOps && op.Code is not (OpCode.Ping or OpCode.Pong or OpCode.AuthWorker))
            _log.LogInformation("  <- {Worker}: {Op}", w.Id, OpDescriber.Summary(op));

        try { Dispatch(w, op); }
        catch (Exception ex) { _log.LogError(ex, "Error handling {Op} from {Worker}", op.Code, w.Display); }
    }

    // =====================================================================
    //  Op-Verarbeitung
    // =====================================================================

    private void Dispatch(WorkerConnection w, ZfOp op)
    {
        if (w.State == WorkerState.AwaitingAuth)
        {
            if (op is AuthWorkerOp auth) HandleAuth(w, auth);
            else _log.LogWarning("ZenFabric: {Op} before AuthWorker from {Worker} ignored", op.Code, w.Display);
            return;
        }

        switch (op)
        {
            case PingOp p: Send(w, new PongOp { RequestId = p.RequestId }); break;
            case LogOp l: _log.LogInformation("[Worker {Id} {Level}] {Logger}: {Msg}", w.Id, l.Level, l.LoggerName, l.Message); break;
            case ReserveEntityIdsRequestOp r:
                Send(w, new ReserveEntityIdsResponseOp { RequestId = r.RequestId, FirstEntityId = Entities.Reserve((int)r.NumberOfEntityIds), NumberOfEntityIds = (int)r.NumberOfEntityIds });
                break;
            case CreateEntityRequestOp c: HandleCreateEntity(w, c); break;
            case DeleteEntityRequestOp d: DeleteEntity(d.EntityId, (w, d.RequestId)); break;
            case EntityQueryRequestOp q: HandleEntityQuery(w, q); break;
            case AddComponentOp a: HandleAddComponent(w, a); break;
            case ComponentUpdateOp u: HandleComponentUpdate(w, u); break;
            case CommandRequestOp c: HandleCommandRequest(w, c); break;
            case CommandResponseOp r: HandleCommandResponse(w, r); break;
            case SystemResponseOp s: _log.LogInformation("SystemResponse from {Worker}: {Data}", w.Display, s.Data); break;
            case DisconnectOp d:
                _log.LogInformation("{Worker} reports disconnect: {Reason}", w.Display, d.Reason);
                w.Peer.Disconnect();
                break;
            default:
                _log.LogWarning("Unhandled operation {Op} from {Worker}", op.Code, w.Display);
                break;
        }
    }

    private void HandleAuth(WorkerConnection w, AuthWorkerOp auth)
    {
        try
        {
            w.Key = ZfCodec.DecryptSymmetricKey(auth.SymmetricKeyParts, _rsa);
        }
        catch (CryptographicException ex)
        {
            _log.LogWarning("AuthWorker from {Remote}: key could not be decrypted ({Msg})", w.Remote, ex.Message);
            w.Peer.Disconnect();
            return;
        }

        if (!string.IsNullOrEmpty(_opts.ZenFabric.GameLogicWorkerToken) && auth.IdentityToken == _opts.ZenFabric.GameLogicWorkerToken)
        {
            w.WorkerType = "UnityGameLogic";
        }
        else
        {
            w.Session = _accounts.ByIdentityToken(auth.IdentityToken);
            if (w.Session is { } session && _accounts.IsBanned(session.PlayFabId))
            {
                DisconnectBannedWorker(w);
                return;
            }
            if (w.Session is null && !_opts.Auth.AllowUnknownIdentityTokens)
            {
                _log.LogWarning("AuthWorker: unknown identity token from {Remote}", w.Remote);
                Send(w, new DisconnectOp { ConnectionStatusCode = 1, Reason = "Invalid identity token" });
                w.Peer.Disconnect();
                return;
            }
        }

        w.Realm = w.Session?.DeploymentId ?? _opts.Realms.FirstOrDefault()?.Id ?? "";
        w.WorkerEntityId = Entities.Allocate();
        w.WorkerId = w.Session?.PlayFabId ?? $"{w.WorkerType}{w.WorkerEntityId}";
        w.State = WorkerState.Ready;
        _readyWorkers.Add(w.WorkerEntityId, w);
        _log.LogInformation("ZenFabric: worker authenticated: {Worker} (key {Len} bytes)", w.Display, w.Key.Length);

        Send(w, new InitWorkerOp { WorkerEntityId = w.WorkerEntityId });
        var workerEntity = Entities.Create(w.WorkerEntityId,
        [
            new ComponentData(Ids.Worker, StandardComponents.Worker(w.WorkerId, w.WorkerType)),
        ]);
        MakeVisible(w, workerEntity);

        // Populate the worker's view before signaling that it is synchronized.
        foreach (var e in Entities.Entities.Values.ToList())
            if (e.Id != w.WorkerEntityId && IsVisibleTo(e, w)) MakeVisible(w, e);

        foreach (var (k, v) in _opts.ZenFabric.WorkerFlags)
            Send(w, new FlagUpdateOp { Name = k, Value = v });

        try { _logic.OnWorkerReady(this, w); } catch (Exception ex) { _log.LogError(ex, "OnWorkerReady"); }
    }

    private static bool HasOwnerAccess(StoredEntity entity, WorkerConnection worker) =>
        (!entity.Components.ContainsKey(Ids.Worker) || entity.Id == worker.WorkerEntityId) &&
        !entity.IsAreaOwned && (entity.VisibleToWorker is null || entity.VisibleToWorker == worker.WorkerEntityId);

    private static bool IsVisibleTo(StoredEntity entity, WorkerConnection worker) =>
        HasOwnerAccess(entity, worker) || entity.SharedSpace is not null && entity.SharedSpace == worker.SharedSpace;

    private static bool CanSeeComponent(StoredEntity entity, WorkerConnection worker, uint componentId) =>
        HasOwnerAccess(entity, worker) || entity.IsAreaOwned || CharacterEntities.PeerComponents.Contains(componentId);

    public void SetPlayerArea(WorkerConnection worker, string? area)
    {
        (string, string)? space = area is null ? null : (worker.Realm, area);
        var oldSpace = worker.SharedSpace;
        if (oldSpace == space) return;
        RemoveAreaWorker(worker, oldSpace);
        worker.SharedSpace = space;
        if (worker.State == WorkerState.Ready && space is { } key)
        {
            if (!_workersByArea.TryGetValue(key, out var workers))
                _workersByArea.Add(key, workers = []);
            workers.Add(worker);
        }
        // The world update lets the client register its map's prewarm IDs before the anchors arrive.
        worker.SceneAnchorsAt = space is null ? 0 : Environment.TickCount64 + SceneEntryDelayMs;
        worker.EnemyVitals.Clear();
        foreach (var entity in Entities.Entities.Values.Where(e => e.ShareInArea))
        {
            if (entity.VisibleToWorker == worker.WorkerEntityId)
            {
                entity.SharedSpace = space;
                foreach (var peer in WorkersInArea(oldSpace)) RefreshVisibility(peer, entity);
                foreach (var peer in WorkersInArea(space)) RefreshVisibility(peer, entity);
                if (space is null && worker.State == WorkerState.Ready) RefreshVisibility(worker, entity);
            }
            else
            {
                RefreshVisibility(worker, entity);
            }
        }
    }

    private void RemoveAreaWorker(WorkerConnection worker, (string Realm, string Area)? space)
    {
        if (space is not { } key || !_workersByArea.TryGetValue(key, out var workers)) return;
        workers.Remove(worker);
        if (workers.Count == 0) _workersByArea.Remove(key);
    }

    private void RefreshVisibility(WorkerConnection worker, StoredEntity entity)
    {
        if (IsVisibleTo(entity, worker)) MakeVisible(worker, entity);
        else HideEntity(worker, entity.Id);
    }

    private void HideEntity(WorkerConnection worker, long entityId)
    {
        worker.Authority.Remove(entityId);
        if (worker.VisibleEntities.Remove(entityId)) Send(worker, new RemoveEntityOp { EntityId = entityId });
    }

    private void MakeVisible(WorkerConnection w, StoredEntity e)
    {
        var sceneAnchor = e.IsAreaOwned && e.EntityType == EncounterSignals.Prefab;
        if (sceneAnchor && w.SceneAnchorsAt != 0) return;
        if (!w.VisibleEntities.Add(e.Id)) return;
        Send(w, new AddEntityOp { EntityId = e.Id });
        if (sceneAnchor)
        {
            SendSceneAnchor(w, e);
            return;
        }
        foreach (var (cid, c) in e.Components)
        {
            if (!CanSeeComponent(e, w, cid)) continue;
            Send(w, new AddComponentOp { EntityId = e.Id, Data = new ComponentData(cid, c.Data) });
            foreach (var u in c.UpdateLog)
                Send(w, new ComponentUpdateOp { EntityId = e.Id, ComponentId = cid, Data = u });
        }
        UpdateAuthority(w, e);
        // The stock enemy HUD can bind after the component snapshot has already arrived.
        if (e.IsAreaOwned && e.Components.ContainsKey(CharacterEntities.PublicActorStats) &&
            e.Components.ContainsKey(CharacterEntities.Combat))
        {
            var now = Environment.TickCount64;
            w.EnemyVitals.Enqueue(e.Id, now + EnemyHudReadyDelayMs);
            w.EnemyVitals.Enqueue(e.Id, now + EnemyHudLateReadyDelayMs);
        }
    }

    private void RevealSceneAnchors()
    {
        var now = Environment.TickCount64;
        foreach (var worker in ReadyWorkers)
        {
            if (worker.SceneAnchorsAt == 0 || now < worker.SceneAnchorsAt) continue;
            worker.SceneAnchorsAt = 0;
            foreach (var entity in Entities.Entities.Values)
                if (entity.IsAreaOwned && entity.SharedSpace == worker.SharedSpace && entity.EntityType == EncounterSignals.Prefab)
                    MakeVisible(worker, entity);
        }
    }

    private void SendSceneAnchor(WorkerConnection worker, StoredEntity entity)
    {
        // The stock client binds prewarmed scene graphs to the canonical server-set snapshot.
        foreach (var id in new[] { StarterWeapons.PreWarm, Ids.AuthorityDelegation, Ids.Metadata, Ids.Position })
            Send(worker, new AddComponentOp { EntityId = entity.Id, Data = new(id, entity.Components[id].Data) });

        foreach (var setId in entity.Delegations.Keys)
        {
            var ids = ComponentCatalog.Sets[setId].ComponentIds;
            Send(worker, new ComponentSetAuthorityChangeOp
            {
                EntityId = entity.Id,
                ComponentSetId = setId,
                Authority = Authority.NotAuthoritative,
                CanonicalData = entity.Components.Where(pair => ids.Contains(pair.Key))
                    .Select(pair => new ComponentData(pair.Key, pair.Value.Data)).ToList(),
            });
        }
        foreach (var (componentId, component) in entity.Components)
            foreach (var update in component.UpdateLog)
                Send(worker, new ComponentUpdateOp { EntityId = entity.Id, ComponentId = componentId, Data = update });
    }

    /// <summary>Computes authority from AuthorityDelegation and sends changes.</summary>
    private void UpdateAuthority(WorkerConnection w, StoredEntity e)
    {
        var delegated = e.Delegations.Where(kv => kv.Value == w.WorkerEntityId).Select(kv => kv.Key).ToHashSet();
        w.Authority.TryGetValue(e.Id, out var current);
        current ??= [];
        foreach (var setId in delegated.Except(current))
        {
            var members = ComponentCatalog.Sets.TryGetValue(setId, out var s) ? s.ComponentIds : [];
            Send(w, new ComponentSetAuthorityChangeOp
            {
                EntityId = e.Id,
                ComponentSetId = setId,
                Authority = Authority.Authoritative,
                CanonicalData = e.Components.Where(kv => members.Contains(kv.Key)).Select(kv => new ComponentData(kv.Key, kv.Value.Data)).ToList(),
            });
        }
        foreach (var setId in current.Except(delegated))
            Send(w, new ComponentSetAuthorityChangeOp { EntityId = e.Id, ComponentSetId = setId, Authority = Authority.NotAuthoritative });
        if (delegated.Count > 0) w.Authority[e.Id] = delegated; else w.Authority.Remove(e.Id);
    }

    /// <summary>Which worker entity is authoritative for a component? (0 = nobody)</summary>
    public long AuthoritativeWorkerFor(StoredEntity e, uint componentId)
    {
        foreach (var (setId, workerEntityId) in e.Delegations)
            if (ComponentCatalog.Sets.TryGetValue(setId, out var s) && s.ComponentIds.Contains(componentId))
                return workerEntityId;
        return 0;
    }

    /// <summary>Creates an entity (from workers or the built-in game logic).</summary>
    public StoredEntity CreateEntity(long entityId, IEnumerable<ComponentData> components, long? visibleToWorker = null, bool shareInArea = false)
        => CreateEntity(entityId, components, visibleToWorker, shareInArea, null);

    internal StoredEntity CreateAreaEntity((string Realm, string Area) space, IEnumerable<ComponentData> components)
        => CreateEntity(0, components, null, true, space);

    private StoredEntity CreateEntity(long entityId, IEnumerable<ComponentData> components, long? visibleToWorker,
        bool shareInArea, (string Realm, string Area)? space)
    {
        var id = entityId != 0 ? entityId : Entities.Allocate();
        var e = Entities.Create(id, components, visibleToWorker, shareInArea);
        if (shareInArea)
            e.SharedSpace = space ?? (visibleToWorker is { } ownerId ? _readyWorkers.GetValueOrDefault(ownerId)?.SharedSpace : null);
        foreach (var w in EntityAudience(e))
            if (IsVisibleTo(e, w)) MakeVisible(w, e);
        return e;
    }

    public void ReplaceComponentSnapshot(StoredEntity entity, uint componentId, byte[] snapshot, byte[] update)
    {
        entity.Components[componentId] = new StoredComponent { Data = snapshot };
        BroadcastComponent(entity, componentId, new ComponentUpdateOp { EntityId = entity.Id, ComponentId = componentId, Data = update });
        if (componentId == Ids.AuthorityDelegation)
            foreach (var worker in EntityAudience(entity))
                if (worker.VisibleEntities.Contains(entity.Id)) UpdateAuthority(worker, entity);
    }

    private void HandleCreateEntity(WorkerConnection w, CreateEntityRequestOp c)
    {
        if (_logic.TryCreateEntity(this, w, c)) return;
        if (c.EntityId != 0 && Entities.Get(c.EntityId) is not null)
        {
            Send(w, new CreateEntityResponseOp { RequestId = c.RequestId, Status = StatusCode.ApplicationError, Message = $"Entity {c.EntityId} already exists", EntityId = c.EntityId });
            return;
        }
        var e = CreateEntity(c.EntityId, c.Components);
        Send(w, new CreateEntityResponseOp { RequestId = c.RequestId, Status = StatusCode.Success, EntityId = e.Id });
    }

    public void DeleteEntity(long entityId, (WorkerConnection Worker, long RequestId)? requester)
    {
        var entity = Entities.Get(entityId);
        if (requester is { } client && entity is not null && (entity.VisibleToWorker is not null || entity.IsAreaOwned) &&
            IsVisibleTo(entity, client.Worker))
        {
            Send(client.Worker, new DeleteEntityResponseOp
            {
                RequestId = client.RequestId, EntityId = entityId, Status = StatusCode.PermissionDenied,
                Message = "The server manages this entity",
            });
            return;
        }
        var ok = entity is not null && (requester is null || IsVisibleTo(entity, requester.Value.Worker))
            && Entities.Delete(entityId);
        if (!ok)
        {
            if (requester is { } missing)
                Send(missing.Worker, new DeleteEntityResponseOp { RequestId = missing.RequestId, EntityId = entityId, Status = StatusCode.NotFound, Message = "Entity not found" });
            return;
        }
        foreach (var w in entity!.ShareInArea ? EntityAudience(entity) : ReadyWorkers) HideEntity(w, entityId);
        if (requester is { } r)
            Send(r.Worker, new DeleteEntityResponseOp { RequestId = r.RequestId, EntityId = entityId, Status = StatusCode.Success });
    }

    private void HandleEntityQuery(WorkerConnection w, EntityQueryRequestOp q)
    {
        QueryConstraint constraint;
        try { constraint = QueryConstraint.Parse(q.SerializedConstraint); }
        catch (Exception ex)
        {
            _log.LogWarning("EntityQuery not parsable ({Msg}) – returning all entities", ex.Message);
            constraint = new QueryConstraint();
        }
        var results = Entities.Entities.Values
            .Where(e => IsVisibleTo(e, w) && !e.Components.ContainsKey(Ids.Worker))
            .Where(e => constraint.Matches(e.Id, e.Components.Keys.Where(id => CanSeeComponent(e, w, id)).ToArray(),
                setId => ComponentCatalog.Sets.TryGetValue(setId, out var s) ? s.ComponentIds : []))
            .Select(e => e.ToEntityData(id => CanSeeComponent(e, w, id)))
            .ToList();
        Send(w, new EntityQueryResponseOp { RequestId = q.RequestId, Status = StatusCode.Success, Results = results });
    }

    private void HandleAddComponent(WorkerConnection w, AddComponentOp a)
    {
        var e = Entities.Get(a.EntityId);
        if (e is null || !HasOwnerAccess(e, w)) { _log.LogWarning("AddComponent for unknown entity {Id}", a.EntityId); return; }
        if (e.VisibleToWorker is not null && AuthoritativeWorkerFor(e, a.Data.ComponentId) != w.WorkerEntityId) return;
        e.Components[a.Data.ComponentId] = new StoredComponent { Data = a.Data.Data };
        BroadcastComponent(e, a.Data.ComponentId, a, except: w);
        if (a.Data.ComponentId == Ids.AuthorityDelegation)
            foreach (var x in ReadyWorkers) UpdateAuthority(x, e);
    }

    private void HandleComponentUpdate(WorkerConnection w, ComponentUpdateOp u)
    {
        var e = Entities.Get(u.EntityId);
        if (e is null) return;
        var auth = AuthoritativeWorkerFor(e, u.ComponentId);
        var carriesSoul = e.IsAreaOwned && e.EntityType == FinaleSoulCollection.OrbPrefab && IsVisibleTo(e, w) &&
            auth == w.WorkerEntityId && u.ComponentId is (Ids.Position or Ids.ZSyncComponent);
        if (!HasOwnerAccess(e, w) && !carriesSoul) return;
        if (e.VisibleToWorker is not null && auth != w.WorkerEntityId) return;
        if (auth != 0 && auth != w.WorkerEntityId)
            _log.LogDebug("Update {Comp} on {Entity} from non-authoritative worker {Worker}", u.ComponentId, e.Id, w.WorkerEntityId);
        Entities.ApplyUpdate(e, u.ComponentId, u.Data, _opts.ZenFabric.MaxUpdateLogPerComponent);
        if (auth == w.WorkerEntityId && u.ComponentId is Ids.Position or Ids.ZSyncComponent)
            _logic.OnComponentUpdate(this, w, u);
        BroadcastComponent(e, u.ComponentId, u, except: w);
        if (u.ComponentId == Ids.AuthorityDelegation)
            foreach (var x in ReadyWorkers) UpdateAuthority(x, e);
    }

    // ---- Commands ----

    private void HandleCommandRequest(WorkerConnection caller, CommandRequestOp req)
    {
        req.CallerWorkerEntityId = caller.WorkerEntityId;
        var e = Entities.Get(req.EntityId);
        if (req is { ComponentId: StarterWeapons.Projectile, CommandIndex: 3 } &&
            e is { IsAreaOwned: true, EntityType: { } prefab } && EnemyAttack.ProjectilePrefabs.Contains(prefab) &&
            IsVisibleTo(e, caller))
        {
            // Remote clients report collisions for visual cleanup. Damage is resolved by the server's shot.
            SendCommandResponse(caller, req, []);
            return;
        }
        var canInteract = e is { IsAreaOwned: true } && IsVisibleTo(e, caller) &&
            (req is { ComponentId: StarterWeapons.Grabbable or EnemyLoot.Ownership, CommandIndex: 1 } &&
                e.EntityType == FinaleSoulCollection.OrbPrefab ||
             req is { ComponentId: IslandRewardChest.Component, CommandIndex: IslandRewardChest.OpenCommand } &&
                e.EntityType?.StartsWith("loot_chest_", StringComparison.Ordinal) == true);
        if (e is null || !HasOwnerAccess(e, caller) && !canInteract)
        {
            SendCommandFailure(caller, req, StatusCode.NotFound, $"Entity {req.EntityId} not found");
            return;
        }

        // 1) Built-in game logic
        if (_logic.TryHandleCommand(this, caller, req)) return;

        // 2) Forward to the authoritative worker
        var authId = AuthoritativeWorkerFor(e, req.ComponentId);
        var target = ReadyWorkers.FirstOrDefault(x => x.WorkerEntityId == authId);
        if (target is null)
        {
            _log.LogWarning("Command {Comp}#{Idx} on {Entity}: no handler/authoritative worker", ComponentCatalog.ShortNameOf(req.ComponentId), req.CommandIndex, req.EntityId);
            SendCommandFailure(caller, req, StatusCode.ApplicationError, "Not implemented by ZenithServer");
            return;
        }
        var serverReqId = Interlocked.Increment(ref _nextServerRequestId);
        _pendingCommands[serverReqId] = (caller, req.RequestId, req.ComponentId, req.CommandIndex);
        Send(target, new CommandRequestOp
        {
            RequestId = serverReqId, EntityId = req.EntityId, CallerWorkerEntityId = caller.WorkerEntityId,
            ComponentId = req.ComponentId, CommandIndex = req.CommandIndex, Data = req.Data,
        });
    }

    private void HandleCommandResponse(WorkerConnection from, CommandResponseOp resp)
    {
        if (!_pendingCommands.Remove(resp.RequestId, out var p))
        {
            _log.LogWarning("CommandResponse with unknown RequestId {Id} from {Worker}", resp.RequestId, from.Display);
            return;
        }
        resp.RequestId = p.OriginalRequestId;
        Send(p.Caller, resp);
    }

    public void SendCommandResponse(WorkerConnection caller, CommandRequestOp req, byte[] data) =>
        Send(caller, new CommandResponseOp
        {
            RequestId = req.RequestId, EntityId = req.EntityId, Status = StatusCode.Success,
            ComponentId = req.ComponentId, CommandIndex = req.CommandIndex, Data = data,
        });

    public void SendCommandFailure(WorkerConnection caller, CommandRequestOp req, StatusCode status, string message) =>
        Send(caller, new CommandResponseOp
        {
            RequestId = req.RequestId, EntityId = req.EntityId, Status = status, Message = message,
            ComponentId = req.ComponentId, CommandIndex = req.CommandIndex,
        });

}
