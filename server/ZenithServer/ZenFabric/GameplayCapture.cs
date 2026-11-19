using Zenith.Protocol.Components;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal static class GameplayCapture
{
    // Full packet capture can contain login credentials and private components. In launcher mode
    // record only the operations needed to diagnose combat, movement and encounter presentation.
    public static bool Includes(Direction direction, ZfOp op) => (direction, op) switch
    {
        (Direction.ServerToClient, InitWorkerOp or AddEntityOp or RemoveEntityOp) => true,
        (Direction.ServerToClient, AddComponentOp add) => IsGameplayComponent(add.Data.ComponentId),
        (Direction.ServerToClient, ComponentUpdateOp update) => IsGameplayComponent(update.ComponentId),
        (Direction.ClientToServer, ComponentUpdateOp { ComponentId: Ids.Position or Ids.ZSyncComponent }) => true,
        (Direction.ClientToServer, CommandRequestOp request) => IsGameplayCommand(request.ComponentId, request.CommandIndex),
        (Direction.ServerToClient, CommandResponseOp { Status: StatusCode.Success } response) =>
            IsGameplayCommand(response.ComponentId, response.CommandIndex),
        _ => false,
    };

    private static bool IsGameplayComponent(uint id) => id is
        Ids.Metadata or Ids.Position or Ids.ZSyncComponent or Ids.ActorStatsComponent or Ids.PlayerLifecycleComponent or
        CharacterEntities.PublicActorStats or CharacterEntities.PlayerAggroMap or CharacterEntities.Combat or
        CharacterEntities.Vfx or CharacterEntities.Sfx or IslandPublicEvent.Component or
        EncounterSignals.Activated or EncounterSignals.CustomEvent;

    private static bool IsGameplayCommand(uint id, uint index) => (id, index) is
        (Ids.ActorStatsComponent, 15) or (CharacterEntities.Combat, 5) or (StarterWeapons.Projectile, 3 or 4) or
        (Ids.PlayerLifecycleComponent, 1) or (Ids.PlayerWorldComponent, WorldEntry.LeaveReimaginedSession);
}
