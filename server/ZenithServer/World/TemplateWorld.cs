using System.Buffers.Binary;
using System.Text;
using Zenith.Protocol.Components;
using Zenith.Protocol.ZenFabric;
using ZenithServer.Accounts;
using ZenithServer.ZenFabric;

namespace ZenithServer.World;

/// <summary>
/// Test world built from one session of a sniffer capture ("template").
///
/// The original server logic (UnityGameLogic worker) is not available. To get a client into the world
/// anyway, the server replays what the original server sent to the recording client, phase by phase,
/// triggered by the same client requests:
///
///   AuthWorker               -> InitWorker, worker entity, FlagUpdate          (recorded)
///   EntityQuery              -> recorded query response (LoginSystem entity)
///   LoginSystem#1            -> recorded response
///   PlayerCreator#1          -> system entities + player entity, response, follow-up updates
///   CharacterSpawner#1       -> recorded character list
///   CharacterSpawner#3       -> response + character/avatar/head/hand entities + N seconds of world traffic
///   ServerTime#1             -> generated (server clock)
///   any other command        -> first recorded successful response (+ follow-up updates), else Timeout
///
/// Movement (ZSync/Position/animation) is client-authoritative: the client gets authority over its avatar,
/// exactly as on the live server, so walking, jumping and gliding work locally. Updates are forwarded to
/// other players.
///
/// Entity IDs that belong to the recording player (worker, player, character, avatar, head, hands) are
/// replaced per connection by new IDs with the same number of digits, so the byte length of the recorded
/// data never changes (IDs also appear as text inside components). The recorded PlayFab ID is replaced by
/// the account's PlayFab ID (also same length: 15 characters).
/// </summary>
public sealed class TemplateWorld
{
    private sealed record Rec(int Index, DateTimeOffset Time, Direction Dir, byte[] Payload, ZfOp Op);
    private sealed record Recorded(StatusCode Status, string Message, byte[] Data, List<byte[]> FollowUps);

    private static readonly HashSet<string> PlayerEntityTypes = ["Player", "PlayerCharacter", "PlayerAvatar", "Head", "LeftHand", "RightHand"];
    private static readonly HashSet<string> PublicEntityTypes = ["PlayerCharacter", "PlayerAvatar", "Head", "LeftHand", "RightHand"];
    private const uint ServerTimeComponent = 5011, PlayerAuthComponent = 1000, PlayerMetricsComponent = 7011;
    private const uint CharacterSpawnerComponent = 2010, LoginSystemComponent = 2018;
    private const uint SetDefaultServer = 60001, SetZSync = 60002, SetPosition = 60003, SetAuthorityDelegation = 70000;
    private const long GameLogicWorkerEntityId = 10;

    private readonly ServerOptions _opts;
    private readonly AccountStore _accounts;
    private readonly ILogger<TemplateWorld> _log;

    // ---- loaded template ----
    private long _tWorker;
    private string _tPlayFabId = "";
    private readonly List<byte[]> _loginOps = [];
    private readonly Dictionary<string, EntityQueryResponseOp> _queries = new();
    private EntityQueryResponseOp? _firstQuery;
    private readonly Dictionary<(uint, uint), Recorded> _responses = new();
    private readonly List<byte[]> _createPlayerOps = [];
    private Recorded? _createPlayerResponse;
    private readonly List<byte[]> _preSpawnOps = [];
    private Recorded? _spawnResponse;
    private readonly List<byte[]> _spawnOps = [];
    private readonly List<(long Entity, byte[] Payload, bool IsAuthority)> _publicEntityOps = [];
    private readonly HashSet<long> _tOwned = [];
    private readonly HashSet<long> _allTemplateIds = [];
    private long _tPlayerEntity, _tAvatarEntity;
    private readonly HashSet<long> _tPublic = [];
    private byte[]? _tSpawnCoords; // 30 bytes: [0100 double][0200 double][0300 double]
    private long _serverTimeBase;
    private readonly DateTime _start = DateTime.UtcNow;

    // ---- runtime state ----
    private readonly Dictionary<int, TemplatePlayer> _players = new();
    private readonly HashSet<long> _usedIds = [];
    private readonly Dictionary<int, long> _nextIdByDigits = new();
    private long _nextProjectileId = 500_000;
    private long _nextServerRequestId = 7_000_000;

