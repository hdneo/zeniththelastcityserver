using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using Microsoft.Extensions.Logging.Abstractions;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;
using ZenithServer.Accounts;
using ZenithServer.Storage;
using ZenithServer.ZenFabric;
using Xunit;

namespace ZenithServer.Tests;

public sealed class NameplateReplicationTests
{
    [Fact]
    public async Task LauncherCaptureRecordsGameplayWithoutLoginPackets()
    {
        await using var realm = new Realm(captureWithLauncherSignIn: true);
        await realm.Start();
        var player = realm.Connect(realm.Accounts.Create("CapturePlayer", null));
        await realm.OnRuntime(rt =>
        {
            var worker = rt.ReadyWorkers.Single(w => w.WorkerEntityId == player.WorkerId);
            rt.Send(worker, new AddComponentOp
            {
                EntityId = player.PlayerId,
                Data = new ComponentData(Ids.PlayerAuthComponent, [42]),
            });
            rt.Send(worker, new ComponentUpdateOp
            {
                EntityId = player.PlayerId,
                ComponentId = CharacterEntities.PublicActorStats,
                Data = EnemyEncounters.HealthUpdate(0).ToArray(),
            });
            return true;
        });

        var operations = realm.CapturedOperations();
        Assert.Contains(operations, op => op is InitWorkerOp);
        Assert.Contains(operations, op => op is ComponentUpdateOp
            { ComponentId: CharacterEntities.PublicActorStats } update && update.EntityId == player.PlayerId);
        Assert.DoesNotContain(operations, op => op is AuthWorkerOp or ProtocolSettingsOp ||
            op is AddComponentOp add && add.Data.ComponentId == Ids.PlayerAuthComponent ||
            op is CommandRequestOp { ComponentId: Ids.PlayerCreator } ||
            op is CommandResponseOp { ComponentId: Ids.PlayerCreator });
    }

    [Fact]
    public async Task IslandPortalsReplayOnlyWhileOpenAndShardsUseClientCoordinates()
    {
        const string area = "combat-island";
        const uint sceneEvent = 4026;
        const uint sceneString = 4042;
        await using var realm = new Realm();
        await realm.Start();
        var player = realm.Connect(realm.Accounts.Create("IslandPlayer", null));
        await realm.Area(player, area);
        var anchorId = await realm.OnRuntime(rt =>
        {
            var worker = rt.ReadyWorkers.Single(w => w.WorkerEntityId == player.WorkerId);
            return EncounterSignals.Create(rt, worker.SharedSpace!.Value, new("combat-island", default)).Id;
        });
        realm.Wait(() => player.Components.ContainsKey((anchorId, Ids.Metadata)));

        await realm.OnRuntime(rt =>
        {
            EncounterSignals.SetCombatPortals(rt, rt.Entities.Get(anchorId)!, open: true);
            return true;
        });
        var joinedDuringCombat = realm.Connect(realm.Accounts.Create("CombatJoiner", null));
        await realm.Area(joinedDuringCombat, area);
        realm.Wait(() => SawEvent(player, EncounterSignals.OpenCombatPortals) &&
            SawEvent(joinedDuringCombat, EncounterSignals.OpenCombatPortals));

        await realm.OnRuntime(rt =>
        {
            var anchor = rt.Entities.Get(anchorId)!;
            EncounterSignals.SetCombatPortals(rt, anchor, open: false);
            EncounterSignals.SetShardProgress(rt, anchor, 1, (7719.987f, -100.73f, 1855.473f));
            EncounterSignals.SendEvent(rt, anchor, "LootChest_Minor");
            return true;
        });

        var joinedAfterClear = realm.Connect(realm.Accounts.Create("ClearedJoiner", null));
        await realm.Area(joinedAfterClear, area);
        realm.Wait(() => SawEvent(player, EncounterSignals.CloseCombatPortals) &&
            SawEvent(joinedDuringCombat, EncounterSignals.CloseCombatPortals) &&
            SawEvent(joinedAfterClear, "LootChest_Minor"));
        Assert.False(SawEvent(joinedAfterClear, EncounterSignals.OpenCombatPortals));
        Assert.False(SawEvent(joinedAfterClear, EncounterSignals.CloseCombatPortals));

        var shard = Assert.Single(player.Updates, update => update.EntityId == anchorId && update.ComponentId == sceneString);
        Assert.Equal("7719.987,-100.73,1855.473", ReadString(shard.Data));

        bool SawEvent(Realm.Client client, string name) => client.Updates.Any(update =>
        {
            if (update.EntityId != anchorId || update.ComponentId != sceneEvent) return false;
            var reader = new SchemaReader(update.Data);
            Assert.Equal(1001u, reader.ReadFieldId());
            return ReadString(reader.ReadBytesSpan()) == name;
        });

        static string? ReadString(ReadOnlySpan<byte> data)
        {
            var reader = new SchemaReader(data);
            Assert.Equal(1u, reader.ReadFieldId());
            return reader.ReadOptionalString();
        }
    }

