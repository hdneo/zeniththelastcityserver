using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace ZenithLauncher;

internal static class GameModInstaller
{
    public const string GameExecutable = "UnityClient@Windows.exe";
    public const int DirectSessionAssemblyMajor = 2;
    private const string PluginName = "ZenithClientMod";
    private const string ReleaseReceipt = ".zenith-release";
    private static readonly string[] LoaderFiles =
    [
        "winhttp.dll", "doorstop_config.ini", "dotnet/coreclr.dll", "dotnet/hostpolicy.dll", "dotnet/System.Private.CoreLib.dll",
        "BepInEx/core/BepInEx.Unity.IL2CPP.dll", "BepInEx/core/BepInEx.Core.dll", "BepInEx/core/0Harmony.dll",
        "BepInEx/core/Il2CppInterop.Runtime.dll", Cpp2IlCompatibility.RelativePath,
    ];
    private static readonly string[] ModFiles =
    [
        "ZenithClientMod.dll", "livekit_ffi.dll", "LivekitRtc.dll", "Google.Protobuf.dll",
        "NAudio.Core.dll", "NAudio.Wasapi.dll", "System.Threading.Channels.dll",
    ];

    public static FileStream LockGame(string game)
    {
        CheckGame(game);
        return new FileStream(Path.Combine(Path.GetDirectoryName(game)!, ".zenith-install.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    public static async Task<bool> EnsureInstalledAsync(string game, HttpClient http, Uri server,
        ClientModRelease? release, bool directApiSession, IProgress<string> status)
    {
        var gameDirectory = Path.GetDirectoryName(game)!;
        var cpp2IlPath = Path.Combine(gameDirectory, Cpp2IlCompatibility.RelativePath);
        var plugins = Path.Combine(gameDirectory, "BepInEx", "plugins");
        var modDirectory = Path.Combine(plugins, PluginName);
        var standaloneMod = Path.Combine(plugins, PluginName + ".dll");
        var previousMod = Path.Combine(gameDirectory, ".zenith-previous-client-mod");
        if (Directory.Exists(previousMod) && !Directory.Exists(modDirectory))
        {
            CheckGameClosed(game);
            CheckInstallPath(gameDirectory, previousMod);
            CheckInstallPath(gameDirectory, modDirectory);
            Directory.CreateDirectory(plugins);
            Directory.Move(previousMod, modDirectory);
        }

        var installedRelease = ReadInstalledRelease(modDirectory);
        var hasMod = installedRelease is not null || HasFiles(modDirectory, ModFiles);
        var hasLoader = HasFiles(gameDirectory, LoaderFiles);
        var needsUpdate = release is not null && installedRelease != release.Sha256;
        var needsBundledUpgrade = directApiSession && (!hasMod || !SupportsDirectSession(modDirectory));
        var replaceMod = needsUpdate || needsBundledUpgrade;
        var cpp2IlPatch = Cpp2IlCompatibility.Prepare(cpp2IlPath);
        if (hasLoader && hasMod && !replaceMod && cpp2IlPatch is null && !File.Exists(standaloneMod))
            return false;

        CheckGameClosed(game);
        var staging = Path.Combine(gameDirectory, $".zenith-install-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var stagedMod = Path.Combine(staging, "mod");
        var created = new List<string>();
        string? standaloneBackup = null;
        try
        {
            var files = new List<InstallFile>();
            if (replaceMod)
            {
                if (needsUpdate) status.Report("Downloading the Zenith mod update…");
                using var mod = needsUpdate ? await release!.DownloadAsync(http, server).ConfigureAwait(false) : OpenBundledMod();
                StageUpdate(mod, stagedMod, needsUpdate ? release!.Sha256 : null);
                if (directApiSession && !SupportsDirectSession(stagedMod))
                    throw new InvalidDataException("The selected mod package does not support the server's direct HTTPS session.");
            }
            else if (!hasMod)
            {
                using var mod = OpenBundledMod();
                Stage(mod, stagedMod, gameDirectory, modDirectory, ModFiles, files);
            }
            if (!hasLoader)
            {
                status.Report("Downloading BepInEx for Windows x64…");
                using var loader = await DownloadLoaderAsync().ConfigureAwait(false);
                Stage(loader, Path.Combine(staging, "loader"), gameDirectory, gameDirectory, LoaderFiles, files);
            }

            if (File.Exists(standaloneMod))
            {
                CheckInstallPath(gameDirectory, standaloneMod);
                if (AssemblyName.GetAssemblyName(standaloneMod).Name != PluginName)
                    throw new IOException($"Another plugin uses {Path.GetFileName(standaloneMod)}.");
            }

            CheckGameClosed(game);
            status.Report("Installing Zenith client components…");
            foreach (var file in files.OrderBy(file => Path.GetFileName(file.Destination) == "winhttp.dll"))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file.Destination)!);
                var temporary = file.Destination + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    File.Copy(file.Source, temporary);
                    File.Move(temporary, file.Destination);
                    created.Add(file.Destination);
                }
                finally { File.Delete(temporary); }
            }

            cpp2IlPatch ??= hasLoader ? null : Cpp2IlCompatibility.Prepare(cpp2IlPath);
            if (cpp2IlPatch is not null)
            {
                CheckInstallPath(gameDirectory, cpp2IlPath);
                status.Report("Applying the Zenith BepInEx compatibility fix…");
                Cpp2IlCompatibility.Install(cpp2IlPath, cpp2IlPatch);
            }

            // Keep the old manually installed DLL as a backup without loading a second copy.
            if (File.Exists(standaloneMod))
            {
                var backup = standaloneMod + $".{Guid.NewGuid():N}.bak";
                File.Move(standaloneMod, backup);
                standaloneBackup = backup;
            }

            if (replaceMod)
                ReplaceMod(gameDirectory, stagedMod, modDirectory, previousMod);
            return needsUpdate;
        }
        catch
        {
            foreach (var file in created)
            {
                try { File.Delete(file); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (standaloneBackup is not null)
                File.Move(standaloneBackup, standaloneMod);
            throw;
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Stream OpenBundledMod() => typeof(GameModInstaller).Assembly.GetManifestResourceStream("ZenithLauncher.ZenithClientMod.zip")
        ?? throw new InvalidOperationException("Use the packaged launcher or install the Zenith mod manually.");

    private static bool SupportsDirectSession(string directory)
    {
        var path = Path.Combine(directory, PluginName + ".dll");
        try { return File.Exists(path) && AssemblyName.GetAssemblyName(path).Version?.Major >= DirectSessionAssemblyMajor; }
        catch (BadImageFormatException) { return false; }
    }

    private static void CheckGameClosed(string game)
    {
        var running = false;
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(GameExecutable)))
        {
            using (process)
            {
                try { running |= string.Equals(process.MainModule?.FileName, game, StringComparison.OrdinalIgnoreCase); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { running |= !process.HasExited; }
            }
        }
        if (running) throw new IOException("Close Zenith before installing the mod.");
    }

    private static string? ReadInstalledRelease(string directory)
    {
        var receipt = new FileInfo(Path.Combine(directory, ReleaseReceipt));
        if (!receipt.Exists || receipt.Length is <= 64 or > 16384) return null;
        var lines = File.ReadAllLines(receipt.FullName);
        if (lines.Length < 2 || lines[0].Length != 64) return null;
        var files = lines[1..];
        return files.Contains(PluginName + ".dll", StringComparer.OrdinalIgnoreCase) &&
            files.All(IsModFileName) && HasFiles(directory, files) ? lines[0] : null;
    }

    private static void StageUpdate(Stream package, string staging, string? sha256)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read);
        const long maxExpandedSize = 128 * 1024 * 1024;
        if (archive.Entries.Count > 64 || archive.Entries.Any(entry => entry.Length is <= 0 or > maxExpandedSize ||
            !IsModFileName(entry.FullName)) ||
            archive.Entries.Sum(entry => entry.Length) > maxExpandedSize)
            throw new InvalidDataException("The server's mod update archive contains invalid files.");

        var files = archive.Entries.Select(entry => entry.FullName).ToArray();
        if (!files.Contains(PluginName + ".dll", StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The server's mod update archive is missing ZenithClientMod.dll.");
        archive.ExtractToDirectory(staging);
        if (!HasFiles(staging, files))
            throw new InvalidDataException("The server's mod update archive is incomplete.");
        if (sha256 is not null)
            File.WriteAllLines(Path.Combine(staging, ReleaseReceipt), files.Prepend(sha256));
    }

    private static bool IsModFileName(string name) => name.Length <= 240 &&
        name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    private static void ReplaceMod(string gameDirectory, string staging, string destination, string previous)
    {
        CheckInstallPath(gameDirectory, destination);
        CheckInstallPath(gameDirectory, previous);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (Directory.Exists(previous)) Directory.Delete(previous, recursive: true);
        var hadPrevious = Directory.Exists(destination);
        if (hadPrevious) Directory.Move(destination, previous);
        try { Directory.Move(staging, destination); }
        catch
        {
            if (hadPrevious) Directory.Move(previous, destination);
            throw;
        }
    }

    private static void CheckGame(string game)
    {
        var directory = Path.GetDirectoryName(game)!;
        var dataDirectory = Path.GetFileNameWithoutExtension(game) + "_Data";
        using var binary = new PEReader(File.OpenRead(game));
        if (!Path.GetFileName(game).Equals(GameExecutable, StringComparison.OrdinalIgnoreCase) ||
            binary.PEHeaders.CoffHeader.Machine != Machine.Amd64 ||
            !File.Exists(Path.Combine(directory, "GameAssembly.dll")) ||
            !File.Exists(Path.Combine(directory, dataDirectory, "il2cpp_data", "Metadata", "global-metadata.dat")))
            throw new InvalidDataException("Select the Windows x64 IL2CPP Zenith game executable.");
    }

    private static bool HasFiles(string directory, string[] expected) =>
        expected.All(name => IsNonempty(Path.Combine(directory, name)));

    private static bool IsNonempty(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.Length > 0;
    }

    private static void Stage(Stream package, string staging, string gameDirectory, string destination,
        string[] required, List<InstallFile> files)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, leaveOpen: true);
        archive.ExtractToDirectory(staging);
        if (!HasFiles(staging, required))
            throw new InvalidDataException("The client package is incomplete.");

        foreach (var source in Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(staging, source);
            if (relative == "changelog.txt") continue;
            var target = Path.Combine(destination, relative);
            CheckInstallPath(gameDirectory, target);

            if (File.Exists(target))
            {
                using var existing = File.OpenRead(target);
                using var expected = File.OpenRead(source);
                if (existing.Length == expected.Length)
                {
                    var installedHash = SHA256.HashData(existing);
                    var sourceHash = SHA256.HashData(expected);
                    if (installedHash.AsSpan().SequenceEqual(sourceHash) || Cpp2IlCompatibility.IsFixedCopy(sourceHash, installedHash))
                        continue;
                }
                throw new IOException($"The existing file differs from the bundled version: {target}");
            }
            files.Add(new(source, target));
        }
    }