    public bool Enabled { get; private set; }

    public TemplateWorld(ServerOptions opts, AccountStore accounts, ILogger<TemplateWorld> log)
    {
        _opts = opts;
        _accounts = accounts;
        _log = log;
    }

    /// <summary>Folder of an exported capture; a path to the .zfcap file itself is accepted too.</summary>
    public static string ResolveCaptureFolder(string path)
    {
        var full = Path.GetFullPath(path);
        return File.Exists(full) ? Path.GetDirectoryName(full)! : full;
    }

    // =====================================================================
    //  Loading
    // =====================================================================

    public void Load()
    {
        var cfg = _opts.World;
        if (string.IsNullOrWhiteSpace(cfg.TemplateCapture))
        {
            _log.LogInformation("Test world: off (World.TemplateCapture is empty) – only the minimal game logic runs");
            return;
        }
        var folder = ResolveCaptureFolder(cfg.TemplateCapture);
        var file = File.Exists(Path.GetFullPath(cfg.TemplateCapture)) && cfg.TemplateCapture.EndsWith(".zfcap", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(cfg.TemplateCapture)
            : Path.Combine(folder, "zenfabric.zfcap");
        if (!File.Exists(file))
        {
            _log.LogError("Test world: capture {File} not found – test world off", file);
            return;
        }

        var recs = new List<Rec>();
        foreach (var r in ZfCaptureReader.Read(file))
        {
            if (r.SessionId != cfg.TemplateSession) continue;
            if (ZfOps.TryParse(r.Payload, out var op, out _) && op is not null)
                recs.Add(new Rec(recs.Count, r.Time, r.Direction, r.Payload, op));
        }
        try
        {
            Build(recs);
            Enabled = true;
            _log.LogInformation(
                "Test world: {File} session {Session} – template player {Player}, {Responses} recorded command types, " +
                "{Create} create-player ops, {Spawn} spawn/world ops ({Seconds}s), {Public} player entities",
                file, cfg.TemplateSession, _tPlayFabId, _responses.Count, _createPlayerOps.Count, _spawnOps.Count, cfg.WorldSeconds, _tOwned.Count);
        }
        catch (Exception ex)
        {
            _log.LogError("Test world: capture session {Session} is not usable ({Msg}) – test world off", cfg.TemplateSession, ex.Message);
        }
    }

    private void Build(List<Rec> recs)
    {
        var init = recs.FirstOrDefault(r => r.Op is InitWorkerOp)
                   ?? throw new InvalidDataException("no InitWorker in this session");
        _tWorker = ((InitWorkerOp)init.Op).WorkerEntityId;

        // Login ops: InitWorker up to the first client message after it.
        for (var i = init.Index; i < recs.Count && recs[i].Dir == Direction.ServerToClient; i++)
            _loginOps.Add(recs[i].Payload);

        // Request/response pairs (client requests; responses come back with the same RequestId).
        var reqs = new Dictionary<long, Rec>();
        var pairs = new List<(Rec Req, Rec Resp)>();
        var queryReqs = new Dictionary<long, Rec>();
        var clientCreated = new HashSet<long>();
        foreach (var r in recs)
        {
            switch (r.Op)
            {
                case CommandRequestOp when r.Dir == Direction.ClientToServer:
                    reqs[((CommandRequestOp)r.Op).RequestId] = r; break;
                case CommandResponseOp resp when r.Dir == Direction.ServerToClient && reqs.Remove(resp.RequestId, out var req):
                    pairs.Add((req, r)); break;
                case EntityQueryRequestOp q:
                    queryReqs[q.RequestId] = r; break;
                case EntityQueryResponseOp qr when queryReqs.TryGetValue(qr.RequestId, out var qreq):
                    var key = Convert.ToHexString(((EntityQueryRequestOp)qreq.Op).SerializedConstraint);
                    _queries.TryAdd(key, qr);
                    _firstQuery ??= qr;
                    break;
                case CreateEntityResponseOp ce:
                    clientCreated.Add(ce.EntityId); break;
            }
        }

        // Template PlayFab ID (LoginSystem#1 argument: field 1 = string).
        var login = pairs.FirstOrDefault(p => Cmd(p.Req).ComponentId == LoginSystemComponent).Req
                    ?? throw new InvalidDataException("no LoginSystem command in this session");
        _tPlayFabId = ReadFirstString(Cmd(login).Data) ?? "";

        // Entities: metadata, ownership.
        var types = new Dictionary<long, string>();
        var otherPlayers = new HashSet<long>();
        foreach (var r in recs.Where(r => r.Dir == Direction.ServerToClient))
        {
            var eid = EntityOf(r.Op);
            if (eid != 0) _allTemplateIds.Add(eid);
            if (r.Op is AddComponentOp { Data.ComponentId: Ids.Metadata } md)
                types[md.EntityId] = StandardComponents.ReadMetadata(md.Data.Data) ?? "";
            if (r.Op is ComponentSetAuthorityChangeOp ac)
            {
                if (ac.Authority == Authority.Authoritative && !clientCreated.Contains(ac.EntityId)) _tOwned.Add(ac.EntityId);
                if (ac.ComponentSetId is >= 70001 and <= 70010) otherPlayers.Add(ac.EntityId);
            }
        }
        _tOwned.Add(_tWorker);
        _tOwned.Add(_tWorker + 1); // partition entity (appears in AuthorityDelegation)
        otherPlayers.UnionWith(types.Where(t => PlayerEntityTypes.Contains(t.Value)).Select(t => t.Key));
        otherPlayers.ExceptWith(_tOwned);
        _usedIds.UnionWith(_allTemplateIds);
        _usedIds.UnionWith(_tOwned);

        _tPlayerEntity = _tOwned.FirstOrDefault(id => types.GetValueOrDefault(id) == "Player");
        _tAvatarEntity = _tOwned.FirstOrDefault(id => types.GetValueOrDefault(id) == "PlayerAvatar");
        _tPublic.UnionWith(_tOwned.Where(id => PublicEntityTypes.Contains(types.GetValueOrDefault(id) ?? "")));

        bool IsWorldOp(Rec r)
        {
            if (r.Dir != Direction.ServerToClient) return false;
            if (r.Op is not (AddEntityOp or RemoveEntityOp or AddComponentOp or ComponentUpdateOp or ComponentSetAuthorityChangeOp or CommandRequestOp))
                return false;
            var e = EntityOf(r.Op);
            if (otherPlayers.Contains(e) || clientCreated.Contains(e)) return false;
            // echoes of the client's own PlayerAuth/PlayerMetrics commands are generated live
            if (r.Op is ComponentUpdateOp { ComponentId: PlayerAuthComponent or PlayerMetricsComponent }) return false;
            if (r.Op is CommandRequestOp { ComponentId: 13001 }) return false; // heartbeats are generated live
            return true;
        }

        // Recorded command responses (+ follow-up updates on the same entity right after the response).
        foreach (var (req, resp) in pairs)
        {
            var c = Cmd(req);
            var rop = (CommandResponseOp)resp.Op;
            var key = (c.ComponentId, c.CommandIndex);
            if (_responses.TryGetValue(key, out var existing) && (existing.Status == StatusCode.Success || rop.Status != StatusCode.Success))
                continue;
            var follow = recs.Skip(resp.Index + 1)
                .TakeWhile(r => r.Time - resp.Time < TimeSpan.FromMilliseconds(150))
                .Where(r => r.Dir == Direction.ServerToClient && r.Op is ComponentUpdateOp u && u.EntityId == c.EntityId && IsWorldOp(r))
                .Take(5).Select(r => r.Payload).ToList();
            _responses[key] = new Recorded(rop.Status, rop.Message, rop.Data, follow);
        }

        // Phase: PlayerCreator#1
        var create = pairs.FirstOrDefault(p => Cmd(p.Req).ComponentId == Ids.PlayerCreator);
        if (create.Req is null) throw new InvalidDataException("no PlayerCreator command in this session");
        _createPlayerOps.AddRange(recs.Skip(create.Req.Index + 1).Take(create.Resp.Index - create.Req.Index - 1).Where(IsWorldOp).Select(r => r.Payload));
        _createPlayerResponse = _responses[(Ids.PlayerCreator, Cmd(create.Req).CommandIndex)];

        // Phase: CharacterSpawner#3 (spawn into the world)
        var spawn = pairs.FirstOrDefault(p => Cmd(p.Req).ComponentId == CharacterSpawnerComponent && Cmd(p.Req).CommandIndex == 3);
        if (spawn.Req is null) throw new InvalidDataException("no CharacterSpawner#3 (character spawn) in this session");
        _preSpawnOps.AddRange(recs.Skip(create.Resp.Index + 1).Take(spawn.Req.Index - create.Resp.Index - 1).Where(IsWorldOp).Select(r => r.Payload));
        _spawnResponse = new Recorded(((CommandResponseOp)spawn.Resp.Op).Status, "", ((CommandResponseOp)spawn.Resp.Op).Data, []);
        var end = spawn.Resp.Time + TimeSpan.FromSeconds(_opts.World.WorldSeconds);
        foreach (var r in recs.Skip(spawn.Resp.Index + 1).TakeWhile(r => r.Time <= end).Where(IsWorldOp))
        {
            _spawnOps.Add(r.Payload);
            var e = EntityOf(r.Op);
            if (_tPublic.Contains(e) && r.Op is not CommandRequestOp)
                _publicEntityOps.Add((e, r.Payload, r.Op is ComponentSetAuthorityChangeOp));
            if (r.Op is AddComponentOp { Data.ComponentId: Ids.Position } pos && pos.EntityId == _tAvatarEntity && pos.Data.Data.Length == 36)
                _tSpawnCoords ??= pos.Data.Data[6..36];
        }

        // Server clock (ServerTime#1 response: field 1 = int64 milliseconds).
        if (_responses.TryGetValue((ServerTimeComponent, 1), out var st) && st.Data.Length >= 10)
            _serverTimeBase = BinaryPrimitives.ReadInt64LittleEndian(st.Data.AsSpan(2));
    }

    private static CommandRequestOp Cmd(Rec r) => (CommandRequestOp)r.Op;

    private static long EntityOf(ZfOp op) => op switch
    {
        AddEntityOp a => a.EntityId,
        RemoveEntityOp a => a.EntityId,
        AddComponentOp a => a.EntityId,
        ComponentUpdateOp a => a.EntityId,
        ComponentSetAuthorityChangeOp a => a.EntityId,
        CommandRequestOp a => a.EntityId,
        _ => 0,
    };

    /// <summary>Field 1 string of a schema object: [01 00][01 = has value][int32 len][utf8].</summary>
    private static string? ReadFirstString(byte[] d)
    {
        if (d.Length < 7 || d[0] != 1 || d[1] != 0 || d[2] != 1) return null;
        var len = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(3));
        return len > 0 && 7 + len <= d.Length ? Encoding.UTF8.GetString(d, 7, len) : null;
    }

