using System.Reflection;
using HarmonyLib;

namespace ZenithClientMod;

internal sealed class GameVoiceControls
{
    private static GameVoiceControls _controls = null!;
    private readonly PropertyInfo _muted;
    private readonly PropertyInfo _deafened;
    private readonly PropertyInfo _micToggle;
    private readonly PropertyInfo _deafenToggle;
    private readonly PropertyInfo _button;
    private readonly PropertyInfo _interactable;
    private readonly PropertyInfo _initFailedText;
    private readonly PropertyInfo _textGameObject;
    private readonly MethodInfo _setActive;
    private readonly MethodInfo _sendDeafened;
    private readonly MethodInfo? _displayAlert;
    private readonly SemaphoreSlim _worldChanged = new(0, 1);
    private string? _queuedAlert;
    private int _snapshot = 3;
    private volatile bool _loggedOut;

    public int Snapshot => Volatile.Read(ref _snapshot);
    public bool CanHear => !_loggedOut && (Snapshot & 2) == 0;
    public static bool CanTalk(int snapshot) => (snapshot & 3) == 0;
    public bool LoggedOut => _loggedOut;
    public event Action? Changed;

    private GameVoiceControls(Type manager, Type panel, Type voiceInterface)
    {
        // Il2CppInterop exposes native fields as managed properties.
        _muted = Property(manager, "isMuted");
        _deafened = Property(manager, "isDeafened");
        _micToggle = Property(panel, "micToggle");
        _deafenToggle = Property(panel, "deafenToggle");
        _button = Property(_micToggle.PropertyType, "button");
        _interactable = Property(_button.PropertyType, "interactable");
        _initFailedText = Property(panel, "initFailedText");
        _textGameObject = Property(_initFailedText.PropertyType, "gameObject");
        _setActive = Method(_textGameObject.PropertyType, "SetActive");
        _sendDeafened = Method(voiceInterface, "SendDeafenedUpdate");
        if (manager.Assembly.GetType("Zenith.UI.PlayerHUDAlertManager") is { } hud)
            _displayAlert = AccessTools.Method(hud, "DisplayCustomAlert", [typeof(string)]);
    }

    public static GameVoiceControls Install(Harmony harmony)
    {
        var zenith = Assembly.Load("Zenith");
        var manager = zenith.GetType("Zenith.VivoxManager", throwOnError: true)!;
        var refresh = zenith.GetType("RefreshVoiceChat", throwOnError: true)!;
        var refreshCoroutine = refresh.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
            .SingleOrDefault(type => type.Name.Contains("DoRefreshCoro", StringComparison.Ordinal))
            ?? throw new MissingMemberException(refresh.FullName, "DoRefreshCoro state machine");
        var panel = zenith.GetType("Zenith.VoiceChatSettingsUI", throwOnError: true)!;
        var voiceInterface = zenith.GetType("Zenith.Social.VOIP.ClientVoiceChatInterface", throwOnError: true)!;
        _controls = new GameVoiceControls(manager, panel, voiceInterface);
        SyncGameState();

        harmony.Patch(Method(manager, "Awake"), postfix: Patch(nameof(SyncGameState)));
        harmony.Patch(Method(manager, "SetIsMuted"), prefix: Patch(nameof(SetMuted)));
        harmony.Patch(Method(manager, "SetIsDeafened"), prefix: Patch(nameof(SetDeafened)));
        harmony.Patch(Method(panel, "OnEnable"), postfix: Patch(nameof(EnableButtons)));
        harmony.Patch(Method(manager, "LogIn"), prefix: Patch(nameof(SkipVivox)));
        harmony.Patch(Method(manager, "LogOut"), prefix: Patch(nameof(SkipVivox)));
        harmony.Patch(Method(manager, "JoinChannel"), prefix: Patch(nameof(SkipVivox)));
        harmony.Patch(Method(manager, "JoinChannel_as"), prefix: Patch(nameof(SkipVivox)));
        harmony.Patch(Method(manager, "LeaveChannel"), prefix: Patch(nameof(SkipVivox)));
        harmony.Patch(Method(manager, "LeaveCurrentGlobalChannel"), prefix: Patch(nameof(SkipVivox)));
        harmony.Patch(Method(refresh, "RefreshVoiceManager"), prefix: Patch(nameof(SkipVivox)));
        // The native gate callback can start DoRefreshCoro without calling RefreshVoiceManager.
        harmony.Patch(Method(refreshCoroutine, "MoveNext"), prefix: Patch(nameof(FinishVivoxRefresh)));
        harmony.Patch(Method(manager, "OnPlayerLoginSuccess"), postfix: Patch(nameof(WorldChanged)));
        harmony.Patch(Method(manager, "SetCurrentVoiceChatInstance"), postfix: Patch(nameof(WorldChanged)));
        harmony.Patch(Method(manager, "OnCurrentInstancedAreaChanged"), prefix: Patch(nameof(UseCommunityRoom)));
        if (zenith.GetType("Zenith.Instancing.ClientPlayerWorldSystem") is { } world &&
            AccessTools.Method(world, "OnWorldLoaded") is { } onLoaded)
            harmony.Patch(onLoaded, postfix: Patch(nameof(WorldChanged)));
        if (_controls._displayAlert is not null && zenith.GetType("Zenith.ClientVoiceSystem") is { } voice &&
            AccessTools.Method(voice, "Update") is { } update)
            harmony.Patch(update, postfix: Patch(nameof(DisplayQueuedAlert)));
        harmony.Patch(Method(manager, "OnLogout_LeaveCurrentChannel"), prefix: Patch(nameof(HandleLogout)));
        harmony.Patch(Method(manager, "OnApplicationQuit"), prefix: Patch(nameof(HandleLogout)));
        return _controls;
    }

