using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal sealed class FinaleRewardChest
{
    public const uint Component = 2011;
    public const uint OpenCommand = 2;

    public IslandFinales.Chest Definition { get; }
    public bool BossReward { get; }
    public StoredEntity Entity { get; }
    public HashSet<string> Redeemed { get; } = new(StringComparer.OrdinalIgnoreCase);

    public FinaleRewardChest(ZenFabricRuntime rt, (string Realm, string Area) space, IslandFinales.Chest definition,
        bool bossReward)
    {
        Definition = definition;
        BossReward = bossReward;
        var (x, y, z) = definition.Position;
        var lootable = new SchemaWriter();
        lootable.AddString(1, "");
        lootable.AddBool(2, false);
        lootable.AddInt32(3, 1);
        lootable.AddEmptyList(4);
        lootable.AddInt32(5, 1);
        lootable.AddEmptyList(6);
        Entity = rt.CreateAreaEntity(space,
        [
            new(Ids.Metadata, StandardComponents.Metadata(definition.Prefab)),
            new(Ids.Position, StandardComponents.Position(x, y, z)),
            new(Ids.ZSyncComponent, CharacterEntities.ZSyncSnapshot(definition.Position, 0)),
            new(Ids.AuthorityDelegation, EnemyLoot.TransformAuthority(0)),
            new(Component, lootable.ToArray()),
        ]);
    }

    public bool CanReach((double X, double Y, double Z) position)
    {
        var (x, y, z) = Definition.Position;
        return Math.Pow(position.X - x, 2) + Math.Pow(position.Y - y, 2) + Math.Pow(position.Z - z, 2) <= 36;
    }

    public void PlayOpening(ZenFabricRuntime rt, WorkerConnection worker, string characterId)
    {
        var update = new SchemaWriter();
        update.AddObject(1002, opening => opening.AddString(1, characterId));
        rt.Send(worker, new ComponentUpdateOp { EntityId = Entity.Id, ComponentId = Component, Data = update.ToArray() });
    }
}