    // =====================================================================
    //  Connections
    // =====================================================================

    private long AllocateLike(long templateId)
    {
        var digits = templateId.ToString().Length;
        if (!_nextIdByDigits.TryGetValue(digits, out var next))
            next = digits <= 1 ? 1 : 4 * (long)Math.Pow(10, digits - 1);
        while (_usedIds.Contains(next)) next++;
        if (next.ToString().Length != digits) throw new InvalidOperationException($"No free {digits}-digit entity IDs left");
        _usedIds.Add(next);
        _nextIdByDigits[digits] = next + 1;
        return next;
    }

    /// <summary>After AuthWorker: send the recorded login sequence with this connection's IDs.</summary>
    public void OnAuthenticated(ZenFabricRuntime rt, WorkerConnection w)
    {
        var playFabId = w.Session?.PlayFabId ?? AccountStore.NewPlayFabId();
        var map = new Remapper();
        var ids = new Dictionary<long, long>();
        foreach (var id in _tOwned.OrderBy(x => x))
        {
            var n = AllocateLike(id);
            ids[id] = n;
            map.AddId(id, n);
        }
        if (playFabId.Length == _tPlayFabId.Length) map.AddText(_tPlayFabId, playFabId);
        else _log.LogWarning("PlayFab ID {Id} has a different length than the recorded one ({Len}) – not replaced", playFabId, _tPlayFabId.Length);

        var p = new TemplatePlayer
        {
            Worker = w,
            PlayFabId = playFabId,
            Map = map,
            Ids = ids,
            PlayerEntity = ids.GetValueOrDefault(_tPlayerEntity),
            AvatarEntity = ids.GetValueOrDefault(_tAvatarEntity),
        };
        foreach (var t in _tPublic) p.PublicEntities.Add(ids[t]);

        if (_opts.World.RestorePosition && _tSpawnCoords is not null)
        {
            var state = _accounts.GetCharacterState(playFabId);
            if (state is { HasPosition: true })
            {
                map.AddBytes(_tSpawnCoords, Coords(state.PosX, state.PosY, state.PosZ));
                _log.LogInformation("{Player}: spawning at saved position {X:F1} {Y:F1} {Z:F1}", playFabId, state.PosX, state.PosY, state.PosZ);
            }
        }

        w.WorkerEntityId = ids[_tWorker];
        w.WorkerId = playFabId;
        _players[w.Id] = p;
        foreach (var op in _loginOps) rt.SendRaw(w, map.Apply(op));
        _log.LogInformation("Test world: {Worker} logged in as {PlayFabId} (player entity {Player}, avatar {Avatar})",
            w.Display, playFabId, p.PlayerEntity, p.AvatarEntity);
    }