    private static void SyncGameState()
    {
        // Read the game's current settings, including values restored before opening the panel.
        _controls.SetFlags(_controls._muted.GetValue(null) is true, _controls._deafened.GetValue(null) is true);
    }

    private static bool SetMuted(bool __0)
    {
        _controls._muted.SetValue(null, __0);
        SyncGameState();
        return false;
    }

    private static bool SetDeafened(bool __0)
    {
        _controls._deafened.SetValue(null, __0);
        SyncGameState();
        _controls._sendDeafened.Invoke(null, new object[] { __0 });
        return false;
    }

    private static bool SkipVivox() => false;

    private static bool FinishVivoxRefresh(ref bool __result)
    {
        __result = false;
        return false;
    }

    private static bool UseCommunityRoom()
    {
        WorldChanged();
        return false;
    }

    private void SetFlags(bool muted, bool deafened)
    {
        var flags = (muted ? 1 : 0) | (deafened ? 2 : 0);
        var previous = Snapshot;
        if ((previous & 3) == flags) return;
        // Version changes discard mic frames captured before a mute/unmute cycle.
        Volatile.Write(ref _snapshot, unchecked((previous | 3) + 1) | flags);
        Changed?.Invoke();
    }

    private static void EnableButtons(object __instance)
    {
        SyncGameState();
        var controls = _controls;
        foreach (var toggle in new[] { controls._micToggle, controls._deafenToggle })
            if (toggle.GetValue(__instance) is { } widget && controls._button.GetValue(widget) is { } button)
                controls._interactable.SetValue(button, true);
        if (controls._initFailedText.GetValue(__instance) is { } text && controls._textGameObject.GetValue(text) is { } gameObject)
            controls._setActive.Invoke(gameObject, new object[] { false });
    }

    private static void WorldChanged()
    {
        // Character login can restore these flags after VivoxManager.Awake ran.
        SyncGameState();
        _controls._loggedOut = false;
        _controls.Wake();
    }

    private static void HandleLogout()
    {
        _controls._loggedOut = true;
        Interlocked.Exchange(ref _controls._queuedAlert, null);
        Volatile.Write(ref _controls._snapshot, unchecked(_controls.Snapshot + 4));
        _controls.Changed?.Invoke();
        _controls.Wake();
    }

    private void Wake()
    {
        try { _worldChanged.Release(); }
        catch (SemaphoreFullException) { }
    }

    public void AnnounceRoomChange() =>
        Interlocked.Exchange(ref _queuedAlert, "Reconnecting voice chat…");

    private static void DisplayQueuedAlert()
    {
        if (!_controls.LoggedOut && Interlocked.Exchange(ref _controls._queuedAlert, null) is { } message)
            _controls._displayAlert?.Invoke(null, [message]);
    }

    public Task WaitForWorldChangeAsync(TimeSpan timeout, CancellationToken stopping) =>
        _worldChanged.WaitAsync(timeout, stopping);

    private static HarmonyMethod Patch(string name) => new(typeof(GameVoiceControls), name);
    private static MethodInfo Method(Type type, string name) =>
        AccessTools.Method(type, name) ?? throw new MissingMethodException(type.FullName, name);
    private static PropertyInfo Property(Type type, string name) =>
        AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);
}