    [Fact]
    public async Task AreaEntityUpdatesFollowGateTransfersAndStayInsideTheirRealm()
    {
        await using var realm = new Realm();
        await realm.Start();
        var player = realm.Connect(realm.Accounts.Create("Player", null));
        var sameGate = realm.Connect(realm.Accounts.Create("SameGate", null));
        var otherGate = realm.Connect(realm.Accounts.Create("OtherGate", null));
        var otherRealm = realm.Connect(realm.Accounts.Create("OtherRealm", null), "other-realm");

        await realm.Area(player, "grove");
        await realm.Area(sameGate, "grove");
        await realm.Area(otherGate, "trials");
        await realm.Area(otherRealm, "grove");
        var entityId = await realm.OnRuntime(rt =>
        {
            var worker = rt.ReadyWorkers.Single(w => w.WorkerEntityId == player.WorkerId);
            return rt.CreateAreaEntity(worker.SharedSpace!.Value,
                [new(Ids.Position, StandardComponents.Position(0, 0, 0))]).Id;
        });

        async Task Move(int x)
        {
            await realm.OnRuntime(rt =>
            {
                var position = StandardComponents.Position(x, 0, 0);
                rt.ReplaceComponentSnapshot(rt.Entities.Get(entityId)!, Ids.Position, position, position);
                return true;
            });
            foreach (var client in new[] { player, sameGate, otherGate, otherRealm }) client.Flush();
        }

        bool SawPosition(Realm.Client client, int x) =>
            client.Updates.Any(update => update.EntityId == entityId && update.ComponentId == Ids.Position &&
                update.Data.AsSpan().SequenceEqual(StandardComponents.Position(x, 0, 0)));

        await Move(1);
        Assert.True(SawPosition(sameGate, 1));
        Assert.False(SawPosition(otherGate, 1));
        Assert.False(SawPosition(otherRealm, 1));

        await realm.Area(sameGate, "trials");
        await realm.Area(otherGate, "grove");
        await Move(2);
        Assert.Contains(entityId, sameGate.Removed);
        Assert.False(SawPosition(sameGate, 2));
        Assert.Equal(StandardComponents.Position(1, 0, 0), otherGate.Components[(entityId, Ids.Position)]);
        Assert.True(SawPosition(otherGate, 2));
        Assert.False(SawPosition(otherRealm, 2));

        await realm.OnRuntime(rt => { rt.DeleteEntity(entityId, null); return true; });
        otherGate.Flush();
        Assert.Contains(entityId, otherGate.Removed);
    }