    public void OnDisconnected(ZenFabricRuntime rt, WorkerConnection w)
    {
        if (!_players.Remove(w.Id, out var p)) return;
        foreach (var other in _players.Values)
            if (other.SeenPlayers.Remove(p))
                foreach (var e in p.PublicEntities.Concat(p.Projectiles))
                    rt.Send(other.Worker, new RemoveEntityOp { EntityId = e }, quiet: true);
        _usedIds.ExceptWith(p.Ids.Values);
        _usedIds.UnionWith(_allTemplateIds);
        if (p.LastPosition is { } pos)
        {
            var played = (long)(DateTime.UtcNow - p.Connected).TotalSeconds;
            try
            {
                _accounts.SaveCharacterState(p.PlayFabId, c =>
                {
                    c.PosX = pos[0]; c.PosY = pos[1]; c.PosZ = pos[2]; c.HasPosition = true;
                    c.PlayTimeSeconds += played;
                });
            }
            catch (Exception ex) { _log.LogWarning("Could not save the position of {Player}: {Msg}", p.PlayFabId, ex.Message); }
        }
        _log.LogInformation("Test world: {PlayFabId} left (last position {Pos})", p.PlayFabId,
            p.LastPosition is { } lp ? $"{lp[0]:F1} {lp[1]:F1} {lp[2]:F1}" : "unknown");
    }

