namespace ZenithServer.Accounts;

// Each relationship is stored once, on the account that sent the invitation.
public sealed record StoredFriendship(string InviteeId, string InviterCharacterId, string InviteeCharacterId,
    bool Accepted);
public sealed record AccountBan(string Reason, DateTimeOffset? ExpiresAt);

internal sealed record PlayerRelations(string[] muted, string[] mutedBy, string[] blocked, string[] reported);
internal sealed record FriendProfile(string Id, string Username, StoredCharacter? Character);
internal sealed record FriendInvitation(string InviterId, string InviterName, string InviterCharacterId,
    string InviteeId, string InviteeCharacterId);
internal sealed record ModerationReport(string ReporterId, int Index, StoredPlayerReport Report);

public sealed partial class AccountStore
{
    private static string[] ReportedIds(Account account) =>
        account.ReportedPlayerIds?.ToArray() ??
        account.PlayerReports.Select(r => r.ReporteeId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal PlayerRelations ReadRelations(Account account)
    {
        lock (_lock)
            return new(account.MutedPlayerIds.ToArray(),
                _byId.Values.Where(other => other.MutedPlayerIds.Contains(account.PlayFabId))
                    .Select(other => other.PlayFabId).ToArray(),
                account.BlockedPlayerIds.ToArray(), ReportedIds(account));
    }

    internal HashSet<string> VoiceExclusions(Account account)
    {
        lock (_lock)
            return _byId.Values.Where(other => account.MutedPlayerIds.Contains(other.PlayFabId) ||
                BlockedBetween(account, other)).Select(other => other.PlayFabId).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal bool ChangeRelation(Account account, string targetId, string relation, bool add)
    {
        lock (_lock)
        {
            if (FindById(targetId) is not { } target || account == target) return false;
            List<string> ids;
            switch (relation)
            {
                case "mute": ids = account.MutedPlayerIds; break;
                case "block": ids = account.BlockedPlayerIds; break;
                case "report": ids = ReportedIds(account).ToList(); break;
                default: return false;
            }
            if (ids.Contains(target.PlayFabId, StringComparer.OrdinalIgnoreCase) == add) return true;

            var original = account.Copy();
            var otherOriginal = relation == "block" && add ? target.Copy() : null;
            try
            {
                if (add) ids.Add(target.PlayFabId);
                else ids.RemoveAll(id => string.Equals(id, target.PlayFabId, StringComparison.OrdinalIgnoreCase));
                if (relation == "report") account.ReportedPlayerIds = ids;
                if (otherOriginal is not null)
                {
                    account.Friendships.RemoveAll(friend => friend.InviteeId == target.PlayFabId);
                    if (target.Friendships.RemoveAll(friend => friend.InviteeId == account.PlayFabId) > 0)
                    {
                        _storage.SaveAccounts([account, target], _byId.Values);
                        return true;
                    }
                }
                Save(account);
                return true;
            }
            catch
            {
                account.Restore(original);
                if (otherOriginal is not null) target.Restore(otherOriginal);
                throw;
            }
        }
    }

    private static bool BlockedBetween(Account first, Account second) =>
        first.BlockedPlayerIds.Contains(second.PlayFabId) || second.BlockedPlayerIds.Contains(first.PlayFabId);

    private IEnumerable<(Account Owner, Account Other, StoredFriendship Link)> FriendshipsFor(Account account)
    {
        foreach (var link in account.Friendships)
            if (_byId.TryGetValue(link.InviteeId, out var other)) yield return (account, other, link);
        foreach (var other in _byId.Values)
            if (other != account)
                foreach (var link in other.Friendships.Where(link => link.InviteeId == account.PlayFabId))
                    yield return (other, other, link);
    }

    internal FriendProfile[] ListFriends(Account account)
    {
        lock (_lock)
            return FriendshipsFor(account)
                .Where(pair => pair.Link.Accepted && !BlockedBetween(account, pair.Other))
                .Select(pair =>
                {
                    var characterId = pair.Owner == account ? pair.Link.InviteeCharacterId : pair.Link.InviterCharacterId;
                    var character = pair.Other.Characters.FirstOrDefault(c => c.Id == characterId) ??
                                    pair.Other.Characters.LastOrDefault();
                    return new FriendProfile(pair.Other.PlayFabId, pair.Other.Username, character);
                })
                .OrderBy(friend => friend.Username, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal FriendInvitation[] ListInvitations(Account account, string characterId)
    {
        lock (_lock)
            return FriendshipsFor(account)
                .Where(pair => pair.Owner != account && !pair.Link.Accepted &&
                    !BlockedBetween(account, pair.Other) && !IsBanned(pair.Other))
                .Select(pair => new FriendInvitation(pair.Other.PlayFabId,
                    pair.Other.Characters.FirstOrDefault(c => c.Id == pair.Link.InviterCharacterId)?.Name ?? pair.Other.Username,
                    pair.Link.InviterCharacterId, account.PlayFabId, characterId)).ToArray();
    }

    internal bool InviteFriend(Account inviter, string inviterCharacterId, string inviteeId, string inviteeCharacterId)
    {
        lock (_lock)
        {
            if (FindById(inviteeId) is not { } invitee || inviter == invitee ||
                BlockedBetween(inviter, invitee) || IsBanned(invitee) ||
                !inviter.Characters.Any(c => c.Id == inviterCharacterId) ||
                !invitee.Characters.Any(c => c.Id == inviteeCharacterId)) return false;

            if (inviter.Friendships.Any(link => link.InviteeId == invitee.PlayFabId)) return true;
            if (invitee.Friendships.Any(link => link.InviteeId == inviter.PlayFabId)) return false;
            Update(inviter, a => a.Friendships.Add(new(invitee.PlayFabId, inviterCharacterId, inviteeCharacterId, false)));
            return true;
        }
    }

    internal bool AnswerInvite(Account invitee, string inviteeCharacterId, string inviterId, string inviterCharacterId, bool accept)
    {
        lock (_lock)
        {
            if (FindById(inviterId) is not { } inviter || inviter == invitee || BlockedBetween(inviter, invitee) ||
                IsBanned(inviter) || !invitee.Characters.Any(c => c.Id == inviteeCharacterId)) return false;
            var index = inviter.Friendships.FindIndex(link =>
                link.InviteeId == invitee.PlayFabId && link.InviterCharacterId == inviterCharacterId);
            if (index < 0) return !accept;
            var link = inviter.Friendships[index];
            if (link.Accepted) return accept;
            Update(inviter, a =>
            {
                if (accept) a.Friendships[index] = link with { Accepted = true, InviteeCharacterId = inviteeCharacterId };
                else a.Friendships.RemoveAt(index);
            });
            return true;
        }
    }

    internal bool RemoveFriend(Account account, string targetId)
    {
        lock (_lock)
        {
            if (FindById(targetId) is not { } target || account == target) return false;
            if (account.Friendships.Any(link => link.InviteeId == target.PlayFabId))
                Update(account, a => a.Friendships.RemoveAll(link => link.InviteeId == target.PlayFabId));
            else if (target.Friendships.Any(link => link.InviteeId == account.PlayFabId))
                Update(target, a => a.Friendships.RemoveAll(link => link.InviteeId == account.PlayFabId));
            return true;
        }
    }

    internal (bool Valid, bool Added) AddPlayFabFriend(Account account, string targetId)
    {
        lock (_lock)
        {
            if (FindById(targetId) is not { } target || account == target ||
                BlockedBetween(account, target) || IsBanned(target)) return (false, false);
            // A PlayFab add uses the same consent flow as a game invitation.
            var index = target.Friendships.FindIndex(link => link.InviteeId == account.PlayFabId);
            if (index >= 0)
            {
                var link = target.Friendships[index];
                if (link.Accepted) return (true, false);
                Update(target, a => a.Friendships[index] = link with { Accepted = true,
                    InviteeCharacterId = account.Characters.LastOrDefault()?.Id ?? "" });
                return (true, true);
            }
            if (account.Friendships.Any(link => link.InviteeId == target.PlayFabId)) return (true, false);
            Update(account, a => a.Friendships.Add(new(target.PlayFabId, account.Characters.LastOrDefault()?.Id ?? "",
                target.Characters.LastOrDefault()?.Id ?? "", false)));
            return (true, true);
        }
    }

    internal ModerationReport[] ListReports(string status)
    {
        lock (_lock)
            return _byId.Values.SelectMany(a => a.PlayerReports.Select((report, index) => new ModerationReport(a.PlayFabId, index, report)))
                .Where(entry => status == "all" || entry.Report.Status == status)
                .OrderByDescending(entry => entry.Report.SubmittedAt).ToArray();
    }

    internal bool ReviewReport(string reporterId, int index, string status, string? note)
    {
        lock (_lock)
        {
            if (FindById(reporterId) is not { } reporter || index < 0 || index >= reporter.PlayerReports.Count) return false;
            var report = reporter.PlayerReports[index];
            Update(reporter, a => a.PlayerReports[index] = report with
                { Status = status, ReviewNote = note, ReviewedAt = DateTimeOffset.UtcNow });
            return true;
        }
    }

    internal static bool IsBanned(Account account) =>
        account.Ban is { } ban && (ban.ExpiresAt is null || ban.ExpiresAt > DateTimeOffset.UtcNow);

    internal bool IsBanned(string id)
    {
        lock (_lock) return _byId.TryGetValue(id, out var account) && IsBanned(account);
    }
}
