using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;
using ZenithServer.Accounts;

namespace ZenithServer.ZenFabric;

internal static class NameplateCommands
{
    internal const uint GetAvailableTitles = 4; // CharacterCredentials, empty request and response.
    internal const uint SetTitle = 8; // PlayerWorldPersistence, SetCharacterTitleRequest { 1: Id }.
}

public sealed partial class CharacterCommands
{
    public bool HandleNameplateCommand(ZenFabricRuntime rt, WorkerConnection caller, CommandRequestOp req, StoredEntity entity)
    {
        if (!_activeSpawns.TryGetValue(caller.WorkerEntityId, out var spawn) || spawn.CharacterEntityId != entity.Id ||
            caller.Session is not { } session || accounts.FindById(session.PlayFabId) is not { } account)
        {
            rt.SendCommandFailure(caller, req, StatusCode.PermissionDenied, "Nameplates require the owning character");
            return true;
        }

        try
        {
            var reader = new SchemaReader(req.Data);
            if (req.ComponentId == Ids.CharacterCredentialsComponent)
            {
                RequireEnd(ref reader);
                PublishAccountTitles(rt, entity, accounts.ReadTitles(account));
            }
            else
            {
                var id = ReadString(ref reader, 1) ?? "";
                RequireEnd(ref reader);
                if (accounts.SelectTitle(account, spawn.CharacterId, id) is not { } character)
                {
                    rt.SendCommandFailure(caller, req, StatusCode.PermissionDenied, "Title is not unlocked on this account");
                    return true;
                }
                PublishCharacterTitle(rt, entity, character, accounts.ReadTitles(account));
            }
            rt.SendCommandResponse(caller, req, []);
        }
        catch (SchemaFormatException ex)
        {
            rt.SendCommandFailure(caller, req, StatusCode.ApplicationError, ex.Message);
        }
        return true;
    }

    // Call on the runtime thread after an operator grants, edits or revokes a title.
    internal void RefreshTitles(ZenFabricRuntime rt, string accountId)
    {
        if (accounts.FindById(accountId) is not { } account) return;
        var titles = accounts.ReadTitles(account);
        foreach (var worker in rt.ReadyWorkers.Where(w => w.Session?.PlayFabId == accountId))
        {
            if (!_activeSpawns.TryGetValue(worker.WorkerEntityId, out var spawn) ||
                rt.Entities.Get(spawn.CharacterEntityId) is not { } entity ||
                accounts.ListCharacters(account).FirstOrDefault(c => c.Id == spawn.CharacterId) is not { } character) continue;
            PublishAccountTitles(rt, entity, titles);
            PublishCharacterTitle(rt, entity, character, titles);
        }
    }

    private static void PublishAccountTitles(ZenFabricRuntime rt, StoredEntity entity, IReadOnlyDictionary<string, PlayerTitle> titles)
    {
        var current = entity.Components[Ids.PlayerAccountPersistenceComponent].Data;
        var reader = new SchemaReader(current);
        RequireField(ref reader, 1); reader.ReadBool();
        SkipStringList(ref reader, 2);
        var start = reader.Position;
        RequireField(ref reader, 3); reader.ReadObjectList();
        var delta = new SchemaWriter();
        PlayerIdentity.WriteTitles(delta, titles);
        var snapshot = new SchemaWriter();
        snapshot.WriteRaw(current.AsSpan(0, start));
        snapshot.WriteRaw(delta.WrittenSpan);
        snapshot.WriteRaw(reader.RemainingSpan);
        rt.ReplaceComponentSnapshot(entity, Ids.PlayerAccountPersistenceComponent,
            snapshot.ToArray(), delta.ToArray());
    }

    private static void PublishCharacterTitle(ZenFabricRuntime rt, StoredEntity entity, StoredCharacter character,
        IReadOnlyDictionary<string, PlayerTitle> titles)
    {
        var credentials = entity.Components[Ids.CharacterCredentialsComponent].Data;
        var reader = new SchemaReader(credentials);
        for (uint field = 1; field <= 3; field++) ReadString(ref reader, field);
        ReadUInt32(ref reader, 4);
        RequireField(ref reader, 5); reader.ReadInt64();
        ReadUInt32(ref reader, 6);
        ReadString(ref reader, 7);
        RequireField(ref reader, 8); reader.ReadUInt64();
        for (uint field = 9; field <= 11; field++) ReadString(ref reader, field);
        SkipStringList(ref reader, 12);
        SkipStringList(ref reader, 13);
        RequireField(ref reader, 14); reader.ReadBool();
        ReadString(ref reader, 15);
        RequireField(ref reader, 16); reader.ReadInt64();
        SkipStringList(ref reader, 17);
        ReadString(ref reader, 18);
        RequireField(ref reader, 19); reader.ReadInt32();
        ReadString(ref reader, 20);
        RequireField(ref reader, 21); reader.ReadObjectList();
        ReadString(ref reader, 22);
        var start = reader.Position;
        ReadString(ref reader, 23);
        ReadString(ref reader, 24);
        var delta = new SchemaWriter();
        PlayerIdentity.WriteTitle(delta, character, titles);
        var snapshot = new SchemaWriter();
        snapshot.WriteRaw(credentials.AsSpan(0, start));
        snapshot.WriteRaw(delta.WrittenSpan);
        snapshot.WriteRaw(reader.RemainingSpan);
        rt.ReplaceComponentSnapshot(entity, Ids.CharacterCredentialsComponent, snapshot.ToArray(), delta.ToArray());

        var world = entity.Components[Ids.PlayerWorldPersistenceComponent].Data;
        reader = new SchemaReader(world);
        for (uint field = 1; field <= 14; field++)
        {
            RequireField(ref reader, field);
            reader.ReadObjectList();
        }
        start = reader.Position;
        ReadString(ref reader, 15);
        delta = new SchemaWriter();
        delta.AddString(15, PlayerIdentity.SelectedTitle(character, titles));
        snapshot = new SchemaWriter();
        snapshot.WriteRaw(world.AsSpan(0, start));
        snapshot.WriteRaw(delta.WrittenSpan);
        snapshot.WriteRaw(reader.RemainingSpan);
        rt.ReplaceComponentSnapshot(entity, Ids.PlayerWorldPersistenceComponent, snapshot.ToArray(), delta.ToArray());
    }
}
