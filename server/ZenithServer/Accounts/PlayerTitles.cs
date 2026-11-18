using System.Text.RegularExpressions;

namespace ZenithServer.Accounts;

public sealed record PlayerTitle(string Title, string Description, string Color)
{
    internal static bool IsValidId(string id) => Regex.IsMatch(id, @"\A[A-Za-z0-9._-]{1,128}\z");

    internal bool IsValid => IsPlainText(Title, 80) && !string.IsNullOrWhiteSpace(Title) &&
        IsPlainText(Description, 500) && (Color.Length == 0 || Regex.IsMatch(Color, @"\A#[0-9a-fA-F]{6}([0-9a-fA-F]{2})?\z"));

    private static bool IsPlainText(string value, int max) => value.Length <= max &&
        !value.Any(c => char.IsControl(c) || c is '<' or '>');
}

public sealed partial class AccountStore
{
    internal IReadOnlyDictionary<string, PlayerTitle> ReadTitles(Account account)
    {
        lock (_lock) return account.Titles.Where(entry => PlayerTitle.IsValidId(entry.Key) && entry.Value.IsValid)
            .OrderBy(entry => entry.Key, StringComparer.Ordinal).ToDictionary(entry => entry.Key, entry => entry.Value);
    }

    internal void GrantTitle(Account account, string id, PlayerTitle title)
    {
        if (!PlayerTitle.IsValidId(id) || !title.IsValid) throw new ArgumentException("Invalid title");
        Update(account, a => a.Titles[id] = title);
    }

    internal void RevokeTitle(Account account, string id) => Update(account, a =>
    {
        a.Titles.Remove(id);
        a.Characters = a.Characters.Select(c => c.TitleId == id ? c with { TitleId = "" } : c).ToList();
    });

    internal StoredCharacter? SelectTitle(Account account, string characterId, string id)
    {
        lock (_lock)
        {
            if (id.Length != 0 && !ReadTitles(account).ContainsKey(id)) return null;
            return UpdateCharacter(account, characterId, c => c.TitleId == id ? c : c with { TitleId = id });
        }
    }
}
