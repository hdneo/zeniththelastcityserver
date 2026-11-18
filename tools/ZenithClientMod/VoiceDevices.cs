using BepInEx.Configuration;
using NAudio.CoreAudioApi;

namespace ZenithClientMod;

internal sealed record VoiceDevice(string Id, string Name);
internal sealed record VoiceDeviceList(VoiceDevice[] Inputs, VoiceDevice[] Outputs, string? InputId, string? OutputId);

internal sealed class VoiceDevices
{
    private readonly ConfigEntry<string> _input;
    private readonly ConfigEntry<string> _output;
    private VoiceDeviceList _devices = new(Array.Empty<VoiceDevice>(), Array.Empty<VoiceDevice>(), null, null);

    public VoiceDevices(ConfigFile config)
    {
        _input = config.Bind("Voice", "InputDevice", "", "Windows capture endpoint ID. Empty follows the Windows default communications device.");
        _output = config.Bind("Voice", "OutputDevice", "", "Windows render endpoint ID. Empty follows the Windows default communications device.");
    }

    public VoiceDeviceList Snapshot => Volatile.Read(ref _devices);

    public void Refresh()
    {
        using var enumerator = new MMDeviceEnumerator();
        var inputs = Enumerate(enumerator, DataFlow.Capture);
        var outputs = Enumerate(enumerator, DataFlow.Render);
        Volatile.Write(ref _devices, new(inputs, outputs,
            Resolve(enumerator, inputs, _input.Value, DataFlow.Capture),
            Resolve(enumerator, outputs, _output.Value, DataFlow.Render)));
    }

    public void Cycle(bool input, int direction)
    {
        Refresh();
        var selection = input ? _input : _output;
        var list = input ? Snapshot.Inputs : Snapshot.Outputs;
        var index = Math.Max(0, Array.FindIndex(list, device => device.Id == selection.Value));
        selection.Value = list[(index + direction + list.Length) % list.Length].Id;
        Refresh();
    }

    public string SelectedName(bool input)
    {
        var selected = input ? _input.Value : _output.Value;
        var list = input ? Snapshot.Inputs : Snapshot.Outputs;
        return list.FirstOrDefault(device => device.Id == selected)?.Name ?? "Windows default (saved device unavailable)";
    }

    private static VoiceDevice[] Enumerate(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var devices = new List<VoiceDevice> { new("", "Windows default communications device") };
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device) devices.Add(new(device.ID, device.FriendlyName));
        }
        return devices.ToArray();
    }

    private static string? Resolve(MMDeviceEnumerator enumerator, VoiceDevice[] devices, string saved, DataFlow flow)
    {
        if (saved.Length > 0 && devices.Any(device => device.Id == saved)) return saved;
        var role = enumerator.HasDefaultAudioEndpoint(flow, Role.Communications) ? Role.Communications : Role.Console;
        if (!enumerator.HasDefaultAudioEndpoint(flow, role)) return null;
        using var device = enumerator.GetDefaultAudioEndpoint(flow, role);
        return device.ID;
    }
}
