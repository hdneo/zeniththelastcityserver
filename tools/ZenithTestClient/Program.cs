using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteNetLib;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

// =====================================================================================
//  ZenithTestClient – replays the connection flow of the real client:
//    1. Skywave  POST {skywave}/loginrift            -> sessionTicket, authToken, playFabId
//    2. Nexus    GET  {nexus}/api/realm/list         -> workerHost/workerPort
//    3. Nexus    POST {nexus}/api/realm/join         -> joinToken, identityToken
//    4. UDP      LiteNetLib Connect(key = joinToken)
//               <- ProtocolSettings (RSA)  -> AuthWorker (encrypted key) <- InitWorker
//    5. EntityQuery(PlayerCreator) -> CommandRequest PlayerCreator.CreatePlayer
//
//  With --template <capture folder or .zfcap> (server test world) step 5 is replaced by the flow of the
//  real game, using the client requests recorded in that capture:
//    EntityQuery(LoginSystem) -> LoginSystem#1 -> PlayerCreator#1 -> CharacterSpawner#1 (character list)
//    -> CharacterSpawner#3 (spawn) -> authority over the avatar -> movement updates + ServerTime#1
//  Start two clients with different --user values to check that players see each other.
//
//  Usage:
//    dotnet run --project tools/ZenithTestClient -- [--nexus URL] [--skywave URL] [--user ID] [--seconds N] [--insecure]
//                                                   [--template PATH] [--session N]
//  Default: http://127.0.0.1 for both.
// =====================================================================================

string nexus = "http://127.0.0.1", skywave = "", user = "testclient-" + Environment.MachineName;
var seconds = 10;
var insecure = false;
string? template = null;
var templateSession = 1;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--nexus": nexus = args[++i].TrimEnd('/'); break;
        case "--skywave": skywave = args[++i].TrimEnd('/'); break;
        case "--user": user = args[++i]; break;
        case "--seconds": seconds = int.Parse(args[++i]); break;
        case "--insecure": insecure = true; break;
        case "--template": template = args[++i]; break;
        case "--session": templateSession = int.Parse(args[++i]); break;
    }
}
if (skywave == "") skywave = nexus + "/api/game";

var handler = new HttpClientHandler();
if (insecure) handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
http.DefaultRequestHeaders.Add("X-Zenith-Client-Version", "testclient");

// ---- 1. Skywave ----
Step("Skywave loginrift");
http.DefaultRequestHeaders.Authorization = new("Bearer", "be4ba5c7-4314-48c6-8b97-9991cae08c51");
var login = await PostJson($"{skywave}/loginrift", new { code = "testclient", user_id = user, version = "testclient", ps5 = false });
var authToken = login["authToken"]?.ToString() ?? "";
var sessionTicket = login["sessionTicket"]?.ToString() ?? "";
var playFabId = login["playFabId"]?.ToString() ?? "";
Console.WriteLine($"   playFabId={playFabId} success={login["success"]}");

// ---- 2. Realm list ----
Step("Realm list");
http.DefaultRequestHeaders.Authorization = new("Bearer", authToken);
var realms = JsonNode.Parse(await http.GetStringAsync($"{nexus}/api/realm/list/prod-build40"))!.AsObject();
var (realmId, realm) = realms.First();
var host = realm!["workerHost"]!.ToString();
var port = realm["workerPort"]!.GetValue<int>();
Console.WriteLine($"   {realms.Count} realm(s), using '{realmId}' -> {host}:{port}");

// ---- 3. Join ----
Step("Realm join");
var join = await PostJson($"{nexus}/api/realm/join", new { projectId = "beta_mexico_eight_889", playFabId, deploymentId = realmId, titleId = "4BB7B", token = sessionTicket });
var joinToken = join["joinToken"]?.ToString() ?? "";
var identityToken = join["identityToken"]?.ToString() ?? "";
Console.WriteLine($"   joinToken={Short(joinToken)} identityToken={Short(identityToken)}");

// ---- 4. ZenFabric ----
Step($"ZenFabric UDP {host}:{port}");
byte[]? key = null;
var reqId = 1L;
long playerCreator = 0;
var done = false;
var ok = new HashSet<string>();
var listener = new EventBasedNetListener();
var net = new NetManager(listener) { DisconnectTimeout = 30000 };

