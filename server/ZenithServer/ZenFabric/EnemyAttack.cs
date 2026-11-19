using System.Text.Json;
using Zenith.Protocol.Schema;

namespace ZenithServer.ZenFabric;

internal sealed record EnemyAttack(int Index, string Name, float Weight, float Range, float MinRange,
    int Cooldown, int InitialDelay, float MinHealth, float MaxHealth, float[] Stages, int Duration,
    int Node, int From, int To, EnemyAttack.AttackCue[] Cues, EnemyAttack.AttackMovement[] Movement)
{
    internal byte[] InterruptionInfo { get; set; } = [];
    internal int DamageCues { get; set; }
    internal bool RequiresGroundContact { get; set; }
    internal AttackCue[] Warnings { get; set; } = [];
    internal AttackCue[] Effects { get; set; } = [];

    internal sealed record AttackCue(int At, AttackArea? Area = null, AttackShot? Shot = null, int WarnAt = -1, int EffectAt = -1);

    internal sealed record AttackArea(int Shape, float Radius, float Inner, float Angle, float Length, float Width,
        float Height, float X, float Y, float Z, float Rotation, bool Targeted, string Effect, int Indicator,
        float Push = 0, float PushSpeed = 0, float PullStop = 0, bool PushFromCaster = false,
        string? VfxBank = null, uint VfxIndex = 0, float VfxHeight = 0);

    internal sealed record AttackShot(string Prefab, int Parameter, int Index, float Speed, float X, float Y, float Z,
        bool Gravity = false, int Fuse = 0, float Blast = 0);

    internal sealed record AttackMovement(int From, int To, float Range, float Stop, float Speed);

    private sealed record Profile(string[] Prefabs, EnemyAttack[] Attacks);

    private static readonly Dictionary<string, EnemyAttack[]> Profiles = Load();

    public static EnemyAttack[] For(string prefab) => Profiles.TryGetValue(prefab, out var attacks) ? attacks
        : throw new InvalidDataException($"No attack profile for {prefab}");

    internal static readonly HashSet<string> ProjectilePrefabs = Profiles.Values.SelectMany(attacks => attacks)
        .SelectMany(attack => attack.Cues).Where(cue => cue.Shot is not null)
        .Select(cue => cue.Shot!.Prefab).ToHashSet(StringComparer.Ordinal);

    private static Dictionary<string, EnemyAttack[]> Load()
    {
        using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "ClientData", "enemy_attacks.json"));
        var profiles = JsonSerializer.Deserialize<Profile[]>(input, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        }) ?? throw new InvalidDataException("Missing enemy attack profiles");
        var result = new Dictionary<string, EnemyAttack[]>(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            foreach (var attack in profile.Attacks)
            {
                attack.InterruptionInfo = WriteInterruptionInfo(attack);
                attack.RequiresGroundContact = attack.Cues.All(cue => cue.Area is null && cue.Shot is null);
                attack.Warnings = attack.Cues.Where(cue => cue.Area is not null && cue.WarnAt >= 0)
                    .OrderBy(cue => cue.WarnAt).ToArray();
                attack.Effects = attack.Cues.Where(cue => cue.Area?.VfxBank is not null && cue.EffectAt >= 0)
                    .OrderBy(cue => cue.EffectAt).ToArray();
                attack.DamageCues = attack.Cues.Select(cue => cue.Shot is null ? (cue.At, 0, 0) :
                    (cue.At, cue.Shot.Parameter + 1, cue.Shot.Index + 1)).Distinct().Count();
            }
            foreach (var prefab in profile.Prefabs) result.Add(prefab, profile.Attacks);
        }
        return result;
    }

    private static byte[] WriteInterruptionInfo(EnemyAttack attack)
    {
        if (attack.Name == "Rapid Shot")
        {
            // The stock Rapid Shot event includes a trigger on the first stage.
            return Convert.FromHexString(
                "010002000000250000000100000200010000000300000400010000000500010000000900000000003333B33E" +
                "01000018000000010000020001000000030000040001000000050000000000" +
                "0200000000000300000400010A00000052617069642053686F74050000");
        }
        var stage = new SchemaWriter();
        stage.AddBool(1, false);
        stage.AddInt32(2, 0);
        stage.AddBool(3, false);
        stage.AddInt32(4, 1);
        stage.AddEmptyList(5);
        var info = new SchemaWriter();
        info.AddObjectList(1, Enumerable.Repeat(stage, attack.Stages.Length).ToArray());
        info.AddEmptyList(2);
        info.AddBool(3, false);
        info.AddString(4, attack.Name);
        info.AddBool(5, false);
        return info.ToArray();
    }

    public byte[] Start((float X, float Y, float Z) position, float yaw, long target, long now)
    {
        var update = new SchemaWriter();
        update.AddObject(1007, action =>
        {
            action.AddInt32(1, Index);
            action.AddObject(2, location =>
            {
                location.AddFloat(1, position.X);
                location.AddFloat(2, position.Y);
                location.AddFloat(3, position.Z);
            });
            action.AddFloat(3, yaw);
            action.AddEntityId(4, target, isOption: true);
            action.WriteFieldId(5);
            action.WriteInt32(Stages.Length);
            foreach (var duration in Stages) action.WriteFloat(duration);
            action.AddBytes(6, InterruptionInfo);
            action.AddBool(7, false);
            action.AddInt64(8, now);
        });
        return update.ToArray();
    }

    public static byte[] ProjectileSpawned(long projectile, AttackShot shot)
    {
        var update = new SchemaWriter();
        update.AddObject(1015, spawned =>
        {
            spawned.AddEntityId(1, projectile);
            spawned.AddInt32(2, shot.Parameter);
            spawned.AddInt32(3, shot.Index);
        });
        return update.ToArray();
    }

    public static byte[] Warn(AttackArea area, (float X, float Y, float Z) center, float yaw, float seconds)
    {
        var update = new SchemaWriter();
        update.AddObject(1007, indicator =>
        {
            indicator.AddInt32(1, area.Shape);
            indicator.AddFloat(2, area.Radius);
            indicator.AddFloat(3, seconds);
            indicator.AddObject(4, location =>
            {
                location.AddObject(1, coords => CharacterEntities.IntAbsolute(coords, center.X, center.Y, center.Z));
                WriteAreaFacing(location, yaw + area.Rotation * (MathF.PI / 180));
                location.AddEmptyOption(3);
                for (uint field = 4; field <= 9; field++) location.AddEmptyOption(field);
            });
            indicator.AddBool(5, false);
            indicator.AddFloat(6, area.Angle, isOption: true);
            indicator.AddFloat(7, area.Width, isOption: true);
            indicator.AddFloat(8, area.Length, isOption: true);
            indicator.AddInt32(9, area.Indicator);
            indicator.AddEmptyOption(10);
            indicator.AddEmptyOption(11);
            indicator.AddString(12, area.Effect);
            indicator.AddInt64(13, 0);
        });
        return update.ToArray();
    }

    internal static void WriteAreaFacing(SchemaWriter location, float yaw)
    {
        // The client uses EventLocation.Normal as forward for attack warnings and VFX.
        location.AddObject(2, direction =>
            CharacterEntities.IntAbsolute(direction, MathF.Sin(yaw), 0, MathF.Cos(yaw)), isOption: true);
    }

    public static byte[] Knockback(float distance, float speed, float x, float z)
    {
        var update = new SchemaWriter();
        update.AddObject(1014, knockback =>
        {
            knockback.AddFloat(1, distance);
            knockback.AddFloat(2, speed);
            knockback.AddObject(3, direction => CharacterEntities.IntAbsolute(direction, x, 0, z));
        });
        return update.ToArray();
    }
}
