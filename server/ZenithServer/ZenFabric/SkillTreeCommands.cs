using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

public sealed partial class CharacterCommands
{
    private const int ManaRegenDelayMs = 3_000;
    private const int ManaRegenIntervalMs = 250;

    public bool HandleSkillTree(ZenFabricRuntime rt, WorkerConnection caller, CommandRequestOp req, StoredEntity entity)
    {
        if (!_activeSpawns.TryGetValue(caller.WorkerEntityId, out var spawn) || spawn.CharacterEntityId != entity.Id ||
            spawn.CharacterType != 4 || caller.Session is not { } session || accounts.FindById(session.PlayFabId) is not { } account)
        {
            rt.SendCommandFailure(caller, req, StatusCode.PermissionDenied, "Skill upgrades require the owning Infinite Realms character");
            return true;
        }

        try
        {
            var reader = new SchemaReader(req.Data);
            RequireField(ref reader, 1);
            var pool = reader.ReadInt32();
            if (!Guid.TryParseExact(ReadString(ref reader, 2), "D", out var node))
                throw new SchemaFormatException("Invalid skill node ID");
            RequireEnd(ref reader);

            // This connection delivers commands in order. Replaying a completed rank change must never spend again.
            var request = (req.RequestId, req.CommandIndex, node);
            if (spawn.LastSkillTreeRequest is { } last && req.RequestId <= last.Id)
            {
                if (request == last && pool == 0) rt.SendCommandResponse(caller, req, []);
                else rt.SendCommandFailure(caller, req, StatusCode.ApplicationError, "Stale skill-tree request");
                return true;
            }

            var error = "Character not found";
            var updated = accounts.UpdateCharacter(account, spawn.CharacterId, current =>
            {
                var ranks = _skillTree.Change(current.SkillRanks, _progression.LevelAt(current.Experience),
                    pool, node, req.CommandIndex, out error);
                return ranks is null ? null : current with { SkillRanks = ranks };
            });
            if (updated is null)
            {
                rt.SendCommandFailure(caller, req, StatusCode.ApplicationError, error);
                return true;
            }

            if (CharacterSkillTree.TempestBlades(spawn.SkillRanks).Perk != CharacterSkillTree.TempestBlades(updated.SkillRanks).Perk)
                spawn.TempestBuffs.Clear();
            var hasTripleShot = CharacterSkillTree.HasTripleShot(updated.SkillRanks);
            var equippedChanged = CharacterSkillTree.HasTripleShot(spawn.SkillRanks) != hasTripleShot;
            if (equippedChanged && !hasTripleShot)
            {
                spawn.TripleShotVolley = null;
                if (spawn.NockedArrow is { TripleShot: true } nocked) RemoveArrow(rt, spawn, nocked);
            }
            spawn.SkillRanks = updated.SkillRanks;
            spawn.LastSkillTreeRequest = request;
            rt.SendCommandResponse(caller, req, []);
            PublishSkillTree(rt, spawn, entity, equippedChanged);
        }
        catch (SchemaFormatException ex)
        {
            rt.SendCommandFailure(caller, req, StatusCode.ApplicationError, ex.Message);
        }
        catch (IOException ex)
        {
            log.LogError(ex, "Could not save skill tree for character {CharacterId}", spawn.CharacterId);
            rt.SendCommandFailure(caller, req, StatusCode.ApplicationError, "Could not save skill upgrade");
        }
        return true;
    }

    private void PublishSkillTree(ZenFabricRuntime rt, ActiveSpawn spawn, StoredEntity character, bool equippedChanged = false)
    {
        var progress = CharacterSkillTree.WriteProgress(spawn.Role, _skillTree.PointsAt(spawn.Level), spawn.SkillRanks);
        var hasTripleShot = CharacterSkillTree.HasTripleShot(spawn.SkillRanks);
        var update = new SchemaWriter();
        if (equippedChanged) StarterWeapons.WriteEquippedGodstones(update, hasTripleShot);
        update.WriteRaw(progress);
        rt.ReplaceComponentSnapshot(character, StarterWeapons.Godstone, StarterWeapons.Godstones(progress, hasTripleShot), update.ToArray());
    }

    private static void RegenerateMana(ZenFabricRuntime rt, ActiveSpawn spawn, StoredEntity character, long now)
    {
        // Build 56557's classless ambient resource regen restores 5% per tick after the casting delay.
        var restored = spawn.MaxManaTenths / 20;
        SetMana(rt, spawn, character, Math.Min(spawn.MaxManaTenths, spawn.ManaTenths + restored));
        spawn.NextManaRegenAt = now + ManaRegenIntervalMs;
    }

    private static void SetMana(ZenFabricRuntime rt, ActiveSpawn spawn, StoredEntity character, int tenths)
    {
        var oldMana = spawn.ManaTenths / 10;
        spawn.ManaTenths = tenths;
        var mana = tenths / 10;
        if (oldMana == mana) return;

        var update = new SchemaWriter();
        update.AddInt32(10, mana);
        var snapshot = character.Components[Ids.ActorStatsComponent].Data.ToArray();
        update.WrittenSpan.CopyTo(snapshot);
        rt.ReplaceComponentSnapshot(character, Ids.ActorStatsComponent, snapshot, update.ToArray());
    }
}
