using System.Numerics;
using System.Reflection;
using HarmonyLib;

namespace ZenithClientMod;

internal sealed class VoiceScene
{
    private sealed record Pose(Vector3 Position, Vector3 Right);
    private sealed record Remote(string Account, Vector3 Position, long SeenAt);
    private sealed record Scene(Pose? Listener, IReadOnlyDictionary<string, Vector3> Speakers, long SampledAt,
        float Near, float Far);

    private static VoiceScene _instance = null!;
    private readonly PropertyInfo _mainCamera;
    private readonly PropertyInfo _cameraTransform;
    private readonly PropertyInfo _position;
    private readonly PropertyInfo _right;
    private readonly MemberInfo _x;
    private readonly MemberInfo _y;
    private readonly MemberInfo _z;
    private readonly PropertyInfo _remoteCredentials;
    private readonly PropertyInfo _account;
    private readonly PropertyInfo _avatar;
    private readonly PropertyInfo _avatarTransform;
    private readonly PropertyInfo _managerInstance;
    private readonly MethodInfo _distances;
    private readonly PropertyInfo _near;
    private readonly PropertyInfo _far;
    private readonly Dictionary<int, Remote> _remote = new();
    private readonly MethodInfo _remoteId;
    private Scene _scene = new(null, new Dictionary<string, Vector3>(), 0, 2, 25);
    private long _lastTick;

    private VoiceScene(Type manager, Type remote)
    {
        var unity = Assembly.Load("UnityEngine.CoreModule");
        var camera = unity.GetType("UnityEngine.Camera", throwOnError: true)!;
        _mainCamera = Property(camera, "main");
        _cameraTransform = Property(camera, "transform");
        _position = Property(_cameraTransform.PropertyType, "position");
        _right = Property(_cameraTransform.PropertyType, "right");
        _x = Coordinate(_position.PropertyType, "x");
        _y = Coordinate(_position.PropertyType, "y");
        _z = Coordinate(_position.PropertyType, "z");
        _remoteCredentials = Property(remote, "credentialsHelper");
        _account = Property(_remoteCredentials.PropertyType, "PlayfabID");
        _avatar = Property(remote, "PlayerAvatar");
        _avatarTransform = Property(_avatar.PropertyType, "transform");
        _remoteId = AccessTools.Method(remote, "GetInstanceID");
        _managerInstance = Property(manager, "instance");
        _distances = AccessTools.Method(manager, "GetChannel3DProperties");
        _near = Property(_distances.ReturnType, "_conversationalDistance");
        _far = Property(_distances.ReturnType, "_audibleDistance");
    }

    public static VoiceScene Install(Harmony harmony)
    {
        var zenith = Assembly.Load("Zenith");
        var remote = zenith.GetType("Zenith.Social.VOIP.RemoteVoiceChatDisplaySystem", throwOnError: true)!;
        _instance = new VoiceScene(zenith.GetType("Zenith.VivoxManager", throwOnError: true)!, remote);
        harmony.Patch(AccessTools.Method(zenith.GetType("Zenith.ClientVoiceSystem", throwOnError: true)!, "Update"),
            postfix: new HarmonyMethod(typeof(VoiceScene), nameof(Tick)));
        harmony.Patch(AccessTools.Method(remote, "CustomUpdate"),
            prefix: new HarmonyMethod(typeof(VoiceScene), nameof(RemoteUpdated)));
        harmony.Patch(AccessTools.Method(remote, "OnDisable"),
            prefix: new HarmonyMethod(typeof(VoiceScene), nameof(RemoteRemoved)));
        return _instance;
    }

    public StereoGain Gains(string account, float volume)
    {
        var scene = Volatile.Read(ref _scene);
        if (scene.Listener is not { } listener || Environment.TickCount64 - scene.SampledAt > 500 ||
            !scene.Speakers.TryGetValue(account, out var speaker))
            return default;
        return VoiceSpatialAudio.Calculate(listener.Position, listener.Right, speaker, scene.Near, scene.Far, volume);
    }

    private static void Tick()
    {
        var scene = _instance;
        var now = Environment.TickCount64;
        if (now - scene._lastTick < 25) return;
        scene._lastTick = now;
        try
        {
            var camera = scene._mainCamera.GetValue(null);
            var transform = camera is null ? null : scene._cameraTransform.GetValue(camera);
            var pose = transform is null ? null : new Pose(scene.Vector(scene._position.GetValue(transform)!),
                scene.Vector(scene._right.GetValue(transform)!));
            foreach (var stale in scene._remote.Where(pair => now - pair.Value.SeenAt > 5000).Select(pair => pair.Key).ToArray())
                scene._remote.Remove(stale);
            var speakers = scene._remote.Values.Where(remote => now - remote.SeenAt < 1000)
                .GroupBy(remote => remote.Account, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Last().Position, StringComparer.OrdinalIgnoreCase);
            var near = 2f;
            var far = 25f;
            try
            {
                if (scene._managerInstance.GetValue(null) is { } manager && scene._distances.Invoke(manager, null) is { } distances)
                {
                    near = Convert.ToSingle(scene._near.GetValue(distances));
                    far = Convert.ToSingle(scene._far.GetValue(distances));
                }
            }
            catch (TargetInvocationException) { } // Area settings can be unavailable while crossing a gate.
            Volatile.Write(ref scene._scene, new(pose, speakers, now, near, far));
        }
        catch (TargetInvocationException)
        {
            // Unity objects can be destroyed between lifecycle callbacks during a scene change.
            Volatile.Write(ref scene._scene, new(null, new Dictionary<string, Vector3>(), now, 2, 25));
        }
    }

    private static void RemoteUpdated(object __instance)
    {
        var scene = _instance;
        try
        {
            if (scene._remoteCredentials.GetValue(__instance) is not { } credentials ||
                scene._account.GetValue(credentials) is not string { Length: > 0 } account ||
                scene._avatar.GetValue(__instance) is not { } avatar ||
                scene._avatarTransform.GetValue(avatar) is not { } transform)
                return;
            var id = (int)scene._remoteId.Invoke(__instance, null)!;
            scene._remote[id] = new(account, scene.Vector(scene._position.GetValue(transform)!), Environment.TickCount64);
        }
        catch (TargetInvocationException) { }
    }

    private static void RemoteRemoved(object __instance) =>
        _instance._remote.Remove((int)_instance._remoteId.Invoke(__instance, null)!);

    private Vector3 Vector(object value) =>
        new(Read(_x, value), Read(_y, value), Read(_z, value));

    private static MemberInfo Coordinate(Type type, string name) =>
        (MemberInfo?)type.GetField(name) ?? Property(type, name);

    private static float Read(MemberInfo member, object value) =>
        (float)(member is FieldInfo field ? field.GetValue(value)! : ((PropertyInfo)member).GetValue(value)!);

    private static PropertyInfo Property(Type type, string name) =>
        AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);
}