    // =====================================================================
    //  Client operations
    // =====================================================================

    /// <summary>true = handled by the test world.</summary>
    public bool Handle(ZenFabricRuntime rt, WorkerConnection w, ZfOp op)
    {
        if (!_players.TryGetValue(w.Id, out var p)) return false;
        switch (op)
        {
            case EntityQueryRequestOp q: Query(rt, p, q); return true;
            case CommandRequestOp c: Command(rt, p, c); return true;
            case CommandResponseOp: return true; // answers to our heartbeats / quest journal requests
            case ComponentUpdateOp u: ClientUpdate(rt, p, u); return true;
            case AddComponentOp: return true;
            case CreateEntityRequestOp c: CreateEntity(rt, p, c); return true;
            case DeleteEntityRequestOp d: DeleteEntity(rt, p, d); return true;
            default: return false;
        }
    }

    private void Query(ZenFabricRuntime rt, TemplatePlayer p, EntityQueryRequestOp q)
    {
        var rec = _queries.GetValueOrDefault(Convert.ToHexString(q.SerializedConstraint)) ?? _firstQuery;
        if (rec is null)
        {
            rt.Send(p.Worker, new EntityQueryResponseOp { RequestId = q.RequestId, Status = StatusCode.Success });
            return;
        }
        var resp = new EntityQueryResponseOp { RequestId = q.RequestId, Status = rec.Status, Message = rec.Message, Results = rec.Results };
        rt.SendRaw(p.Worker, p.Map.Apply(resp.Serialize()));
    }

