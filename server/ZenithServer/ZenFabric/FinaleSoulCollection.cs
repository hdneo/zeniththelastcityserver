using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal sealed class FinaleSoulCollection
{
    public const string OrbPrefab = "collectevent_orb-Reimagined-01";
    private const int PickupRange = 6;
    private const int DepositAnimationMs = 1000;
    private readonly Dictionary<long, Orb> _orbs = [];
    private readonly (float X, float Y, float Z) _collector;
    private readonly float _orbDepositRadius;
    private readonly bool _raisedCup;
    private readonly int _total;

    private sealed record Orb(StoredEntity Entity, (float X, float Y, float Z) Spawn)
    {
        public long Holder { get; set; }
        public long Grabber { get; set; }
        public long RemoveAt { get; set; }
        public (double X, double Y, double Z)? HeldPosition { get; set; }
        public bool TouchedCup { get; set; }
    }

    public int Collected { get; private set; }
    public bool AllDeposited => Collected == _total;
    public bool Complete => _orbs.Count == 0;

    public FinaleSoulCollection(ZenFabricRuntime rt, (string Realm, string Area) space,
        IslandFinales.Collection definition, long now)
    {
        _collector = definition.Collector;
        _orbDepositRadius = definition.OrbDepositRadius;
        _raisedCup = definition.OrbDepositRadius > 1.5f;
        _total = definition.Orbs.Length;
        foreach (var position in definition.Orbs)
        {
            var ownable = new SchemaWriter();
            ownable.AddEmptyList(1);
            var item = CharacterEntities.Item("", "", 0, 0, 0, 0, level: 0, rarity: 0);
            var entity = rt.CreateAreaEntity(space,
            [
                new(Ids.Metadata, StandardComponents.Metadata(OrbPrefab)),
                new(Ids.Position, StandardComponents.Position(position.X, position.Y, position.Z)),
                new(Ids.AuthorityDelegation, EnemyLoot.TransformAuthority(0)),
                new(3016, [1, 0, 0, 2, 0, 0]),
                new(Ids.ZSyncComponent, CharacterEntities.ZSyncSnapshot(position, 0, timestamp: now / 1000d)),
                new(StarterWeapons.Grabbable, EnemyLoot.GrabState(0)),
                new(StarterWeapons.Item, StarterWeapons.ItemSnapshot(item, spawnedByPlayer: false, cannotBeClaimed: true)),
                new(StarterWeapons.Ownable, ownable.ToArray()),
                new(EnemyLoot.Ownership, []),
            ]);
            _orbs.Add(entity.Id, new(entity, position));
        }
    }

    public bool Contains(long id) => _orbs.ContainsKey(id);

    public void UpdateHeldPosition(long id, EnemyEncounters.Player player, (double X, double Y, double Z) position)
    {
        if (!_orbs.TryGetValue(id, out var orb) || orb.Holder != player.WorkerId || orb.RemoveAt != 0) return;
        orb.HeldPosition = position;
        // Position updates can enter and leave the open cup between collection ticks.
        if (_raisedCup && OrbAtCollector(position, player.Position)) orb.TouchedCup = true;
    }

    public bool CanTransfer(long id, EnemyEncounters.Player player, bool release) =>
        _orbs.TryGetValue(id, out var orb) &&
        (orb.Holder == player.WorkerId || !release && orb.Holder == 0 && Near(player.Position, orb.Spawn, PickupRange));

    public bool TryGrab(ZenFabricRuntime rt, long id, EnemyEncounters.Player player, long grabber, long now)
    {
        if (!_orbs.TryGetValue(id, out var orb)) return false;
        if (grabber == 0)
        {
            if (orb.Holder != player.WorkerId) return false;
            if (orb.RemoveAt != 0) return true;
            if (AtCollector(orb, player, 5)) Deposit(rt, orb, now);
            else Release(rt, orb, now);
            return true;
        }

        if (orb.RemoveAt != 0) return false;
        if (orb.Holder == player.WorkerId && orb.Grabber == grabber) return true;
        if (orb.Holder != 0 || !Near(player.Position, orb.Spawn, PickupRange) ||
            _orbs.Values.Any(other => other.RemoveAt == 0 && other.Holder == player.WorkerId && other.Grabber == grabber))
            return false;

        orb.Holder = player.WorkerId;
        orb.Grabber = grabber;
        rt.ReplaceComponentSnapshot(orb.Entity, StarterWeapons.Grabbable,
            EnemyLoot.GrabState(player.CharacterId, player.WorkerId, grabber, shared: true),
            EnemyLoot.GrabState(player.CharacterId, player.WorkerId, grabber, updateOnly: true));
        SetTransformOwner(rt, orb, player.WorkerId, orb.Spawn, now);
        return true;
    }

    public void Tick(ZenFabricRuntime rt, IReadOnlyDictionary<long, EnemyEncounters.Player> players, long now)
    {
        foreach (var orb in _orbs.Values.Where(orb => orb.Holder != 0).ToArray())
        {
            if (orb.RemoveAt != 0)
            {
                if (now < orb.RemoveAt) continue;
                _orbs.Remove(orb.Entity.Id);
                rt.DeleteEntity(orb.Entity.Id, null);
            }
            else if (!players.TryGetValue(orb.Holder, out var player)) Release(rt, orb, now);
            else if (AtCollector(orb, player, 3)) Deposit(rt, orb, now);
        }
    }

    private bool AtCollector(Orb orb, EnemyEncounters.Player player, int playerRange) =>
        orb.TouchedCup || Near(player.Position, _collector, playerRange) ||
        orb.HeldPosition is { } position && OrbAtCollector(position, player.Position);

    private bool OrbAtCollector((double X, double Y, double Z) position, (double X, double Y, double Z) holder)
    {
        if (!_raisedCup) return Near(holder, _collector, PickupRange) && Near(position, _collector, _orbDepositRadius);

        var dx = position.X - _collector.X;
        var dz = position.Z - _collector.Z;
        var holderX = holder.X - _collector.X;
        var holderZ = holder.Z - _collector.Z;
        return dx * dx + dz * dz <= _orbDepositRadius * _orbDepositRadius &&
            Math.Abs(position.Y - _collector.Y) <= _orbDepositRadius &&
            holderX * holderX + holderZ * holderZ <= PickupRange * PickupRange &&
            Math.Abs(holder.Y - _collector.Y) <= _orbDepositRadius + 5;
    }

    private void Deposit(ZenFabricRuntime rt, Orb orb, long now)
    {
        orb.RemoveAt = now + DepositAnimationMs;
        Collected++;
        var authority = EnemyLoot.TransformAuthority(0);
        rt.ReplaceComponentSnapshot(orb.Entity, Ids.AuthorityDelegation, authority, authority);
        var deposit = new SchemaWriter();
        deposit.AddObject(1001, collected =>
        {
            collected.AddObject(1, location =>
            {
                location.AddObject(1, absolute => CharacterEntities.IntAbsolute(absolute, _collector.X, _collector.Y, _collector.Z));
                for (uint field = 2; field <= 9; field++) location.AddEmptyOption(field);
            });
            collected.AddEntityId(2, orb.Entity.Id);
        });
        rt.ReplaceComponentSnapshot(orb.Entity, StarterWeapons.Grabbable, EnemyLoot.GrabState(0), deposit.ToArray());
    }

    private static void Release(ZenFabricRuntime rt, Orb orb, long now)
    {
        orb.Holder = orb.Grabber = 0;
        orb.HeldPosition = null;
        orb.TouchedCup = false;
        rt.ReplaceComponentSnapshot(orb.Entity, StarterWeapons.Grabbable, EnemyLoot.GrabState(0),
            EnemyLoot.GrabState(0, updateOnly: true));
        var position = StandardComponents.Position(orb.Spawn.X, orb.Spawn.Y, orb.Spawn.Z);
        rt.ReplaceComponentSnapshot(orb.Entity, Ids.Position, position, position);
        SetTransformOwner(rt, orb, 0, orb.Spawn, now);
    }

    private static void SetTransformOwner(ZenFabricRuntime rt, Orb orb, long worker,
        (float X, float Y, float Z) position, long now)
    {
        var sync = CharacterEntities.ZSyncSnapshot(position, worker, timestamp: now / 1000d);
        rt.ReplaceComponentSnapshot(orb.Entity, Ids.ZSyncComponent, sync, sync);
        var authority = EnemyLoot.TransformAuthority(worker);
        rt.ReplaceComponentSnapshot(orb.Entity, Ids.AuthorityDelegation, authority, authority);
    }

    public void Remove(ZenFabricRuntime rt)
    {
        foreach (var id in _orbs.Keys) rt.DeleteEntity(id, null);
        _orbs.Clear();
    }

    private static bool Near((double X, double Y, double Z) player, (float X, float Y, float Z) point, double radius)
    {
        var dx = player.X - point.X;
        var dy = player.Y - point.Y;
        var dz = player.Z - point.Z;
        return dx * dx + dy * dy + dz * dz <= radius * radius;
    }
}
