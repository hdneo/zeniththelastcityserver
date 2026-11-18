using Microsoft.Extensions.Logging.Abstractions;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;
using ZenithServer.Accounts;
using ZenithServer.Storage;
using ZenithServer.ZenFabric;
using Xunit;

namespace ZenithServer.Tests;

public sealed class NameplateTests
{
    [Theory]
    [InlineData(0u, 3u)]
    [InlineData(1u, 3u)]
    [InlineData(2u, 3u)]
    [InlineData(3u, 0u)]
    [InlineData(4u, 1u)]
    [InlineData(5u, 2u)]
    [InlineData(6u, 4u)]
    [InlineData(7u, 4u)]
    [InlineData(8u, 5u)]
    public void PlatformEnumsUseTheClientMappings(uint vr, uint runtime) =>
        Assert.Equal(runtime, (uint)PlayerIdentity.Runtime(PlayerIdentity.ReadPlatform(vr)));

    [Fact]
    public void InvalidPlatformsAreRejected() => Assert.Throws<SchemaFormatException>(() => PlayerIdentity.ReadPlatform(99));

    [Fact]
    public void IdentityUsesPublicTextAndSafeDeterministicFallbacks()
    {
        Assert.Equal("PublicName", PlayerIdentity.DisplayName("  Public\nName  ", "Character"));
        Assert.Equal("Character", PlayerIdentity.DisplayName("\t", "Character"));
        Assert.DoesNotContain("<", PlayerIdentity.DisplayName("<sprite name=Steam>", "Character"));
        Assert.Equal(64, PlayerIdentity.DisplayName(new string('x', 100), "Character").Length);
    }

    [Theory]
    [InlineData("Explorer", "#AABBCC", true)]
    [InlineData("Explorer", "#AABBCCDD", true)]
    [InlineData("Explorer", "", true)]
    [InlineData("<sprite name=Steam>", "#AABBCC", false)]
    [InlineData("Explorer\nAdmin", "#AABBCC", false)]
    [InlineData("Explorer", "red><size=100>", false)]
    public void TitlesCannotInjectNameplateMarkup(string text, string color, bool valid) =>
        Assert.Equal(valid, new PlayerTitle(text, "", color).IsValid);

    [Fact]
    public void TitlesAndSelectionsPersistAndRevocationClearsOnlyMatchingSelections()
    {
        var directory = Path.Combine(Path.GetTempPath(), "zenith-nameplates-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var store = Store(directory);
            var account = store.Create("PublicName", null);
            var first = store.CreateCharacter(account, "First", 3, 0, 0, new Dictionary<uint, string>())!;
            var second = store.CreateCharacter(account, "Second", 3, 0, 0, new Dictionary<uint, string>())!;
            store.GrantTitle(account, "explorer", new("Explorer", "Explore the world", "#AABBCC"));
            Assert.Null(store.SelectTitle(account, first.Id, "unearned"));
            Assert.NotNull(store.SelectTitle(account, first.Id, "explorer"));
            store.GrantTitle(account, "hero", new("Hero", "", ""));
            store.SelectTitle(account, second.Id, "hero");

            store = Store(directory);
            account = store.FindById(account.PlayFabId)!;
            Assert.Equal("explorer", store.ListCharacters(account).Single(c => c.Id == first.Id).TitleId);
            Assert.Equal("#AABBCC", store.ReadTitles(account)["explorer"].Color);
            store.RevokeTitle(account, "explorer");
            store = Store(directory);
            account = store.FindById(account.PlayFabId)!;
            Assert.Equal("", store.ListCharacters(account).Single(c => c.Id == first.Id).TitleId);
            Assert.Equal("hero", store.ListCharacters(account).Single(c => c.Id == second.Id).TitleId);
            Assert.DoesNotContain("explorer", store.ReadTitles(account).Keys);
        }
        finally { Directory.Delete(directory, true); }
    }

    internal static AccountStore Store(string directory) => new(new ServerOptions(), new JsonGameStorage(directory), NullLogger<AccountStore>.Instance);