    private static void CheckInstallPath(string gameDirectory, string target)
    {
        for (var path = target; !path.Equals(gameDirectory, StringComparison.OrdinalIgnoreCase); path = Path.GetDirectoryName(path)!)
            if ((File.Exists(path) || Directory.Exists(path)) && File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"The install path contains a link: {path}");
    }

    private static async Task<MemoryStream> DownloadLoaderAsync()
    {
        using var manifest = typeof(GameModInstaller).Assembly.GetManifestResourceStream("ZenithLauncher.BepInExPackage.json")!;
        var package = JsonSerializer.Deserialize<LoaderPackage>(manifest)!;
        using var downloader = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try
        {
            using var reply = await downloader.GetAsync(package.Url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            reply.EnsureSuccessStatusCode();
            await using var body = await reply.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var bytes = new byte[package.Size + 1];
            var length = await body.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).ConfigureAwait(false);
            if (length != package.Size ||
                !Convert.ToHexString(SHA256.HashData(bytes.AsSpan(0, length))).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The BepInEx download failed its size or checksum check.");
            return new MemoryStream(bytes, 0, length, writable: false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            throw new IOException("Could not download BepInEx. Check your connection and try Play again.", ex);
        }
    }

    private sealed record InstallFile(string Source, string Destination);
    private sealed record LoaderPackage(string Url, int Size, string Sha256);
}
