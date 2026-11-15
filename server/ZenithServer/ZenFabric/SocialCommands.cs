using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;
using ZenithServer.Accounts;

namespace ZenithServer.ZenFabric;

public sealed partial class CharacterCommands
{
    private const int FriendInviteType = 3;

    internal bool HandleSocialCommand(ZenFabricRuntime rt, WorkerConnection caller, CommandRequestOp request, StoredEntity entity)
    {
        if (caller.Session is not { } session || accounts.FindById(session.PlayFabId) is not { } account ||
            AccountStore.IsBanned(account) || !_activeSpawns.TryGetValue(caller.WorkerEntityId, out var spawn) ||
            spawn.CharacterEntityId != entity.Id)
        {
            rt.SendCommandFailure(caller, request, StatusCode.PermissionDenied, "An active character is required");
            return true;
        }

        try
        {
            var reader = new SchemaReader(request.Data);
            switch (request.ComponentId, request.CommandIndex)
            {
                case (CharacterEntities.Friend, 1):
                    RequireEnd(ref reader);
                    var friends = new SchemaWriter();
                    friends.AddObjectList(1, accounts.ListFriends(account).Select(friend => FriendMetadata(rt, friend)).ToArray());
                    rt.SendCommandResponse(caller, request, friends.ToArray());
                    break;
                case (CharacterEntities.Friend, 2):
                    var targetId = ReadString(ref reader, 1);
                    // The stock request includes character and account claims. Ownership comes from the worker.
                    for (uint field = 2; field <= 4; field++) ReadString(ref reader, field);
                    RequireEnd(ref reader);
                    var removed = targetId is not null && accounts.RemoveFriend(account, targetId);
                    var response = new SchemaWriter();
                    response.AddBool(1, removed);
                    rt.SendCommandResponse(caller, request, response.ToArray());
                    if (removed) RefreshInvitations(rt, account.PlayFabId, targetId!);
                    break;
                case (Ids.CharacterCredentialsComponent, 2):
                    var otherId = ReadString(ref reader, 1);
                    RequireField(ref reader, 2);
                    var add = reader.ReadBool();
                    var relation = ReadString(ref reader, 3);
                    RequireEnd(ref reader);
                    if (otherId is null || relation is null || !accounts.ChangeRelation(account, otherId, relation, add))
                        throw new SchemaFormatException("Invalid relation target or type");
                    if (relation is "mute" or "block") UpdateCredentialRelations(rt, entity, accounts.ReadRelations(account));
                    rt.SendCommandResponse(caller, request, []);
                    if (relation == "block") RefreshInvitations(rt, account.PlayFabId, otherId);
                    break;
                case (CharacterEntities.InviteRequestHandler, 1 or 2):
                    HandleInvitation(rt, caller, request, ref reader, account, spawn.CharacterId);
                    break;
            }
        }
        catch (SchemaFormatException ex)
        {
            rt.SendCommandFailure(caller, request, StatusCode.ApplicationError, ex.Message);
        }
        catch (IOException ex)
        {
            log.LogWarning(ex, "Could not save a social change for {AccountId}", account.PlayFabId);
            rt.SendCommandFailure(caller, request, StatusCode.ApplicationError, "Could not save social change");
        }
        return true;
    }

    private void HandleInvitation(ZenFabricRuntime rt, WorkerConnection caller, CommandRequestOp request,
        ref SchemaReader reader, Account account, string characterId)
    {
        var sending = request.CommandIndex == 1;
        var accept = false;
        if (!sending)
        {
            RequireField(ref reader, 1);
            accept = reader.ReadBool();
        }
        RequireField(ref reader, sending ? 1u : 2u);
        var invite = new SchemaReader(reader.ReadBytesSpan());
        RequireEnd(ref reader);
        var inviteeCharacter = ReadString(ref invite, 1);
        var inviteeId = ReadString(ref invite, 2);
        var inviterCharacter = ReadString(ref invite, 3);
        var inviterId = ReadString(ref invite, 4);
        RequireField(ref invite, 5);
        if (invite.ReadInt32() != FriendInviteType)
            throw new SchemaFormatException("Only friend invitations are supported");
        RequireField(ref invite, 6);
        if (invite.ReadOptionHasValue() && !invite.ReadBytesSpan().IsEmpty)
            throw new SchemaFormatException("Invalid friend invitation data");
        RequireField(ref invite, 7);
        if (invite.ReadOptionHasValue()) throw new SchemaFormatException("Invalid friend invitation data");
        ReadString(ref invite, 8);
        RequireEnd(ref invite);

        var senderMatches = string.Equals(inviterId, account.PlayFabId, StringComparison.OrdinalIgnoreCase) &&
            inviterCharacter == characterId;
        var recipientMatches = string.Equals(inviteeId, account.PlayFabId, StringComparison.OrdinalIgnoreCase) &&
            inviteeCharacter == characterId;
        var updated = sending
            ? senderMatches && inviteeId is not null && inviteeCharacter is not null &&
                accounts.InviteFriend(account, characterId, inviteeId, inviteeCharacter)
            : recipientMatches && inviterId is not null && inviterCharacter is not null &&
                accounts.AnswerInvite(account, characterId, inviterId, inviterCharacter, accept);
        if (!updated)
        {
            rt.SendCommandFailure(caller, request, StatusCode.ApplicationError, "Friend invitation unavailable");
            return;
        }
        rt.SendCommandResponse(caller, request, []);
        RefreshInvitations(rt, inviterId!, inviteeId!);
    }