    private void Command(ZenFabricRuntime rt, TemplatePlayer p, CommandRequestOp c)
    {
        var key = (c.ComponentId, c.CommandIndex);

        if (c.ComponentId == ServerTimeComponent && c.CommandIndex == 1)
        {
            var counter = c.Data.Length >= 6 ? BinaryPrimitives.ReadInt32LittleEndian(c.Data.AsSpan(2)) : 0;
            var data = new byte[16];
            data[0] = 1;
            BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(2), _serverTimeBase + (long)(DateTime.UtcNow - _start).TotalMilliseconds);
            data[10] = 2;
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), counter);
            Respond(rt, p, c, StatusCode.Success, "", data, quiet: true);
            return;
        }

        if (c.ComponentId is PlayerAuthComponent or PlayerMetricsComponent && c.CommandIndex == 1)
        {
            // live server: writes the argument into the component, the command itself times out
            rt.Send(p.Worker, new ComponentUpdateOp { EntityId = p.PlayerEntity, ComponentId = c.ComponentId, Data = c.Data }, quiet: true);
            Respond(rt, p, c, StatusCode.Timeout, "", [], quiet: true);
            return;
        }

        if (c.ComponentId == Ids.PlayerCreator)
        {
            foreach (var op in _createPlayerOps) rt.SendRaw(p.Worker, p.Map.Apply(op));
            Respond(rt, p, c, _createPlayerResponse!.Status, "", p.Map.Apply(_createPlayerResponse.Data));
            foreach (var op in _preSpawnOps) rt.SendRaw(p.Worker, p.Map.Apply(op));
            _log.LogInformation("Test world: {Player} – player entity created ({Ops} ops)", p.PlayFabId, _createPlayerOps.Count + _preSpawnOps.Count);
            return;
        }

        if (c.ComponentId == CharacterSpawnerComponent && c.CommandIndex == 3)
        {
            Respond(rt, p, c, _spawnResponse!.Status, "", p.Map.Apply(_spawnResponse.Data));
            foreach (var op in _spawnOps) rt.SendRaw(p.Worker, p.Map.Apply(op));
            p.Spawned = true;
            _log.LogInformation("Test world: {Player} spawned (avatar {Avatar}, {Ops} world ops)", p.PlayFabId, p.AvatarEntity, _spawnOps.Count);
            if (_opts.World.ShowOtherPlayers)
                foreach (var other in _players.Values.Where(o => o != p && o.Spawned))
                {
                    ShowPlayer(rt, viewer: p, shown: other);
                    ShowPlayer(rt, viewer: other, shown: p);
                }
            return;
        }

        if (_responses.TryGetValue(key, out var rec))
        {
            Respond(rt, p, c, rec.Status, rec.Message, p.Map.Apply(rec.Data));
            foreach (var f in rec.FollowUps)
            {
                // the follow-up belongs to the entity the command was sent to
                var u = (ComponentUpdateOp)ZfOps.Parse(p.Map.Apply(f));
                u.EntityId = c.EntityId;
                rt.Send(p.Worker, u);
            }
            return;
        }

        _log.LogInformation("Test world: no recorded answer for {Comp}#{Idx} on {Entity} – Timeout",
            ComponentCatalog.ShortNameOf(c.ComponentId), c.CommandIndex, c.EntityId);
        Respond(rt, p, c, StatusCode.Timeout, "", []);
    }

    private static void Respond(ZenFabricRuntime rt, TemplatePlayer p, CommandRequestOp c, StatusCode status, string message, byte[] data, bool quiet = false) =>
        rt.Send(p.Worker, new CommandResponseOp
        {
            RequestId = c.RequestId, EntityId = c.EntityId, Status = status, Message = message,
            ComponentId = c.ComponentId, CommandIndex = c.CommandIndex, Data = status == StatusCode.Success ? data : [],
        }, quiet);

    private void ClientUpdate(ZenFabricRuntime rt, TemplatePlayer p, ComponentUpdateOp u)
    {
        if (u.EntityId == p.AvatarEntity && u.ComponentId == Ids.Position && u.Data.Length == 36)
            p.LastPosition = [ReadDouble(u.Data, 8), ReadDouble(u.Data, 18), ReadDouble(u.Data, 28)];

        if (!_opts.World.ShowOtherPlayers) return;
        if (!p.PublicEntities.Contains(u.EntityId) && !p.Projectiles.Contains(u.EntityId)) return;
        foreach (var other in _players.Values)
            if (other.SeenPlayers.Contains(p))
                rt.Send(other.Worker, u, quiet: true);
    }

    private void CreateEntity(ZenFabricRuntime rt, TemplatePlayer p, CreateEntityRequestOp c)
    {
        var id = c.EntityId != 0 ? c.EntityId : _nextProjectileId++;
        p.Projectiles.Add(id);
        rt.Send(p.Worker, new CreateEntityResponseOp { RequestId = c.RequestId, Status = StatusCode.Success, EntityId = id }, quiet: true);
        foreach (var op in EntityOps(id, c.Components, ownerView: true)) rt.Send(p.Worker, op, quiet: true);
        if (!_opts.World.ShowOtherPlayers) return;
        foreach (var other in _players.Values.Where(o => o.SeenPlayers.Contains(p)))
            foreach (var op in EntityOps(id, c.Components, ownerView: false)) rt.Send(other.Worker, op, quiet: true);
    }

    /// <summary>AddEntity + components + authority like the live server does for client-created entities.</summary>
    private static IEnumerable<ZfOp> EntityOps(long id, List<ComponentData> comps, bool ownerView)
    {
        var sets = ComponentCatalog.Sets;
        bool In(uint set, uint comp) => sets.TryGetValue(set, out var s) && s.ComponentIds.Contains(comp);
        yield return new AddEntityOp { EntityId = id };
        foreach (var c in comps.Where(c => !In(SetDefaultServer, c.ComponentId) && !In(SetZSync, c.ComponentId)))
            yield return new AddComponentOp { EntityId = id, Data = c };
        foreach (var (set, auth) in new[] { (SetAuthorityDelegation, false), (SetDefaultServer, false), (SetPosition, ownerView), (SetZSync, ownerView) })
        {
            var members = comps.Where(c => In(set, c.ComponentId)).ToList();
            if (members.Count == 0) continue;
            yield return new ComponentSetAuthorityChangeOp
            {
                EntityId = id, ComponentSetId = set,
                Authority = auth ? Authority.Authoritative : Authority.NotAuthoritative,
                CanonicalData = members,
            };
        }
    }

    private void DeleteEntity(ZenFabricRuntime rt, TemplatePlayer p, DeleteEntityRequestOp d)
    {
        p.Projectiles.Remove(d.EntityId);
        rt.Send(p.Worker, new DeleteEntityResponseOp { RequestId = d.RequestId, EntityId = d.EntityId, Status = StatusCode.Success }, quiet: true);
        rt.Send(p.Worker, new RemoveEntityOp { EntityId = d.EntityId }, quiet: true);
        foreach (var other in _players.Values.Where(o => o.SeenPlayers.Contains(p)))
            rt.Send(other.Worker, new RemoveEntityOp { EntityId = d.EntityId }, quiet: true);
    }

    /// <summary>Sends the character/avatar/head/hand entities of another player, without authority.</summary>
    private void ShowPlayer(ZenFabricRuntime rt, TemplatePlayer viewer, TemplatePlayer shown)
    {
        if (!viewer.SeenPlayers.Add(shown)) return;
        foreach (var (_, payload, isAuthority) in _publicEntityOps)
        {
            var bytes = shown.Map.Apply(payload);
            if (isAuthority) bytes[16] = (byte)Authority.NotAuthoritative; // [int32 op][int64 entity][uint32 set][u8 authority]
            rt.SendRaw(viewer.Worker, bytes);
        }
        _log.LogInformation("Test world: {Viewer} now sees {Shown}", viewer.PlayFabId, shown.PlayFabId);
    }

    // =====================================================================
    //  Tick
    // =====================================================================

    public void Tick(ZenFabricRuntime rt)
    {
        var now = DateTime.UtcNow;
        foreach (var p in _players.Values)
        {
            if (p.PlayerEntity == 0 || now - p.LastHeartbeat < TimeSpan.FromSeconds(30)) continue;
            p.LastHeartbeat = now;
            rt.Send(p.Worker, new CommandRequestOp
            {
                RequestId = _nextServerRequestId++, EntityId = p.PlayerEntity, CallerWorkerEntityId = GameLogicWorkerEntityId,
                ComponentId = Ids.PlayerHeartbeatClient, CommandIndex = 1, Data = [],
            }, quiet: true);
        }
    }

    // =====================================================================
    //  Helpers
    // =====================================================================

    private static double ReadDouble(byte[] d, int offset) => BinaryPrimitives.ReadDoubleLittleEndian(d.AsSpan(offset));

    /// <summary>Coordinates object body: [0100 double x][0200 double y][0300 double z] (30 bytes).</summary>
    private static byte[] Coords(double x, double y, double z)
    {
        var b = new byte[30];
        b[0] = 1; BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(2), x);
        b[10] = 2; BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(12), y);
        b[20] = 3; BinaryPrimitives.WriteDoubleLittleEndian(b.AsSpan(22), z);
        return b;
    }
}

