using System.Reflection;
using HarmonyLib;

namespace ZenithClientMod;

internal sealed class GameVoicePanel
{
    private static GameVoicePanel _instance = null!;
    private readonly VoiceDevices _devices;
    private readonly PropertyInfo _managerVolume;
    private readonly PropertyInfo _managerInstance;
    private readonly Dictionary<string, PropertyInfo> _fields;
    private readonly PropertyInfo _onClick;
    private readonly MethodInfo _removeListeners;
    private readonly MethodInfo _addListener;
    private readonly MethodInfo _convertAction;
    private readonly Action<string> _warn;
    private volatile float _volume = 1;
    private string _status = "Connecting";

    private GameVoicePanel(Type manager, Type panel, VoiceDevices devices, Action<string> warn)
    {
        _devices = devices;
        _warn = warn;
        _managerVolume = Property(manager, "volume");
        _managerInstance = Property(manager, "instance");
        _fields = new[] { "inputDevice", "availableInputDevices", "outputDevice", "availableOutputDevices",
            "btnInputPrev", "btnInputNext", "btnOutputPrev", "btnOutputNext", "channelState", "vivoxClientState",
            "loginSessionState" }.ToDictionary(name => name, name => Property(panel, name));
        _onClick = Property(_fields["btnInputPrev"].PropertyType, "onClick");
        var action = Assembly.Load("UnityEngine.CoreModule").GetType("UnityEngine.Events.UnityAction", throwOnError: true)!;
        _removeListeners = Method(_onClick.PropertyType, "RemoveAllListeners", Type.EmptyTypes);
        _addListener = Method(_onClick.PropertyType, "AddListener", [action]);
        _convertAction = Method(action, "op_Implicit", [typeof(Action)]);
    }

    public float Volume => _volume;
    public void SetStatus(string status) => Volatile.Write(ref _status, status);

    public static GameVoicePanel Install(Harmony harmony, VoiceDevices devices, Action<string> warn)
    {
        var zenith = Assembly.Load("Zenith");
        var manager = zenith.GetType("Zenith.VivoxManager", throwOnError: true)!;
        var panel = zenith.GetType("Zenith.UI.VoicePanelController", throwOnError: true)!;
        _instance = new(manager, panel, devices, warn);
        harmony.Patch(AccessTools.Method(manager, "AdjustVolume"),
            prefix: new HarmonyMethod(typeof(GameVoicePanel), nameof(VolumeChanged)));
        harmony.Patch(AccessTools.Method(manager, "Awake"),
            postfix: new HarmonyMethod(typeof(GameVoicePanel), nameof(ManagerAwake)));
        harmony.Patch(AccessTools.Method(panel, "UpdateVivoxDevices"),
            prefix: Patch(nameof(RefreshDevices)));
        harmony.Patch(AccessTools.Method(panel, "UpdatevivoxStatus"),
            prefix: new HarmonyMethod(typeof(GameVoicePanel), nameof(RenderStatus)));
        harmony.Patch(AccessTools.Method(panel, "Awake"), postfix: Patch(nameof(BindDeviceButtons)));
        harmony.Patch(AccessTools.Method(panel, "OnShowing"),
            postfix: new HarmonyMethod(typeof(GameVoicePanel), nameof(PanelOpened)));
        return _instance;
    }

    private static bool VolumeChanged(object __instance)
    {
        var adjustment = Math.Clamp(Convert.ToSingle(_instance._managerVolume.GetValue(__instance)), -50, 50);
        _instance._volume = adjustment <= -50 ? 0 : MathF.Pow(10, adjustment / 20);
        return false;
    }

    private static void ManagerAwake(object __instance) => VolumeChanged(__instance);

    private static void BindDeviceButtons(object __instance)
    {
        _instance.Bind(__instance, "btnInputPrev", true, -1);
        _instance.Bind(__instance, "btnInputNext", true, 1);
        _instance.Bind(__instance, "btnOutputPrev", false, -1);
        _instance.Bind(__instance, "btnOutputNext", false, 1);
    }

    private void Bind(object panel, string name, bool input, int direction)
    {
        if (_fields[name].GetValue(panel) is not { } button || _onClick.GetValue(button) is not { } click) return;
        Action cycle = () => Cycle(panel, input, direction);
        var listener = _convertAction.Invoke(null, [cycle]);
        // Awake installs the stock Vivox listeners at runtime. Keep any scene listeners.
        _removeListeners.Invoke(click, null);
        _addListener.Invoke(click, [listener]);
    }

    private static void PanelOpened(object __instance)
    {
        if (_instance._managerInstance.GetValue(null) is { } manager) VolumeChanged(manager);
        RefreshDevices(__instance);
        RenderStatus(__instance);
    }

    private static bool RefreshDevices(object __instance)
    {
        try { _instance._devices.Refresh(); }
        catch (System.Runtime.InteropServices.COMException ex) { _instance.DeviceError(ex); }
        RenderDevices(__instance);
        return false;
    }

    private static void Cycle(object panel, bool input, int direction)
    {
        try { _instance._devices.Cycle(input, direction); }
        catch (System.Runtime.InteropServices.COMException ex) { _instance.DeviceError(ex); }
        RenderDevices(panel);
        RenderStatus(panel);
    }

    private void DeviceError(System.Runtime.InteropServices.COMException ex)
    {
        SetStatus("Windows audio devices unavailable");
        _warn($"Could not enumerate Windows audio endpoints: {ex.Message}");
    }

    private static bool RenderDevices(object __instance)
    {
        var panel = _instance;
        panel.Text(__instance, "inputDevice", panel._devices.SelectedName(true));
        panel.Text(__instance, "outputDevice", panel._devices.SelectedName(false));
        panel.Text(__instance, "availableInputDevices", string.Join("\n", panel._devices.Snapshot.Inputs.Select(device => device.Name)));
        panel.Text(__instance, "availableOutputDevices", string.Join("\n", panel._devices.Snapshot.Outputs.Select(device => device.Name)));
        foreach (var name in new[] { "btnInputPrev", "btnInputNext", "btnOutputPrev", "btnOutputNext" })
            if (panel._fields[name].GetValue(__instance) is { } button)
                Property(button.GetType(), "interactable").SetValue(button, true);
        return false;
    }

    private static bool RenderStatus(object __instance)
    {
        _instance.Text(__instance, "channelState", "Positional voice");
        _instance.Text(__instance, "vivoxClientState", "Community voice");
        _instance.Text(__instance, "loginSessionState", Volatile.Read(ref _instance._status));
        return false;
    }

    private void Text(object panel, string field, string value)
    {
        if (_fields[field].GetValue(panel) is { } label)
            Property(label.GetType(), "text").SetValue(label, value);
    }

    private static HarmonyMethod Patch(string name) => new(typeof(GameVoicePanel), name);
    private static PropertyInfo Property(Type type, string name) =>
        AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);
    private static MethodInfo Method(Type type, string name, Type[] parameters) =>
        AccessTools.Method(type, name, parameters) ?? throw new MissingMethodException(type.FullName, name);
}
