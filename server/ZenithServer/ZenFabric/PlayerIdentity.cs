using Zenith.Protocol.Schema;
using ZenithServer.Accounts;

namespace ZenithServer.ZenFabric;

// These are two different enums in build 56557. In particular, zero means Unknown in
// VRPlatform but Quest 1 in ZenithRuntimePlatform.
internal enum VRPlatform : uint
{
    Unknown, WindowsSteam, WindowsOculus, Quest1, Quest2, PsnPs4, PsnPs5, PsnNgvr, Quest3,
}

internal enum RuntimePlatform : uint { Quest1, Quest2, Psvr, Pcvr, Psvr2, Quest3 }

internal static class PlayerIdentity
{
    internal static VRPlatform ReadPlatform(uint value) => value <= (uint)VRPlatform.Quest3
        ? (VRPlatform)value : throw new SchemaFormatException("Unknown VR platform");

    internal static RuntimePlatform Runtime(VRPlatform platform) => platform switch
    {
        VRPlatform.Quest1 => RuntimePlatform.Quest1,
        VRPlatform.Quest2 => RuntimePlatform.Quest2,
        VRPlatform.PsnPs4 => RuntimePlatform.Psvr,
        VRPlatform.PsnPs5 or VRPlatform.PsnNgvr => RuntimePlatform.Psvr2,
        VRPlatform.Quest3 => RuntimePlatform.Quest3,
        // The protocol has no Unknown runtime value. Legacy/simulated Windows clients
        // can report Unknown VRPlatform; do not mislabel them as Quest 1.
        _ => RuntimePlatform.Pcvr,
    };

    internal static string DisplayName(string? value, string fallback)
    {
        var clean = string.Concat((value ?? "").Where(c => !char.IsControl(c) && c is not ('<' or '>'))).Trim();
        return clean.Length == 0 ? fallback : clean[..Math.Min(clean.Length, 64)];
    }

    internal static string SelectedTitle(StoredCharacter character, IReadOnlyDictionary<string, PlayerTitle> titles) =>
        titles.ContainsKey(character.TitleId) ? character.TitleId : "";

    internal static void WriteTitle(SchemaWriter writer, StoredCharacter character, IReadOnlyDictionary<string, PlayerTitle> titles)
    {
        titles.TryGetValue(SelectedTitle(character, titles), out var title);
        writer.AddString(23, title?.Title ?? "");
        writer.AddString(24, title?.Color ?? "");
    }

    internal static void WriteTitles(SchemaWriter writer, IReadOnlyDictionary<string, PlayerTitle> titles) =>
        writer.AddMap(3, titles, (entry, id) => entry.AddString(1, id), (entry, title) =>
            entry.AddObject(2, info =>
            {
                info.AddString(1, title.Title);
                info.AddString(2, title.Description);
                info.AddString(3, title.Color);
            }));

    internal static byte[] AccountPersistence(IReadOnlyDictionary<string, PlayerTitle> titles)
    {
        var writer = new SchemaWriter();
        writer.AddBool(1, true);
        writer.AddEmptyList(2);
        WriteTitles(writer, titles);
        writer.AddEmptyList(4);
        return writer.ToArray();
    }
}