    [Fact]
    public async Task NativeCommandsReplicateTitlesToPeersLateJoinersAndReconnectingOwners()
    {
        await using var realm = new Realm();
        await realm.Start();
        var account = realm.Accounts.Create("PublicName", null);
        var character = realm.Accounts.CreateCharacter(account, "ActualName", 3, 0, 0, new Dictionary<uint, string>())!;
        var owner = realm.Connect(account);
        Assert.Equal(StatusCode.ApplicationError, owner.Spawn(character, 99).Status);
        Assert.Equal(StatusCode.Success, owner.Spawn(character, 1).Status);
        realm.Wait(() => owner.CharacterId != 0);
        var entityId = owner.CharacterId;
        Assert.Equal(("ActualName", 1u, "PublicName", "", ""),
            NameplateTests.Credentials(owner.Components[(entityId, Ids.CharacterCredentialsComponent)]));
        CheckRuntime(owner.Components[(entityId, Ids.PlayerCharacterComponent)], 3);
        CheckRuntime(owner.Components[(owner.PlayerId, Ids.PlayerCharacterComponent)], 3);
        CheckName(owner.Components[(entityId, Ids.ActorInfoComponent)], "ActualName");
        var avatar = await realm.OnRuntime(rt => rt.Entities.Entities.Values.Single(e => e.VisibleToWorker == owner.WorkerId && e.EntityType == "PlayerAvatar").Id);
        CheckName(owner.Components[(avatar, Ids.ActorInfoComponent)], "ActualName");

        var peerAccount = realm.Accounts.Create("OtherPublicName", null);
        var peer = realm.Connect(peerAccount);
        await realm.Area(owner, "nameplate-test");
        await realm.Area(peer, "nameplate-test");
        realm.Wait(() => peer.Components.ContainsKey((entityId, Ids.GuildInterfaceComponent)));
        Assert.Contains((entityId, 3503u), peer.Components.Keys);
        Assert.DoesNotContain((entityId, Ids.PlayerAccountPersistenceComponent), peer.Components.Keys);
        Assert.DoesNotContain((entityId, Ids.PlayerWorldPersistenceComponent), peer.Components.Keys);
        Assert.DoesNotContain((entityId, 1015u), peer.Components.Keys);
        Assert.Equal(("ActualName", 1u, "PublicName", "", ""),
            NameplateTests.Credentials(peer.Components[(entityId, Ids.CharacterCredentialsComponent)]));

        Assert.Equal(StatusCode.PermissionDenied, owner.Title("not-earned").Status);
        Assert.Equal(StatusCode.NotFound, peer.Title("explorer", entityId).Status);
        var malformed = new SchemaWriter(); malformed.AddInt32(1, -1);
        Assert.Equal(StatusCode.ApplicationError, owner.Command(entityId, Ids.PlayerWorldPersistenceComponent, 8, malformed.ToArray()).Status);

        // Runtime operator refresh uses the same path for grants, edits and revocations.
        realm.Accounts.GrantTitle(account, "explorer", new("Explorer", "Explore the world", "#AABBCC"));
        await realm.OnRuntime(rt => { realm.Characters.RefreshTitles(rt, account.PlayFabId); return true; });
        realm.Wait(() => owner.Updates.Any(u => u.ComponentId == Ids.PlayerAccountPersistenceComponent));
        Assert.Equal("Explorer", NameplateTests.Titles(owner.Updates.Last(u => u.ComponentId == Ids.PlayerAccountPersistenceComponent).Data, false)["explorer"].Title);
        Assert.Equal(StatusCode.Success, owner.Command(entityId, Ids.CharacterCredentialsComponent, 4, []).Status);
        Assert.Equal(StatusCode.Success, owner.Title("explorer").Status);
        realm.Wait(() => peer.Updates.Any(u => u.ComponentId == Ids.CharacterCredentialsComponent && NameplateTests.TitleDelta(u.Data).Title == "Explorer"));
        Assert.Equal(("Explorer", "#AABBCC"), NameplateTests.TitleDelta(peer.Updates.Last(u => u.ComponentId == Ids.CharacterCredentialsComponent).Data));
        Assert.DoesNotContain(peer.Updates, u => u.ComponentId is Ids.PlayerAccountPersistenceComponent or Ids.PlayerWorldPersistenceComponent);

        // A fresh view must receive the updated snapshot, not just the live delta.
        var late = realm.Connect(realm.Accounts.Create("LatePublicName", null));
        await realm.Area(late, "nameplate-test");
        realm.Wait(() => late.Components.ContainsKey((entityId, Ids.CharacterCredentialsComponent)));
        Assert.Equal(("ActualName", 1u, "PublicName", "Explorer", "#AABBCC"),
            NameplateTests.Credentials(late.Components[(entityId, Ids.CharacterCredentialsComponent)]));
        await realm.Area(late, "elsewhere");
        realm.Wait(() => !late.Components.ContainsKey((entityId, Ids.CharacterCredentialsComponent)));
        await realm.Area(late, "nameplate-test");
        realm.Wait(() => late.Components.ContainsKey((entityId, Ids.CharacterCredentialsComponent)));
        Assert.Equal("Explorer", NameplateTests.Credentials(late.Components[(entityId, Ids.CharacterCredentialsComponent)]).Title);

        var oldWorker = owner.WorkerId;
        owner.Dispose();
        realm.Wait(() => peer.Removed.Contains(entityId));
        Assert.True(await realm.OnRuntime(rt => rt.ReadyWorkers.All(w => w.WorkerEntityId != oldWorker)));
        var reconnected = realm.Connect(account);
        Assert.Equal(StatusCode.Success, reconnected.Spawn(character, 4).Status); // Quest 2.
        realm.Wait(() => reconnected.CharacterId != 0);
        entityId = reconnected.CharacterId;
        CheckRuntime(reconnected.Components[(entityId, Ids.PlayerCharacterComponent)], 1);
        CheckRuntime(reconnected.Components[(reconnected.PlayerId, Ids.PlayerCharacterComponent)], 1);
        Assert.Equal("Explorer", NameplateTests.Credentials(reconnected.Components[(entityId, Ids.CharacterCredentialsComponent)]).Title);
        Assert.Equal("explorer", WorldTitle(reconnected.Components[(entityId, Ids.PlayerWorldPersistenceComponent)]));
        Assert.Equal("Explorer", NameplateTests.Titles(reconnected.Components[(entityId, Ids.PlayerAccountPersistenceComponent)], true)["explorer"].Title);

        await realm.Area(reconnected, "nameplate-test");
        realm.Wait(() => peer.Components.ContainsKey((entityId, Ids.CharacterCredentialsComponent)));
        realm.Accounts.GrantTitle(account, "explorer", new("Veteran Explorer", "", "#123456"));
        await realm.OnRuntime(rt => { realm.Characters.RefreshTitles(rt, account.PlayFabId); return true; });
        realm.Wait(() => peer.Updates.Any(u => u.EntityId == entityId && u.ComponentId == Ids.CharacterCredentialsComponent && NameplateTests.TitleDelta(u.Data).Title == "Veteran Explorer"));
        Assert.Equal(StatusCode.Success, reconnected.Title("").Status);
        realm.Wait(() => peer.Updates.Any(u => u.EntityId == entityId && u.ComponentId == Ids.CharacterCredentialsComponent && NameplateTests.TitleDelta(u.Data).Title == ""));
        Assert.Equal(StatusCode.Success, reconnected.Title("explorer").Status);
        realm.Accounts.RevokeTitle(account, "explorer");
        await realm.OnRuntime(rt => { realm.Characters.RefreshTitles(rt, account.PlayFabId); return true; });
        realm.Wait(() => NameplateTests.TitleDelta(peer.Updates.Last(u => u.EntityId == entityId && u.ComponentId == Ids.CharacterCredentialsComponent).Data).Title == "");
        Assert.Equal(StatusCode.PermissionDenied, reconnected.Title("explorer").Status);
        Assert.Equal("", realm.Accounts.ListCharacters(account).Single().TitleId);
        var snapshot = await realm.OnRuntime(rt => rt.Entities.Get(entityId)!.Components[Ids.CharacterCredentialsComponent].Data);
        Assert.Equal(("", ""), (NameplateTests.Credentials(snapshot).Title, NameplateTests.Credentials(snapshot).Color));
    }