    [Fact]
    public void FailedTitleWritesRestoreUnlocksAndCharacterSelections()
    {
        var storage = new FailingStorage();
        var store = new AccountStore(new ServerOptions(), storage, NullLogger<AccountStore>.Instance);
        var account = store.Create("PublicName", null);
        var character = store.CreateCharacter(account, "ActualName", 3, 0, 0, new Dictionary<uint, string>())!;
        store.GrantTitle(account, "explorer", new("Explorer", "", ""));
        store.SelectTitle(account, character.Id, "explorer");
        storage.Fail = true;
        Assert.Throws<IOException>(() => store.RevokeTitle(account, "explorer"));
        Assert.Contains("explorer", store.ReadTitles(account).Keys);
        Assert.Equal("explorer", store.ListCharacters(account).Single().TitleId);
        Assert.Throws<IOException>(() => store.SelectTitle(account, character.Id, ""));
        Assert.Equal("explorer", store.ListCharacters(account).Single().TitleId);
        Assert.Throws<IOException>(() => store.GrantTitle(account, "hero", new("Hero", "", "")));
        Assert.DoesNotContain("hero", store.ReadTitles(account).Keys);
    }

    private sealed class FailingStorage : IGameStorage
    {
        public bool Fail { get; set; }
        public IReadOnlyList<Account> LoadAccounts() => [];
        public void SaveAccount(Account account, IReadOnlyCollection<Account> accounts) { if (Fail) throw new IOException("Test storage failure"); }
        public void SaveAccounts(IReadOnlyCollection<Account> changed, IReadOnlyCollection<Account> accounts) { if (Fail) throw new IOException("Test storage failure"); }
        public string? LoadWorld() => null;
        public void SaveWorld(string snapshot) { }
        public IReadOnlyList<NewsArticle> LoadNews() => [];
        public void PublishNews(NewsArticle article) { }
        public bool DeleteNews(Guid id) => false;
    }

    internal static (string Name, uint Platform, string StoreName, string Title, string Color) Credentials(byte[] bytes)
    {
        var reader = new SchemaReader(bytes);
        String(ref reader, 1);
        var name = String(ref reader, 2)!;
        String(ref reader, 3);
        Field(ref reader, 4); reader.ReadUInt32();
        Field(ref reader, 5); reader.ReadInt64();
        Field(ref reader, 6); var platform = reader.ReadUInt32();
        String(ref reader, 7);
        Field(ref reader, 8); reader.ReadUInt64();
        var storeName = String(ref reader, 9)!;
        String(ref reader, 10); String(ref reader, 11);
        Field(ref reader, 12); reader.ReadObjectList();
        Field(ref reader, 13); reader.ReadObjectList();
        Field(ref reader, 14); reader.ReadBool();
        String(ref reader, 15);
        Field(ref reader, 16); reader.ReadInt64();
        Field(ref reader, 17); reader.ReadObjectList();
        String(ref reader, 18);
        Field(ref reader, 19); reader.ReadInt32();
        String(ref reader, 20);
        Field(ref reader, 21); reader.ReadObjectList();
        String(ref reader, 22);
        return (name, platform, storeName, String(ref reader, 23)!, String(ref reader, 24)!);
    }

    internal static (string Title, string Color) TitleDelta(byte[] bytes)
    {
        var reader = new SchemaReader(bytes);
        var result = (String(ref reader, 23)!, String(ref reader, 24)!);
        Assert.False(reader.HasMore);
        return result;
    }

    internal static Dictionary<string, PlayerTitle> Titles(byte[] bytes, bool snapshot)
    {
        var reader = new SchemaReader(bytes);
        if (snapshot)
        {
            Field(ref reader, 1); Assert.True(reader.ReadBool());
            Field(ref reader, 2); reader.ReadObjectList();
        }
        Field(ref reader, 3);
        return reader.ReadObjectList().Select(data =>
        {
            var entry = new SchemaReader(data);
            var id = String(ref entry, 1)!;
            Field(ref entry, 2);
            var info = new SchemaReader(entry.ReadBytesSpan());
            return KeyValuePair.Create(id, new PlayerTitle(String(ref info, 1)!, String(ref info, 2)!, String(ref info, 3)!));
        }).ToDictionary();
    }

    internal static string? String(ref SchemaReader reader, uint field) { Field(ref reader, field); return reader.ReadOptionalString(); }
    internal static void Field(ref SchemaReader reader, uint field) => Assert.Equal(field, reader.ReadFieldId());
}
