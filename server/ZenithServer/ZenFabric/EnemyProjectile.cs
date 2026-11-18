using System.Numerics;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

namespace ZenithServer.ZenFabric;

internal sealed class EnemyProjectile
{
    private const float HitRadius = 0.85f;
    private const float PlayerCenter = 1.05f;

    public StoredEntity Entity { get; }
    public long Shooter { get; }
    public int Damage { get; }
    private readonly Vector3 _origin;
    private readonly Vector3 _destination;
    private readonly long _firedAt;
    private readonly double _durationMs;
    private readonly EnemyAttack.AttackShot _shot;
    private readonly uint _rotation;
    private readonly float _arc;
    private readonly EncounterCollision _collision;
    private Vector3 _previousPosition;
    private bool _stopped;

    public EnemyProjectile(ZenFabricRuntime rt, (string Realm, string Area) space, EncounterCollision collision,
        EnemyAttack.AttackShot shot, long shooter, int damage,
        (float X, float Y, float Z) source, (double X, double Y, double Z) aim, float range, uint rotation, long now)
    {
        Shooter = shooter;
        Damage = damage;
        _firedAt = now;
        _shot = shot;
        _rotation = rotation;
        _collision = collision;
        var yaw = (float)Math.Atan2(aim.X - source.X, aim.Z - source.Z);
        var muzzle = new Vector3(source.X + shot.X * MathF.Cos(yaw) + shot.Z * MathF.Sin(yaw), source.Y + shot.Y,
            source.Z - shot.X * MathF.Sin(yaw) + shot.Z * MathF.Cos(yaw));
        var direction = PlayerPosition(aim) - muzzle;
        direction = direction.LengthSquared() < 0.001f ? Vector3.UnitZ : Vector3.Normalize(direction);
        _origin = _previousPosition = muzzle;
        _destination = shot.Gravity ? new Vector3((float)aim.X, (float)aim.Y + 0.15f, (float)aim.Z) : _origin + direction * range;
        _arc = shot.Gravity ? Math.Clamp(Vector3.Distance(_origin, _destination) * 0.22f, 1, 5) : 0;
        _durationMs = Math.Max(100, Vector3.Distance(_origin, _destination) / shot.Speed * 1000);
        var start = (_origin.X, _origin.Y, _origin.Z);
        var visibleEnd = shot.Gravity ? _destination
            : Vector3.Lerp(_origin, _destination, collision.Trace(_origin, _destination));
        var end = (visibleEnd.X, visibleEnd.Y, visibleEnd.Z);
        var timestamp = now / 1000d;

        Entity = rt.CreateAreaEntity(space,
        [
            new(Ids.Metadata, StandardComponents.Metadata(shot.Prefab)),
            new(Ids.Position, StandardComponents.Position(start.X, start.Y, start.Z)),
            new(3016, [1, 0, 0, 2, 0, 0]), // Both transforms are server-owned.
            new(StarterWeapons.Ownable, EmptyOwners()),
            new(StarterWeapons.Projectile, Parameters(shooter, _origin)),
            new(2028, [1, 0, 0, 0, 128, 63]), // Time scale 1.
            new(Ids.ZSyncComponent, CharacterEntities.ZSyncSnapshot(start, 0, rotation: rotation,
                timestamp: timestamp, motion: shot.Gravity ? null : (end, shot.Speed))),
        ]);
        // The remote transform also subscribes to the linear-motion update.
        if (shot.Gravity) return;
        var update = new SchemaWriter();
        CharacterEntities.WriteLinearMotion(update, end, timestamp, shot.Speed);
        rt.ReplaceComponentSnapshot(Entity, Ids.ZSyncComponent, Entity.Components[Ids.ZSyncComponent].Data, update.ToArray());
    }