    private static void CheckRuntime(byte[] bytes, uint expected)
    {
        var reader = new SchemaReader(bytes);
        for (uint field = 1; field <= 3; field++) NameplateTests.String(ref reader, field);
        NameplateTests.Field(ref reader, 4);
        Assert.Equal(expected, reader.ReadUInt32());
    }

    private static void CheckName(byte[] bytes, string expected)
    {
        var reader = new SchemaReader(bytes);
        NameplateTests.Field(ref reader, 1); reader.ReadInt64();
        Assert.Equal(expected, NameplateTests.String(ref reader, 2));
    }

    private static string? WorldTitle(byte[] bytes)
    {
        var reader = new SchemaReader(bytes);
        for (uint field = 1; field <= 14; field++) { NameplateTests.Field(ref reader, field); reader.ReadObjectList(); }
        return NameplateTests.String(ref reader, 15);
    }

    private sealed class Realm : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "zenith-nameplate-replication-" + Guid.NewGuid().ToString("N"));
        private readonly List<Client> _clients = [];
        private readonly ZenFabricRuntime _runtime;
        private readonly int _port;
        public AccountStore Accounts { get; }
        public CharacterCommands Characters { get; }

        public Realm(bool captureWithLauncherSignIn = false)
        {
            Directory.CreateDirectory(_directory);
            using var socket = new UdpClient(0);
            _port = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
            var options = new ServerOptions { DataDirectory = _directory };
            options.Auth.AllowUnknownIdentityTokens = false;
            options.Auth.RequireLauncherSignIn = captureWithLauncherSignIn;
            options.ZenFabric.BindAddress = "127.0.0.1";
            options.ZenFabric.Port = _port;
            options.ZenFabric.CapturePackets = captureWithLauncherSignIn;
            options.ZenFabric.ShiftingIslesLayout = 4;
            var storage = new JsonGameStorage(_directory);
            Accounts = new(options, storage, NullLogger<AccountStore>.Instance);
            Characters = new(Accounts, options, new EnemyLootOptions(), TimeProvider.System, NullLogger<CharacterCommands>.Instance);
            var logic = new DefaultGameLogic(options, Characters, NullLogger<DefaultGameLogic>.Instance);
            _runtime = new(options, Accounts, storage, logic, NullLogger<ZenFabricRuntime>.Instance);
        }

        public Task Start() => _runtime.StartAsync(default);

        public ZfOp[] CapturedOperations() =>
            ZfCaptureReader.Read(Directory.GetFiles(Path.Combine(_directory, "logs"), "*.zfcap").Single())
                .Select(record => ZfOps.Parse(record.Payload)).ToArray();

        public Client Connect(Account account, string deployment = "nameplate-realm")
        {
            var session = Accounts.CreateSession(account);
            Accounts.IssueJoinTokens(session, deployment);
            var client = new Client(this, session, _port);
            _clients.Add(client);
            Wait(() => client.WorkerId != 0);
            var response = client.Command(2, Ids.PlayerCreator, Ids.CreatePlayerCommandIndex, []);
            Assert.Equal(StatusCode.Success, response.Status);
            var reader = new SchemaReader(response.Data);
            NameplateTests.Field(ref reader, 1); client.PlayerId = reader.ReadInt64();
            return client;
        }

        public Task Area(Client client, string area) => OnRuntime(rt =>
        {
            rt.SetPlayerArea(rt.ReadyWorkers.Single(w => w.WorkerEntityId == client.WorkerId), area);
            return true;
        });

        public async Task<T> OnRuntime<T>(Func<ZenFabricRuntime, T> action)
        {
            var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _runtime.Post(() => { try { result.SetResult(action(_runtime)); } catch (Exception ex) { result.SetException(ex); } });
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }

        public void Wait(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            do
            {
                foreach (var client in _clients.ToArray()) client.Pump();
                if (condition()) return;
                Thread.Sleep(2);
            } while (timer.Elapsed < TimeSpan.FromSeconds(8));
            throw new TimeoutException("Nameplate replication did not reach the expected state");
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients.ToArray()) client.Dispose();
            await _runtime.StopAsync(default);
            _runtime.Dispose();
            Directory.Delete(_directory, true);
        }

        public sealed class Client : IDisposable
        {
            private readonly Realm _realm;
            private readonly Session _session;
            private readonly NetManager _net;
            private byte[]? _key;
            private long _nextRequest = 1;
            private long _pong;
            private readonly Dictionary<long, CommandResponseOp> _responses = [];
            public Dictionary<(long, uint), byte[]> Components { get; } = [];
            public List<ComponentUpdateOp> Updates { get; } = [];
            public HashSet<long> Removed { get; } = [];
            public long WorkerId { get; private set; }
            public long PlayerId { get; set; }
            public long CharacterId => Components.Where(e => e.Key.Item2 == Ids.Metadata && StandardComponents.ReadMetadata(e.Value) == "PlayerCharacter")
                .Select(e => e.Key.Item1).FirstOrDefault();

            public Client(Realm realm, Session session, int port)
            {
                _realm = realm; _session = session;
                var listener = new EventBasedNetListener();
                _net = new(listener);
                listener.NetworkReceiveEvent += (peer, packet, _, _) =>
                {
                    var op = ZfOps.Parse(ZfCodec.Unframe(packet.GetRemainingBytes(), _key));
                    packet.Recycle();
                    switch (op)
                    {
                        case ProtocolSettingsOp settings:
                            var key = ZfCodec.NewSymmetricKey();
                            Send(new AuthWorkerOp { IdentityToken = session.IdentityToken!, SymmetricKeyParts = ZfCodec.EncryptSymmetricKey(key, settings.Modulus, settings.Exponent) });
                            _key = key;
                            break;
                        case InitWorkerOp init: WorkerId = init.WorkerEntityId; break;
                        case PongOp pong: _pong = pong.RequestId; break;
                        case AddComponentOp add: Components[(add.EntityId, add.Data.ComponentId)] = add.Data.Data; break;
                        case ComponentUpdateOp update:
                            Updates.Add(update);
                            if (update.ComponentId == Ids.PlayerCharacterComponent) Components[(update.EntityId, update.ComponentId)] = update.Data;
                            break;
                        case RemoveEntityOp remove:
                            Removed.Add(remove.EntityId);
                            foreach (var entry in Components.Keys.Where(k => k.Item1 == remove.EntityId).ToArray()) Components.Remove(entry);
                            break;
                        case CommandResponseOp response: _responses[response.RequestId] = response; break;
                    }
                };
                Assert.True(_net.Start());
                _net.Connect("127.0.0.1", port, session.JoinToken!);
            }

            public void Pump() => _net.PollEvents();
            private void Send(ZfOp op) => _net.FirstPeer.Send(ZfCodec.Frame(op, _key), DeliveryMethod.ReliableOrdered);
            public void Flush()
            {
                var id = _nextRequest++;
                Send(new PingOp { RequestId = id });
                _realm.Wait(() => _pong == id);
            }
            public CommandResponseOp Command(long entity, uint component, uint command, byte[] data)
            {
                var id = _nextRequest++;
                Send(new CommandRequestOp { RequestId = id, EntityId = entity, ComponentId = component, CommandIndex = command, Data = data });
                _realm.Wait(() => _responses.ContainsKey(id));
                return _responses[id];
            }

            public CommandResponseOp Title(string id, long? entity = null)
            {
                var writer = new SchemaWriter(); writer.AddString(1, id);
                return Command(entity ?? CharacterId, Ids.PlayerWorldPersistenceComponent, 8, writer.ToArray());
            }

            public CommandResponseOp Spawn(StoredCharacter character, uint platform)
            {
                var writer = new SchemaWriter();
                writer.AddString(1, _session.PlayFabId); writer.AddString(2, character.Id);
                writer.AddUInt32(6, character.Type); writer.AddString(9, "DPS");
                writer.AddString(3, "SpoofedName"); writer.AddUInt32(4, platform);
                writer.AddString(5, null); writer.AddUInt64(7, 0);
                writer.AddString(8, "SpoofedStoreName"); writer.AddString(10, null); writer.AddString(11, null);
                writer.AddEmptyList(12); writer.AddEmptyList(13);
                writer.AddString(14, _session.SessionTicket); writer.AddEmptyOption(15);
                var response = Command(4, Ids.CharacterSpawnerComponent, 3, writer.ToArray());
                if (response.Status == StatusCode.Success)
                    _realm.Wait(() => Updates.Any(u => u.EntityId == PlayerId && u.ComponentId == Ids.PlayerWorldComponent));
                return response;
            }

            public void Dispose() { _net.Stop(); _realm._clients.Remove(this); }
        }
    }
}
