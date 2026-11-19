using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

public sealed partial class CharacterCommands
{
    public bool HandleProjectileAttackNotice(ZenFabricRuntime rt, WorkerConnection caller, CommandRequestOp req,
        StoredEntity character)
    {
        if (!_activeSpawns.TryGetValue(caller.WorkerEntityId, out var spawn) ||
            spawn.CharacterEntityId != character.Id || spawn.CharacterType != 4) return false;

        try
        {
            var reader = new SchemaReader(req.Data);
            RequireField(ref reader, 1);
            var attack = new SchemaReader(reader.ReadBytesSpan());
            RequireEnd(ref reader);
            RequireField(ref attack, 1);
            var attacker = attack.ReadInt64();
            ReadUInt32(ref attack, 2); // Attack type flags
            RequireField(ref attack, 3);
            if (attack.ReadOptionHasValue() && !float.IsFinite(attack.ReadFloat()))
                throw new SchemaFormatException("Invalid attack strength");
            ReadString(ref attack, 4); // Item instance
            RequireField(ref attack, 5);
            if (attack.ReadOptionHasValue()) attack.ReadUInt32(); // Body part
            RequireField(ref attack, 6);
            if (attack.ReadOptionHasValue()) attack.ReadBytesSpan(); // Direction
            RequireField(ref attack, 7);
            attack.ReadBool(); // Blocked
            ReadAbsolutePosition(ref attack, 8);
            RequireField(ref attack, 9);
            attack.ReadBool(); // Heavy attack
            RequireField(ref attack, 10);
            attack.ReadInt64(); // Defender
            var prefab = ReadString(ref attack, 11);
            if (!StarterWeapons.IsAttackNotificationProjectile(prefab)) return false;
            if (attacker != character.Id)
            {
                rt.SendCommandFailure(caller, req, StatusCode.PermissionDenied, "Projectile attack requires its owning character");
                return true;
            }
            // The stock client also reports the hit on the projectile entity. That report owns damage and rewards.
            rt.SendCommandResponse(caller, req, []);
        }
        catch (SchemaFormatException ex)
        {
            rt.SendCommandFailure(caller, req, StatusCode.ApplicationError, ex.Message);
        }
        return true;
    }
}