var world = template is null ? null : new WorldFlow(template, templateSession, playFabId);
var quiet = world is not null;

void Send(NetPeer p, ZfOp op)
{
    if (!quiet || op is not (ComponentUpdateOp or PingOp or CommandRequestOp { ComponentId: 5011 })) Console.WriteLine($"   -> {OpDescriber.Summary(op)}");
    p.Send(ZfCodec.Frame(op, key), DeliveryMethod.ReliableOrdered);
}

listener.PeerConnectedEvent += p => Console.WriteLine($"   connected to {p.EndPoint}");
listener.PeerDisconnectedEvent += (p, info) => { Console.WriteLine($"   disconnected: {info.Reason}"); done = true; };
listener.NetworkReceiveEvent += (peer, reader, ch, dm) =>
{
    var payload = ZfCodec.Unframe(reader.GetRemainingBytes(), key);
    reader.Recycle();
    var op = ZfOps.Parse(payload);
    if (!quiet) Console.WriteLine($"   <- {OpDescriber.Summary(op)}");
    if (world is not null && op is not ProtocolSettingsOp)
    {
        if (op is InitWorkerOp) ok.Add("InitWorker");
        foreach (var o in world.OnReceive(op, ref reqId)) Send(peer, o);
        return;
    }
    switch (op)
    {
        case ProtocolSettingsOp ps:
            ok.Add("ProtocolSettings");
            var newKey = ZfCodec.NewSymmetricKey();
            Send(peer, new AuthWorkerOp { IdentityToken = identityToken, SymmetricKeyParts = ZfCodec.EncryptSymmetricKey(newKey, ps.Modulus, ps.Exponent) });
            key = newKey; // encrypted from now on (like Connection.OnNetworkReceive in the client)
            break;
        case InitWorkerOp:
            ok.Add("InitWorker");
            Send(peer, new PingOp { RequestId = reqId++ });
            // QueryConstraint with component_constraint = PlayerCreator (13000)
            var q = new SchemaWriter();
            for (uint f = 1; f <= 7; f++) q.AddEmptyOption(f);
            q.AddUInt32(8, Ids.PlayerCreator, isOption: true);
            q.AddEmptyList(9); q.AddEmptyList(10); q.AddEmptyOption(11); q.AddEmptyOption(12);
            Send(peer, new EntityQueryRequestOp { RequestId = reqId++, SerializedConstraint = q.ToArray() });
            break;
        case PongOp: ok.Add("Pong"); break;
        case EntityQueryResponseOp r:
            ok.Add("EntityQuery");
            playerCreator = r.Results.FirstOrDefault()?.EntityId ?? 0;
            if (playerCreator != 0)
            {
                var a = new SchemaWriter();
                a.AddBytes(1, "testclient"u8.ToArray());
                Send(peer, new CommandRequestOp { RequestId = reqId++, EntityId = playerCreator, ComponentId = Ids.PlayerCreator, CommandIndex = Ids.CreatePlayerCommandIndex, Data = a.ToArray() });
            }
            break;
        case CommandResponseOp cr when cr.ComponentId == Ids.PlayerCreator:
            ok.Add("CreatePlayer:" + cr.Status);
            break;
    }
};

net.Start();
net.Connect(host, port, joinToken);
var until = DateTime.UtcNow.AddSeconds(seconds);
while (!done && DateTime.UtcNow < until)
{
    net.PollEvents();
    if (world is not null && net.FirstPeer is { } fp)
        foreach (var o in world.OnTick(ref reqId)) Send(fp, o);
    Thread.Sleep(5);
}
net.Stop();

Step("Result");
if (world is not null)
{
    world.Report();
    return world.Success ? 0 : 1;
}
foreach (var s in new[] { "ProtocolSettings", "InitWorker", "Pong", "EntityQuery", "CreatePlayer:Success" })
    Console.WriteLine($"   [{(ok.Contains(s) ? "OK" : "--")}] {s}");
return ok.Contains("CreatePlayer:Success") ? 0 : 1;

async Task<JsonObject> PostJson(string url, object body)
{
    var resp = await http.PostAsJsonAsync(url, body);
    var text = await resp.Content.ReadAsStringAsync();
    Console.WriteLine($"   POST {url} -> {(int)resp.StatusCode}");
    return JsonNode.Parse(text) as JsonObject ?? new JsonObject();
}

