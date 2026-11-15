using ZenithServer.Accounts;

namespace ZenithServer.Storage;

public sealed record NewsArticle(Guid Id, DateTimeOffset Time, string Title, string Content);

public interface IGameStorage
{
    IReadOnlyList<Account> LoadAccounts();
    void SaveAccount(Account account, IReadOnlyCollection<Account> accounts);
    void SaveAccounts(IReadOnlyCollection<Account> changed, IReadOnlyCollection<Account> accounts);
    string? LoadWorld();
    void SaveWorld(string snapshot);
    IReadOnlyList<NewsArticle> LoadNews();
    void PublishNews(NewsArticle article);
    bool DeleteNews(Guid id);
}
