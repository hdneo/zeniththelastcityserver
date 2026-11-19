# Connect to a community server

## Play on Windows

1. Extract `ZenithLauncher-win-x64.zip` and open `ZenithLauncher.exe`.
2. Under **Game**, browse to `UnityClient@Windows.exe` from Zenith build 56557. Select a game folder your Windows account can write to.
3. Under **Server**, enter the hostname supplied by your server operator, such as `zenith.jazzy.land`. Include the port if your operator specifies one.
4. Sign in with your launcher account and click **Play**. New players can use **Create account…** first.

Play installs the required client components into the selected game folder and starts an authenticated session. Windows validates the server's public HTTPS certificate using its existing trust store. Keep the launcher open while playing on an older server that uses the launcher tunnel.

### Where the files come from

| Component | Source |
| --- | --- |
| Zenith client mod and voice libraries | Downloaded from the selected server when missing or an update is available, and installed into `BepInEx/plugins/ZenithClientMod`. |
| BepInEx | Downloaded directly from BepInEx's official build site if needed. The launcher verifies the size and SHA-256 of the pinned Windows x64 Unity IL2CPP build `6.0.0-be.793+dbc82f0` before installing it beside the game executable. [Exact BepInEx download](https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip) |
| Community server | Provides account sign-in, game APIs, and voice settings. |

Later launches reuse a complete local installation. BepInEx may take longer to start the first time because it prepares the Unity IL2CPP files. The launcher remembers the game path, server, and username. **Remember password** stores your password using Windows user protection.

If an earlier launcher produced `Failed to find code registration or metadata registration` in the BepInEx log, close Zenith and use **Install or update mod** in the current launcher. It applies the compatibility fix to the pinned BepInEx build and keeps the original `LibCpp2IL.dll` as `LibCpp2IL.dll.zenith-original`. Start Zenith through **Play** to retry interop generation.

**Play** checks the server's release manifest before starting the game. Use **Install or update mod** to prepare the game folder before signing in. Matching complete installs are reused. Missing files or a changed release trigger a download from the selected server. The server must publish a compatible release for a first install. Using the mod in-game requires a server with public API TLS enabled.

The launcher asks before trusting a server to supply executable mod updates. Approve sources you trust to install code on your PC. Subsequent updates from that HTTPS address are automatic. The launcher verifies the archive size and SHA-256 and retains the previous mod in `.zenith-previous-client-mod` in the game folder.

## In-game voice

On servers with community voice enabled, use Zenith's existing microphone and deafen buttons. Microphone mute stops transmission. Deafen stops transmission and silences incoming voice. Voice room membership follows your zone and gate changes, and saved player mute and block settings apply.

Voices are positioned relative to your headset and the other player's avatar. They pan as you turn and fade with distance. The in-game voice volume slider controls the mix. Use the input and output arrows to select a Windows device. The mod saves your choices and temporarily uses the Windows default communications device if a selected device is disconnected.

## Build the player bundle

From the repository root, run this with the .NET 8 SDK installed.

```powershell
./tools/publish-zenith-launcher.ps1
```

Share `tools/ZenithLauncher/bin/Release/net8.0-windows/win-x64/ZenithLauncher-win-x64.zip` with players. They extract it and use the included launcher and quick-start instructions. The launcher includes the .NET runtime. Publish the client mod separately using the server instructions.

Server operators can follow the [public server setup](06_Server.md#public-server-for-the-windows-launcher). The [local development guide](Local_Development_Client.md) covers compatibility testing with the original client.