static void Step(string s) => Console.WriteLine($"\n== {s}");
static string Short(string s) => s.Length <= 12 ? s : s[..12] + "…";

/// <summary>Real login flow against the server test world, with the client requests of a capture.</summary>
sealed class WorldFlow
{
    private readonly Dictionary<(uint, uint), CommandRequestOp> _recorded = new();
    private readonly byte[] _query;
    private readonly string _templatePlayFabId, _playFabId;
    private readonly Dictionary<long, string> _types = new();
    private readonly HashSet<long> _authoritativeZSync = [];
    private readonly Dictionary<string, int> _counts = new();
    private readonly List<string> _checks = [];
    private long _avatar, _player;
    private DateTime _spawnedAt, _nextMove, _nextTime;
    private int _moves, _timeAnswers, _otherAvatars, _otherMoves;
    private double[] _pos = [0, 0, 0];
    private bool _workerIdOk;

    public bool Success => _checks.Count(c => c.StartsWith("[OK]")) == _checks.Count && _checks.Count > 0;

    public WorldFlow(string template, int session, string playFabId)
    {
        var file = File.Exists(template) ? template : Path.Combine(template, "zenfabric.zfcap");
        byte[]? query = null;
        foreach (var r in ZfCaptureReader.Read(file))
        {
            if (r.SessionId != session || r.Direction != Direction.ClientToServer) continue;
            if (!ZfOps.TryParse(r.Payload, out var op, out _)) continue;
            if (op is CommandRequestOp c) _recorded.TryAdd((c.ComponentId, c.CommandIndex), c);
            if (op is EntityQueryRequestOp q) query ??= q.SerializedConstraint;
        }
        _query = query ?? [];
        var login = _recorded[(2018, 1)];
        _templatePlayFabId = System.Text.Encoding.UTF8.GetString(login.Data, 7, login.Data.Length - 7);
        _playFabId = playFabId;
        Console.WriteLine($"   template: {_recorded.Count} recorded command types, recorded player {_templatePlayFabId}");
    }

    private CommandRequestOp Req(uint comp, uint idx, long entity, ref long reqId)
    {
        var rec = _recorded[(comp, idx)];
        // the recorded arguments contain the recorded PlayFab ID – use ours (same length)
        var data = (byte[])rec.Data.Clone();
        var from = System.Text.Encoding.ASCII.GetBytes(_templatePlayFabId);
        var to = System.Text.Encoding.ASCII.GetBytes(_playFabId);
        if (from.Length == to.Length)
            for (var i = data.AsSpan().IndexOf(from); i >= 0; i = data.AsSpan().IndexOf(from))
                to.CopyTo(data, i);
        return new CommandRequestOp { RequestId = reqId++, EntityId = entity, ComponentId = comp, CommandIndex = idx, Data = data };
    }

    public IEnumerable<ZfOp> OnReceive(ZfOp op, ref long reqId)
    {
        var list = new List<ZfOp>();
        var name = op.Code.ToString();
        _counts[name] = _counts.GetValueOrDefault(name) + 1;
        switch (op)
        {
            case InitWorkerOp iw:
                Console.WriteLine($"   <- InitWorker (worker entity {iw.WorkerEntityId})");
                list.Add(new EntityQueryRequestOp { RequestId = reqId++, SerializedConstraint = _query });
                break;
            case AddComponentOp { Data.ComponentId: 60 } wc:
                _workerIdOk = System.Text.Encoding.UTF8.GetString(wc.Data.Data).Contains(_playFabId);
                break;
            case AddComponentOp { Data.ComponentId: Ids.Metadata } md:
                var type = StandardComponents.ReadMetadata(md.Data.Data) ?? "";
                _types[md.EntityId] = type;
                break;
            case ComponentSetAuthorityChangeOp { ComponentSetId: 60002, Authority: Authority.Authoritative } a:
                _authoritativeZSync.Add(a.EntityId);
                break;
            case ComponentUpdateOp { ComponentId: Ids.Position } pu when _avatar != 0 && pu.EntityId != _avatar && _types.GetValueOrDefault(pu.EntityId) == "PlayerAvatar":
                _otherMoves++;
                break;
            case EntityQueryResponseOp q:
                var ls = q.Results.FirstOrDefault()?.EntityId ?? 0;
                Console.WriteLine($"   <- EntityQueryResponse: {q.Results.Count} entity (LoginSystem {ls})");
                list.Add(Req(2018, 1, ls, ref reqId));
                break;
            case CommandResponseOp r:
                if (r.ComponentId != 5011) Console.WriteLine($"   <- {OpDescriber.Summary(r)}");
                switch ((r.ComponentId, r.CommandIndex))
                {
                    case (2018, 1):
                        list.Add(Req(13000, 1, _recorded[(13000, 1)].EntityId, ref reqId)); break;
                    case (13000, 1):
                        _player = r.Data.Length >= 10 ? BitConverter.ToInt64(r.Data, 2) : 0;
                        _checks.Add($"[{(_player != 0 ? "OK" : "--")}] player entity created ({_player})");
                        list.Add(Req(2010, 1, _recorded[(2010, 1)].EntityId, ref reqId)); break;
                    case (2010, 1):
                        _checks.Add($"[{(r.Data.Length > 1000 ? "OK" : "--")}] character list received ({r.Data.Length} bytes)");
                        list.Add(Req(2010, 3, _recorded[(2010, 3)].EntityId, ref reqId)); break;
                    case (2010, 3):
                        _spawnedAt = DateTime.UtcNow;
                        _nextMove = _spawnedAt.AddSeconds(1);
                        break;
                    case (5011, 1):
                        if (r.Status == StatusCode.Success) _timeAnswers++; break;
                }
                break;
        }
        return list;
    }

