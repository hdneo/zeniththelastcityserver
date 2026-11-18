using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal sealed class FinaleSoulCollection
{
    public const string OrbPrefab = "collectevent_orb-Reimagined-01";
    private const int PickupRange = 6;
    private const int DepositAnimationMs = 1000;
    private const int ReturnDelayMs = 15000;
    private const int LostGripDelayMs = 5000;
    private readonly Dictionary<long, Orb> _orbs = [];
    private readonly (string Realm, string Area) _space;
    private readonly (float X, float Y, float Z) _collector;
    private readonly float _orbDepositRadius;
    private readonly float _returnBelowY;
    private readonly bool _raisedCup;
    private readonly int _total;

    private sealed record Orb(StoredEntity Entity, (float X, float Y, float Z) Spawn)
    {
        public long Holder { get; set; }
        public long Grabber { get; set; }
        public long RemoveAt { get; set; }
        public long ReturnAt { get; set; }
        public long LastHeldUpdateAt { get; set; }
        public (double X, double Y, double Z)? HeldPosition { get; set; }
        public (float X, float Y, float Z) RestingPosition { get; set; } = Spawn;
        public bool TouchedCup { get; set; }
    }

    public int Collected { get; private set; }
    public bool AllDeposited => Collected == _total;
    public bool Complete => _orbs.Count == 0;

    public FinaleSoulCollection(ZenFabricRuntime rt, (string Realm, string Area) space,
        IslandFinales.Collection definition, long now)
    {
        _space = space;
        _collector = definition.Collector;
        _orbDepositRadius = definition.OrbDepositRadius;
        _raisedCup = definition.OrbDepositRadius > 1.5f;
        _total = definition.Orbs.Length;
        _returnBelowY = definition.Orbs.Select(position => position.Y).Append(_collector.Y).Min() - 16;
        foreach (var position in definition.Orbs) SpawnOrb(rt, position, now);
    }

    private void SpawnOrb(ZenFabricRuntime rt, (float X, float Y, float Z) position, long now)
    {
        var ownable = new SchemaWriter();
        ownable.AddEmptyList(1);
        var item = CharacterEntities.Item("", "", 0, 0, 0, 0, level: 0, rarity: 0);
        var entity = rt.CreateAreaEntity(_space,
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

    public bool Contains(long id) => _orbs.ContainsKey(id);

    public void UpdateHeldPosition(long id, EnemyEncounters.Player player, (double X, double Y, double Z) position)
    {
        if (!_orbs.TryGetValue(id, out var orb) || orb.Holder != player.WorkerId || orb.RemoveAt != 0) return;
        // Ignore an old pose still queued at the spawn point or a transient detached-hand pose.
        if (!Near(player.Position, position, PickupRange + 2)) return;
        orb.HeldPosition = position;
        orb.LastHeldUpdateAt = Environment.TickCount64;
        // Position updates can enter and leave the open cup between collection ticks.
        if (_raisedCup && OrbAtCollector(position, player.Position)) orb.TouchedCup = true;
    }

    public bool CanTransfer(long id, EnemyEncounters.Player player, bool release) =>
        _orbs.TryGetValue(id, out var orb) &&
        (orb.Holder == player.WorkerId || !release && orb.Holder == 0 && Near(player.Position, orb.RestingPosition, PickupRange));

    public bool TryGrab(ZenFabricRuntime rt, long id, EnemyEncounters.Player player, long grabber, long now)
    {
        if (!_orbs.TryGetValue(id, out var orb)) return false;
        if (grabber == 0)
        {
            if (orb.Holder != player.WorkerId) return false;
            if (orb.RemoveAt != 0) return true;
            if (AtCollector(orb, player, 5)) Deposit(rt, orb, now);
            else Release(rt, orb, player.Position, now);
            return true;
        }

        if (orb.RemoveAt != 0) return false;
        if (orb.Holder == player.WorkerId && orb.Grabber == grabber) return true;
        if (orb.Holder != 0 || !Near(player.Position, orb.RestingPosition, PickupRange) ||
            _orbs.Values.Any(other => other.RemoveAt == 0 && other.Holder == player.WorkerId && other.Grabber == grabber))
            return false;

        orb.Holder = player.WorkerId;
        orb.Grabber = grabber;
        orb.ReturnAt = 0;
        orb.LastHeldUpdateAt = now;
        SetTransformOwner(rt, orb, player.WorkerId, orb.RestingPosition, now);
        rt.ReplaceComponentSnapshot(orb.Entity, StarterWeapons.Grabbable,
            EnemyLoot.GrabState(player.CharacterId, player.WorkerId, grabber, shared: true),
            EnemyLoot.GrabState(player.CharacterId, player.WorkerId, grabber, updateOnly: true));
        return true;
    }

    public void Tick(ZenFabricRuntime rt, IReadOnlyDictionary<long, EnemyEncounters.Player> players, long now)
    {
        foreach (var orb in _orbs.Values.ToArray())
        {
            if (orb.RemoveAt != 0)
            {
                if (now < orb.RemoveAt) continue;
                _orbs.Remove(orb.Entity.Id);
                rt.DeleteEntity(orb.Entity.Id, null);
            }
            else if (orb.Holder == 0)
            {
                if (orb.ReturnAt != 0 && now >= orb.ReturnAt) ReturnToSpawn(rt, orb, now);
            }
            else if (!players.TryGetValue(orb.Holder, out var player) || player.Position.Y < _returnBelowY ||
                now - orb.LastHeldUpdateAt >= LostGripDelayMs && orb.HeldPosition is { } held &&
                    !Near(player.Position, held, PickupRange + 2))
                ReturnToSpawn(rt, orb, now);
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

    private void Release(ZenFabricRuntime rt, Orb orb, (double X, double Y, double Z) holder, long now)
    {
        if (holder.Y < _returnBelowY)
        {
            ReturnToSpawn(rt, orb, now);
            return;
        }
        var dropped = orb.HeldPosition is { } held && held.Y >= _returnBelowY && Near(holder, held, PickupRange)
            ? held : (X: holder.X, Y: holder.Y + 0.35, Z: holder.Z);
        orb.RestingPosition = ((float)dropped.X, (float)dropped.Y, (float)dropped.Z);
        orb.ReturnAt = Near(orb.RestingPosition, orb.Spawn, 0.2) ? 0 : now + ReturnDelayMs;
        orb.Holder = orb.Grabber = 0;
        orb.HeldPosition = null;
        orb.TouchedCup = false;
        rt.ReplaceComponentSnapshot(orb.Entity, StarterWeapons.Grabbable, EnemyLoot.GrabState(0),
            EnemyLoot.GrabState(0, updateOnly: true));
        var (x, y, z) = orb.RestingPosition;
        var position = StandardComponents.Position(x, y, z);
        rt.ReplaceComponentSnapshot(orb.Entity, Ids.Position, position, position);
        SetTransformOwner(rt, orb, 0, orb.RestingPosition, now);
    }

    private void ReturnToSpawn(ZenFabricRuntime rt, Orb orb, long now)
    {
        // A new entity also clears a stale grab binding and any local rigidbody velocity.
        _orbs.Remove(orb.Entity.Id);
        rt.DeleteEntity(orb.Entity.Id, null);
        SpawnOrb(rt, orb.Spawn, now);
    }

    private static void SetTransformOwner(ZenFabricRuntime rt, Orb orb, long worker,
        (float X, float Y, float Z) position, long now)
    {
        var sync = CharacterEntities.ZSyncSnapshot(position, worker, timestamp: now / 1000d);
        if (worker == 0) rt.ReplaceComponentSnapshot(orb.Entity, Ids.ZSyncComponent, sync, sync);
        else
        {
            // A full pose overwrite after grabbing moves the orb back to its resting position.
            var update = new SchemaWriter();
            update.AddEntityId(6, worker);
            rt.ReplaceComponentSnapshot(orb.Entity, Ids.ZSyncComponent, sync, update.ToArray());
        }
        var authority = EnemyLoot.TransformAuthority(worker);
        rt.ReplaceComponentSnapshot(orb.Entity, Ids.AuthorityDelegation, authority, authority);
    }

    public void Remove(ZenFabricRuntime rt)
    {
        foreach (var id in _orbs.Keys) rt.DeleteEntity(id, null);
        _orbs.Clear();
    }

    private static bool Near((double X, double Y, double Z) player, (double X, double Y, double Z) point, double radius)
    {
        var dx = player.X - point.X;
        var dy = player.Y - point.Y;
        var dz = player.Z - point.Z;
        return dx * dx + dy * dy + dz * dz <= radius * radius;
    }
}