    public bool Advance(ZenFabricRuntime rt, long now, IEnumerable<WorkerConnection> workers,
        Func<WorkerConnection, EnemyEncounters.Player?> getPlayer,
        out EnemyEncounters.Player? hit)
    {
        hit = null;
        if (_stopped) return now >= _firedAt + _shot.Fuse;
        var travel = Math.Clamp((now - _firedAt) / _durationMs, 0, 1);
        var current = Vector3.Lerp(_origin, _destination, (float)travel);
        current.Y += (float)(4 * _arc * travel * (1 - travel));
        var step = current - _previousPosition;
        var stepLength = step.LengthSquared();
        var terrain = _collision.Trace(_previousPosition, current);
        var first = terrain;
        if (stepLength > 0 && _shot.Fuse == 0)
        {
            foreach (var worker in workers)
            {
                if (getPlayer(worker) is not { } player) continue;
                var center = PlayerPosition(player.Position);
                if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z)) continue;
                var fraction = Math.Clamp(Vector3.Dot(center - _previousPosition, step) / stepLength, 0, 1);
                if (fraction > first || terrain < 1 && fraction >= terrain ||
                    Vector3.DistanceSquared(center, _previousPosition + step * fraction) > HitRadius * HitRadius ||
                    _collision.Trace(_previousPosition, center) < 1) continue;
                first = fraction;
                hit = player;
            }
        }
        if (hit is not null) current = _previousPosition + step * first;
        else if (terrain < 1)
        {
            // Keep the blast on the same side of the surface as the incoming projectile.
            var beforeImpact = Math.Max(0, terrain - 0.03f / MathF.Sqrt(stepLength));
            current = _previousPosition + step * beforeImpact;
            _stopped = true;
        }
        if (_shot.Gravity && current != _previousPosition)
        {
            var pose = (current.X, current.Y, current.Z);
            var position = StandardComponents.Position(pose.X, pose.Y, pose.Z);
            rt.ReplaceComponentSnapshot(Entity, Ids.Position, position, position);
            var update = new SchemaWriter();
            CharacterEntities.WriteZSyncPose(update, pose, _rotation);
            update.AddDouble(5, now / 1000d);
            rt.ReplaceComponentSnapshot(Entity, Ids.ZSyncComponent,
                CharacterEntities.ZSyncSnapshot(pose, 0, rotation: _rotation, timestamp: now / 1000d), update.ToArray());
        }
        _previousPosition = current;
        var reachedTarget = hit is not null;
        if (_shot.Blast > 0) hit = null;
        return reachedTarget || (_stopped || travel >= 1) && now >= _firedAt + _shot.Fuse;
    }

    public bool InBlast((double X, double Y, double Z) position)
    {
        if (_shot.Blast <= 0) return false;
        var target = PlayerPosition(position);
        return Vector3.DistanceSquared(target, _previousPosition) <= _shot.Blast * _shot.Blast &&
            _collision.Trace(_previousPosition, target) == 1;
    }

    private static Vector3 PlayerPosition((double X, double Y, double Z) position) =>
        new((float)position.X, (float)position.Y + PlayerCenter, (float)position.Z);

    private static byte[] EmptyOwners()
    {
        var w = new SchemaWriter();
        w.AddEmptyList(1);
        return w.ToArray();
    }

    private static byte[] Parameters(long shooter, Vector3 origin)
    {
        var w = new SchemaWriter();
        w.AddObject(1, parameters =>
        {
            parameters.AddString(1, null);
            parameters.AddObject(2, motion =>
            {
                motion.AddObject(1, location => CharacterEntities.IntAbsolute(location, origin.X, origin.Y, origin.Z));
                motion.AddObject(2, offset =>
                {
                    for (uint field = 1; field <= 3; field++) offset.AddFloat(field, 0);
                });
                motion.AddFloat(3, -1);
            });
            parameters.AddEmptyList(3);
            parameters.AddInt32(4, 0);
            parameters.AddBool(5, false);
            parameters.AddString(6, null);
            parameters.AddEntityId(7, shooter);
            parameters.AddEntityId(8, 0);
            parameters.AddBool(9, false);
            parameters.AddBool(10, false);
            parameters.AddString(11, null);
            parameters.AddFloat(12, 1, isOption: true);
            parameters.AddBool(13, true);
            parameters.AddString(14, null);
            parameters.AddBool(15, false);
        });
        w.AddFloat(2, 0);
        w.AddInt32(3, 0);
        return w.ToArray();
    }
}