/// <summary>One connected client in the test world.</summary>
public sealed class TemplatePlayer
{
    public required WorkerConnection Worker { get; init; }
    public required string PlayFabId { get; init; }
    public required Remapper Map { get; init; }
    /// <summary>Template entity ID -> this player's entity ID.</summary>
    public required Dictionary<long, long> Ids { get; init; }
    public long PlayerEntity { get; init; }
    public long AvatarEntity { get; init; }
    /// <summary>Character, avatar, head, hands (shown to other players).</summary>
    public HashSet<long> PublicEntities { get; } = [];
    /// <summary>Entities the client created itself (projectiles, effects).</summary>
    public HashSet<long> Projectiles { get; } = [];
    /// <summary>Other players whose entities this client has received.</summary>
    public HashSet<TemplatePlayer> SeenPlayers { get; } = [];
    public bool Spawned { get; set; }
    public double[]? LastPosition { get; set; }
    public DateTime Connected { get; } = DateTime.UtcNow;
    public DateTime LastHeartbeat { get; set; } = DateTime.UtcNow;
}

/// <summary>Same-length byte replacement (entity IDs as int64 and as text, PlayFab ID, coordinates).</summary>
public sealed class Remapper
{
    private readonly List<(byte[] From, byte[] To)> _pairs = [];

