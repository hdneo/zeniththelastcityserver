using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ZenithLauncher;

internal static class Cpp2IlCompatibility
{
    public const string RelativePath = "BepInEx/core/LibCpp2IL.dll";
    private static readonly byte[] OriginalHash = Convert.FromHexString(
        "DD3BD5417CAC3FD203B906A90DBAE6719136E61F43C2B4EED55F56242BB10A14");
    private static readonly byte[] FixedHash = Convert.FromHexString(
        "50C1AC834A0657DE34364C9F7B473225BB1D8AD4867E6DD42684B2866171DCA7");

    public static byte[]? Prepare(string path)
    {
        // BepInEx be.793 ships Cpp2IL development.1452. Its scan rejects Zenith's
        // 0xC6BAE method specs. Patch only the exact upstream assembly we ship.
        if (new FileInfo(path) is not { Exists: true, Length: 312320 }) return null;

        var bytes = File.ReadAllBytes(path);
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(OriginalHash)) return null;

        // Operand of ldc.i4 in BinarySearcher.FindMetadataRegistrationPost24_5.
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x14ff, 4), 0xD0000);
        bytes[0x3089c] = (byte)'D'; // Keep the scanner's diagnostic consistent with the new limit.
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(FixedHash))
            throw new InvalidDataException("The Zenith BepInEx compatibility patch failed verification.");

        return bytes;
    }

    public static bool IsFixedCopy(ReadOnlySpan<byte> originalHash, ReadOnlySpan<byte> installedHash) =>
        originalHash.SequenceEqual(OriginalHash) && installedHash.SequenceEqual(FixedHash);

    public static void Install(string path, byte[] bytes)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Replace(temporary, path, path + ".zenith-original");
        }
        finally { File.Delete(temporary); }
    }
}
