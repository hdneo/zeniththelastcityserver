using System.Reflection;
using HarmonyLib;

namespace ZenithClientMod;

internal sealed class CombatPortals
{
    private static CombatPortals _instance = null!;
    private readonly Func<object, object?> _payload;
    private readonly Func<object, object?> _eventName;
    private readonly PropertyInfo _graph;
    private readonly MethodInfo _getReferences;
    private readonly PropertyInfo _count;
    private readonly PropertyInfo _item;
    private readonly MethodInfo _tryCastGameObject;
    private readonly MethodInfo _isAlive;
    private readonly PropertyInfo _name;
    private readonly PropertyInfo _active;
    private readonly MethodInfo _setActive;

    private CombatPortals(MethodInfo onEvent)
    {
        var eventType = onEvent.GetParameters()[0].ParameterType;
        if (eventType.IsByRef) eventType = eventType.GetElementType()!;
        _payload = ReadMember(eventType, "Payload", out var payloadType);
        _eventName = ReadMember(payloadType, "Name", out _);
        _graph = AccessTools.Property(onEvent.DeclaringType, "graph");
        _getReferences = AccessTools.Method(_graph.PropertyType, "GetSerializedReferencesData");
        _count = AccessTools.Property(_getReferences.ReturnType, "Count");
        _item = AccessTools.Property(_getReferences.ReturnType, "Item");
        var unity = Assembly.Load("UnityEngine.CoreModule");
        var gameObject = unity.GetType("UnityEngine.GameObject", throwOnError: true)!;
        _tryCastGameObject = AccessTools.Method(_item.PropertyType, "TryCast").MakeGenericMethod(gameObject);
        _isAlive = AccessTools.Method(_item.PropertyType, "op_Implicit", [_item.PropertyType]);
        _name = AccessTools.Property(gameObject, "name");
        _active = AccessTools.Property(gameObject, "activeSelf");
        _setActive = AccessTools.Method(gameObject, "SetActive");
    }

    public static void Install(Harmony harmony)
    {
        var node = Assembly.Load("Zenith").GetType("Zenith.NOScript.NOSCustomEventNode", throwOnError: true)!;
        var onEvent = AccessTools.Method(node, "OnEvent");
        _instance = new CombatPortals(onEvent);
        harmony.Patch(onEvent, postfix: new HarmonyMethod(typeof(CombatPortals), nameof(OnSceneEvent)));
    }

    private static void OnSceneEvent(object __instance, object __0)
    {
        var patch = _instance;
        if (patch._payload(__0) is not { } payload) return;
        switch (patch._eventName(payload))
        {
            case "ZenithCombatPortalsOpen": patch.SetPortals(__instance, true); break;
            case "ZenithCombatPortalsClose": patch.SetPortals(__instance, false); break;
        }
    }

    private void SetPortals(object node, bool active)
    {
        if (_graph.GetValue(node) is not { } graph || _getReferences.Invoke(graph, null) is not { } references)
            return;

        // Each layout's combat graph holds references to its own authored portal GameObjects.
        var count = (int)_count.GetValue(references)!;
        for (var index = 0; index < count; index++)
        {
            if (_item.GetValue(references, [index]) is not { } reference ||
                _isAlive.Invoke(null, [reference]) is not true ||
                _tryCastGameObject.Invoke(reference, null) is not { } portal ||
                _name.GetValue(portal) is not string name ||
                name is not ("VFX_Portal_Enemy1_Melee" or "VFX_Portal_Enemy1_Ranged" or
                    "VFX_Portal_Enemy2_Melee" or "VFX_Portal_Enemy2_Ranged") ||
                _active.GetValue(portal) is not bool currentlyActive || currentlyActive == active)
                continue;

            _setActive.Invoke(portal, [active]);
        }
    }

    private static Func<object, object?> ReadMember(Type type, string name, out Type memberType)
    {
        if (AccessTools.Field(type, name) is { } field)
        {
            memberType = field.FieldType;
            return field.GetValue;
        }
        var property = AccessTools.Property(type, name) ?? throw new MissingMemberException(type.FullName, name);
        memberType = property.PropertyType;
        return instance => property.GetValue(instance);
    }
}
