using System.Reflection;
using BepInEx;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace ZenithClientMod;

[BepInPlugin("land.jazzy.zenith.api", "Zenith Community API", "0.5.7")]
public sealed class ApiRedirect : BasePlugin
{
    private const string PluginId = "land.jazzy.zenith.api";
    internal const string SessionHeader = "X-Zenith-Session";
    private static readonly HashSet<string> UpstreamHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "skywave.zenithmmo.com",
        "nexus.zenithmmo.com",
        "4bb7b.playfabapi.com",
        "844ee.playfabapi.com",
        "d4889.playfabapi.com",
        "ramenvr.sfo3.digitaloceanspaces.com",
    };
    private static Uri? _origin;
    private static PropertyInfo? _requestUrl;
    private static PropertyInfo? _redirectLimit;
    private static MethodInfo? _setRequestHeader;
    private static PropertyInfo? _playFabRequestType;
    private static object? _playFabUnityWebRequest;
    private static string? _session;

    public override void Load()
    {
        var address = Environment.GetEnvironmentVariable("ZENITH_API_ORIGIN");
        if (string.IsNullOrWhiteSpace(address))
        {
            Log.LogInfo("Community API inactive because the launcher did not supply a server origin.");
            return;
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.Host.Length == 0 ||
            origin.AbsolutePath != "/" || origin.Query.Length != 0 ||
            origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
            throw new InvalidOperationException("ZENITH_API_ORIGIN must be an HTTPS origin.");

        _origin = origin;
        _session = Environment.GetEnvironmentVariable("ZENITH_API_SESSION");
        Environment.SetEnvironmentVariable("ZENITH_API_SESSION", null);
        var harmony = new Harmony(PluginId);
        var unityRequests = Assembly.Load("UnityEngine.UnityWebRequestModule")
            .GetType("UnityEngine.Networking.UnityWebRequest", throwOnError: true)!;
        _requestUrl = unityRequests.GetProperty("url") ?? throw new MissingMemberException(unityRequests.FullName, "url");
        if (_session is not null)
        {
            _redirectLimit = unityRequests.GetProperty("redirectLimit")
                ?? throw new MissingMemberException(unityRequests.FullName, "redirectLimit");
            _setRequestHeader = unityRequests.GetMethod("SetRequestHeader", [typeof(string), typeof(string)])
                ?? throw new MissingMethodException(unityRequests.FullName, "SetRequestHeader");
        }
        harmony.Patch(RequiredMethod(unityRequests, "SendWebRequest"),
            prefix: new HarmonyMethod(typeof(ApiRedirect), nameof(BeforeSend)));

        // PlayFab can use HttpWebRequest instead of UnityWebRequest on Windows.
        var playFab = Assembly.Load("Playfab");
        if (_session is not null)
        {
            // Use the same UnityWebRequest hook for PlayFab so the session stays on the community origin.
            var settings = playFab.GetType("PlayFab.PlayFabSettings", throwOnError: true)!;
            _playFabRequestType = settings.GetProperty("RequestType")
                ?? throw new MissingMemberException(settings.FullName, "RequestType");
            _playFabUnityWebRequest = Enum.Parse(_playFabRequestType.PropertyType, "UnityWebRequest");
            var plugins = playFab.GetType("PlayFab.PluginManager", throwOnError: true)!;
            harmony.Patch(RequiredMethod(plugins, "CreatePlayFabTransportPlugin"),
                prefix: new HarmonyMethod(typeof(ApiRedirect), nameof(UseUnityRequestsForPlayFab)));
        }
        foreach (var type in new[] { "PlayFab.PlayFabApiSettings", "PlayFab.PlayFabSettings" })
            harmony.Patch(RequiredMethod(playFab.GetType(type, throwOnError: true)!, "GetFullUrl"),
                postfix: new HarmonyMethod(typeof(ApiRedirect), nameof(AfterPlayFabUrl)));

        Log.LogInfo($"Community API origin: {origin.GetLeftPart(UriPartial.Authority)}");
        try
        {
            CombatPortals.Install(harmony);
        }
        catch (Exception ex)
        {
            Log.LogWarning($"Could not install the Shifting Isles portal hook: {ex.Message}");
        }
        if (Environment.GetEnvironmentVariable("ZENITH_VOICE_ENABLED") != "1")
        {
            Log.LogInfo("Community voice is disabled in the launcher configuration.");
            return;
        }
        var voiceHooks = new Harmony(PluginId + ".voice");
        Log.LogInfo("Activating community voice.");
        try { StartVoice(voiceHooks, origin); }
        catch (Exception ex)
        {
            Log.LogError($"Community voice startup failed ({ex.GetType().Name}): {ex.Message}");
            voiceHooks.UnpatchSelf();
        }
    }

    private void StartVoice(Harmony harmony, Uri origin)
    {
        var controls = GameVoiceControls.Install(harmony);
        var devices = new VoiceDevices(Config);
        var panel = GameVoicePanel.Install(harmony, devices, message => Log.LogWarning(message));
        var scene = VoiceScene.Install(harmony);
        var client = new VoiceClient(origin, _session, controls, devices, panel, scene, message =>
        {
            panel.SetStatus(message);
            Log.LogInfo(message);
        }, message => Log.LogInfo(message));
        client.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => client.Stop();
        Log.LogInfo("Community voice enabled. Use Zenith's mute and deafen controls.");
    }

    private static MethodBase RequiredMethod(Type type, string name) =>
        AccessTools.DeclaredMethod(type, name) ?? throw new MissingMethodException(type.FullName, name);

    private static void UseUnityRequestsForPlayFab() => _playFabRequestType!.SetValue(null, _playFabUnityWebRequest);

    private static void BeforeSend(object __instance)
    {
        if (_requestUrl!.GetValue(__instance) is not string url) return;
        if (Redirect(url) is { } replacement)
        {
            _requestUrl.SetValue(__instance, replacement);
            url = replacement;
        }

        if (_session is not null && Uri.TryCreate(url, UriKind.Absolute, out var target) &&
            target.Scheme == Uri.UriSchemeHttps && target.UserInfo.Length == 0 && target.Port == _origin!.Port &&
            target.IdnHost.Equals(_origin.IdnHost, StringComparison.OrdinalIgnoreCase))
        {
            _redirectLimit!.SetValue(__instance, 0);
            _setRequestHeader!.Invoke(__instance, [SessionHeader, _session]);
        }
    }

    private static void AfterPlayFabUrl(ref string __result)
    {
        if (Redirect(__result) is { } replacement) __result = replacement;
    }

    private static string? Redirect(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps ||
            source.UserInfo.Length != 0 || !UpstreamHosts.Contains(source.IdnHost))
            return null;
        return _origin!.GetLeftPart(UriPartial.Authority) + source.PathAndQuery + source.Fragment;
    }
}