    public void AddId(long from, long to)
    {
        var a = new byte[8]; var b = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(a, from);
        BinaryPrimitives.WriteInt64LittleEndian(b, to);
        _pairs.Add((a, b));
        // as text with its int32 length prefix (e.g. PlayerCharacterComponent stores "24438")
        var sa = Encoding.ASCII.GetBytes(from.ToString());
        var sb = Encoding.ASCII.GetBytes(to.ToString());
        if (sa.Length == sb.Length)
        {
            var pa = new byte[4 + sa.Length]; var pb = new byte[4 + sb.Length];
            BinaryPrimitives.WriteInt32LittleEndian(pa, sa.Length); sa.CopyTo(pa, 4);
            BinaryPrimitives.WriteInt32LittleEndian(pb, sb.Length); sb.CopyTo(pb, 4);
            _pairs.Add((pa, pb));
        }
    }

    public void AddText(string from, string to) => AddBytes(Encoding.UTF8.GetBytes(from), Encoding.UTF8.GetBytes(to));

    public void AddBytes(byte[] from, byte[] to)
    {
        if (from.Length != to.Length) throw new ArgumentException("replacement must keep the length");
        _pairs.Add((from, to));
    }

    /// <summary>Returns a patched copy (the input is never modified).</summary>
    public byte[] Apply(byte[] src)
    {
        var dst = (byte[])src.Clone();
        var span = dst.AsSpan();
        foreach (var (from, to) in _pairs.OrderByDescending(p => p.From.Length))
        {
            var pos = 0;
            while (pos <= span.Length - from.Length)
            {
                var i = span[pos..].IndexOf(from);
                if (i < 0) break;
                to.CopyTo(span[(pos + i)..]);
                pos += i + from.Length;
            }
        }
        return dst;
    }
}