    internal void RefreshInvitations(ZenFabricRuntime rt, params string[] accountIds)
    {
        foreach (var worker in rt.ReadyWorkers)
        {
            if (worker.Session is not { } session || !accountIds.Contains(session.PlayFabId, StringComparer.OrdinalIgnoreCase) ||
                accounts.FindById(session.PlayFabId) is not { } account ||
                !_activeSpawns.TryGetValue(worker.WorkerEntityId, out var spawn) ||
                rt.Entities.Get(spawn.CharacterEntityId) is not { } entity) continue;

            var snapshot = InvitationSnapshot(account, spawn.CharacterId);
            var component = entity.Components[CharacterEntities.InviteRequestHandler];
            if (!snapshot.AsSpan().SequenceEqual(component.Data))
                rt.ReplaceComponentSnapshot(entity, CharacterEntities.InviteRequestHandler, snapshot, snapshot);
        }
    }

    private byte[] InvitationSnapshot(Account account, string characterId)
    {
        var invitations = accounts.ListInvitations(account, characterId).Select(invite =>
        {
            var entry = new SchemaWriter();
            entry.AddString(1, invite.InviteeCharacterId);
            entry.AddString(2, invite.InviteeId);
            entry.AddString(3, invite.InviterCharacterId);
            entry.AddString(4, invite.InviterId);
            entry.AddInt32(5, FriendInviteType);
            entry.AddObject(6, new SchemaWriter(), isOption: true);
            entry.AddEmptyOption(7);
            entry.AddString(8, invite.InviterName);
            return entry;
        }).ToArray();
        var snapshot = new SchemaWriter();
        snapshot.AddObjectList(1, invitations);
        return snapshot.ToArray();
    }

    private SchemaWriter FriendMetadata(ZenFabricRuntime rt, FriendProfile friend)
    {
        var worker = rt.ReadyWorkers.FirstOrDefault(w => w.Session?.PlayFabId == friend.Id &&
            _activeSpawns.ContainsKey(w.WorkerEntityId));
        var spawn = worker is null ? null : _activeSpawns[worker.WorkerEntityId];
        var character = friend.Character;
        if (spawn is not null && accounts.FindById(friend.Id) is { } account)
            character = accounts.ListCharacters(account).FirstOrDefault(c => c.Id == spawn.CharacterId) ?? character;

        var metadata = new SchemaWriter();
        metadata.AddObject(1, presence =>
        {
            presence.AddInt32(1, 0);
            presence.AddBool(2, false);
            presence.AddBool(3, false);
            presence.AddInt32(4, 0);
        });
        metadata.AddString(2, character?.Name ?? friend.Username);
        metadata.AddEntityId(3, spawn?.CharacterEntityId ?? 0);
        metadata.AddBool(4, spawn is null);
        metadata.AddString(5, friend.Id);
        metadata.AddString(6, character?.Id ?? "");
        metadata.AddInt32(7, spawn?.Level ?? (character is null ? 0 : _progression.LevelAt(character.Experience)));
        metadata.AddString(8, friend.Username);
        metadata.AddUInt32(9, spawn?.Platform ?? 0);
        metadata.AddString(10, null);
        metadata.AddString(11, worker?.Realm);
        metadata.AddBool(12, false);
        metadata.AddString(13, friend.Username);
        metadata.AddEmptyList(14);
        metadata.AddBool(15, false);
        metadata.AddBool(16, false);
        return metadata;
    }

    private static void UpdateCredentialRelations(ZenFabricRuntime rt, StoredEntity entity, PlayerRelations relations)
    {
        var current = entity.Components[Ids.CharacterCredentialsComponent].Data;
        var reader = new SchemaReader(current);
        for (uint field = 1; field <= 3; field++) ReadString(ref reader, field);
        RequireField(ref reader, 4);
        reader.ReadUInt32();
        RequireField(ref reader, 5);
        reader.ReadInt64();
        RequireField(ref reader, 6);
        reader.ReadUInt32();
        ReadString(ref reader, 7);
        RequireField(ref reader, 8);
        reader.ReadUInt64();
        for (uint field = 9; field <= 11; field++) ReadString(ref reader, field);
        var start = reader.Position;
        SkipStringList(ref reader, 12);
        SkipStringList(ref reader, 13);

        var update = new SchemaWriter();
        update.AddStringList(12, relations.muted);
        update.AddStringList(13, relations.blocked);
        var snapshot = new SchemaWriter();
        snapshot.WriteRaw(current.AsSpan(0, start));
        snapshot.WriteRaw(update.WrittenSpan);
        snapshot.WriteRaw(reader.RemainingSpan);
        rt.ReplaceComponentSnapshot(entity, Ids.CharacterCredentialsComponent, snapshot.ToArray(), update.ToArray());
    }
}
