Zenith community launcher for Windows x64

1. Extract the ZIP and open ZenithLauncher.exe.
2. Browse to UnityClient@Windows.exe from Zenith build 56557. Use a game
   folder your Windows account can write to.
3. Enter the server hostname from your operator, such as zenith.jazzy.land.
   Include the port if your operator specifies one.
4. Sign in and click Play. New players can select Create account first.
   Keep the launcher open when playing on an older server that uses the tunnel.

The Zenith mod and its voice libraries are inside ZenithLauncher.exe. Play
installs them when needed. If BepInEx is missing, the launcher downloads and
verifies Windows x64 Unity IL2CPP build 6.0.0-be.793+dbc82f0 directly from
https://builds.bepinex.dev/projects/bepinex_be. The community server supplies
sign-in, game APIs, and voice settings. Windows validates the public HTTPS
certificate, and the launcher sets up the game connection automatically.

Play checks for published Zenith mod updates. Select Install or update mod
to prepare the game folder before signing in. The launcher uses the bundled
mod for a first install if the server has no release available. Trust the
server when prompted if you want it to supply future updates automatically.