    public IEnumerable<ZfOp> OnTick(ref long reqId)
    {
        var list = new List<ZfOp>();
        if (_spawnedAt == default || DateTime.UtcNow < _nextMove) return list;
        if (_avatar == 0)
        {
            _avatar = _authoritativeZSync.FirstOrDefault(e => _types.GetValueOrDefault(e) == "PlayerAvatar");
            if (_avatar == 0) return list;
            Console.WriteLine($"   own avatar: {_avatar} (client has ZSync authority)");
        }
        // walk forward and jump: Position update (field 1 = coordinates object of 3 doubles)
        _nextMove = DateTime.UtcNow.AddMilliseconds(100);
        _moves++;
        _pos = [_pos[0] + 0.5, Math.Abs(Math.Sin(_moves / 3.0)) * 2, _pos[2]];
        var w = new SchemaWriter();
        var c = new SchemaWriter();
        c.AddDouble(1, _pos[0]); c.AddDouble(2, _pos[1]); c.AddDouble(3, _pos[2]);
        w.AddObject(1, c);
        list.Add(new ComponentUpdateOp { EntityId = _avatar, ComponentId = Ids.Position, Data = w.ToArray() });
        if (DateTime.UtcNow >= _nextTime)
        {
            _nextTime = DateTime.UtcNow.AddSeconds(1);
            var t = new SchemaWriter();
            t.AddInt32(1, _moves);
            list.Add(new CommandRequestOp { RequestId = reqId++, EntityId = _player, ComponentId = 5011, CommandIndex = 1, Data = t.ToArray() });
        }
        return list;
    }

    public void Report()
    {
        _checks.Insert(0, $"[{(_workerIdOk ? "OK" : "--")}] worker entity carries our PlayFab ID ({_playFabId})");
        _checks.Add($"[{(_spawnedAt != default ? "OK" : "--")}] character spawned");
        _checks.Add($"[{(_avatar != 0 ? "OK" : "--")}] authority over own avatar {_avatar} (movement is client-side)");
        _checks.Add($"[{(_types.Count > 50 ? "OK" : "--")}] world entities received ({_types.Count} with metadata, {_counts.GetValueOrDefault("AddEntity")} AddEntity)");
        _checks.Add($"[{(_timeAnswers > 0 ? "OK" : "--")}] server clock answers ({_timeAnswers}), {_moves} movement updates sent");
        foreach (var c in _checks) Console.WriteLine("   " + c);
        _otherAvatars = _types.Count(t => t.Value == "PlayerAvatar" && t.Key != _avatar);
        Console.WriteLine($"   other players: {_otherAvatars} avatar(s) seen, {_otherMoves} movement updates received");
        Console.WriteLine("   received: " + string.Join(", ", _counts.OrderByDescending(k => k.Value).Select(k => $"{k.Key} {k.Value}")));
    }
}
