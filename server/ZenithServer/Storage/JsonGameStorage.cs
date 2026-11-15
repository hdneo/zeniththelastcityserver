using System.Text.Json;
using ZenithServer.Accounts;

namespace ZenithServer.Storage;

internal sealed class JsonGameStorage(string dataDirectory) : IGameStorage
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _accountPath = Path.Combine(dataDirectory, "accounts.json");
    private readonly string _worldPath = Path.Combine(dataDirectory, "world.json");
    private readonly string _newsPath = Path.Combine(dataDirectory, "news.json");
    private readonly object _newsLock = new();

    public IReadOnlyList<Account> LoadAccounts() => File.Exists(_accountPath)
        ? JsonSerializer.Deserialize<List<Account>>(File.ReadAllText(_accountPath)) ?? []
        : [];

    public void SaveAccount(Account account, IReadOnlyCollection<Account> accounts) =>
        SaveAccounts([account], accounts);

    public void SaveAccounts(IReadOnlyCollection<Account> changed, IReadOnlyCollection<Account> accounts) =>
        WriteFile(_accountPath, JsonSerializer.Serialize(accounts, Json));

    public string? LoadWorld() => File.Exists(_worldPath) ? File.ReadAllText(_worldPath) : null;

    public void SaveWorld(string snapshot) => WriteFile(_worldPath, snapshot);

    public IReadOnlyList<NewsArticle> LoadNews()
    {
        lock (_newsLock)
            return File.Exists(_newsPath)
                ? JsonSerializer.Deserialize<List<NewsArticle>>(File.ReadAllText(_newsPath)) ?? []
                : [];
    }

    public void PublishNews(NewsArticle article)
    {
        lock (_newsLock) SaveNews([.. LoadNews(), article]);
    }

    public bool DeleteNews(Guid id)
    {
        lock (_newsLock)
        {
            var articles = LoadNews();
            var remaining = articles.Where(article => article.Id != id).ToArray();
            if (remaining.Length == articles.Count) return false;
            SaveNews(remaining);
            return true;
        }
    }

    private void SaveNews(IReadOnlyList<NewsArticle> articles) =>
        WriteFile(_newsPath, JsonSerializer.Serialize(articles, Json));

    private static void WriteFile(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, contents);
        File.Move(temporary, path, overwrite: true);
    }
}
