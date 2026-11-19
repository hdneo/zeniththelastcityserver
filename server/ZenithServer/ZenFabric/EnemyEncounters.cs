using System.Globalization;
using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;
using static ZenithServer.ZenFabric.EncounterCatalog;

namespace ZenithServer.ZenFabric;

internal sealed class EnemyEncounters(double minibossChance, int regularDropEvery, ILogger log)
{
    private const uint Animation = 1002;
    private const uint Lootable = 2011;
    private const int SpawnEffectLeadMs = 800;
    private const int CloseSpawnPortalsAfterMs = 1500;
    private const float InitialStaggerScalar = 2;
    private const float ThresholdGateRadius = 12;

    private sealed class Encounter(Definition definition, EncounterNavigation? navigation)
    {
        public Definition Definition { get; set; } = definition;
        public EncounterNavigation? Navigation { get; } = navigation;
        public PriorityQueue<SpawnPoint, long> Replacements { get; } = new();
        public PriorityQueue<(SpawnPoint Point, bool CountsForWave), long> PendingSpawns { get; } = new();
        public int WaveIndex { get; set; } = -1;
        public long StartWaveAt { get; set; }
        public long EnableBossPortalsAt { get; set; }
        public long CloseWavePortalsAt { get; set; }
        public string? PortalCloseEvent { get; set; }
        public int Alive { get; set; }
        public int RemainingReplacements { get; set; }
        public long SpawnMinibossAt { get; set; }
        public StoredEntity? SignalEntity { get; set; }
        public IslandPublicEvent? PublicEvent { get; set; }
        public FinaleSoulCollection? Souls { get; set; }
        public int PublishedSouls { get; set; }
        public bool Alerted { get; set; }
        public long NextHealAt { get; set; }
        public int Defeated { get; set; }
        public int MostDefeated { get; set; }
        public long NextClockUpdate { get; set; }
        public long SelectBossAt { get; set; }
    }

    private sealed class AreaRun(IReadOnlyList<Definition> definitions, IslandFinales.Route? finale,
        IReadOnlyDictionary<string, EncounterNavigation> navigation, EncounterCollision collision, long startedAt)
    {
        public EncounterCollision Collision { get; } = collision;
        public Encounter[] Encounters { get; } = definitions.Concat(finale?.Encounters ?? []).Select(definition =>
            new Encounter(definition, navigation.GetValueOrDefault(definition.NavigationId ?? definition.Anchor?.Id ?? ""))).ToArray();
        public IslandFinales.Route? Finale { get; } = finale;
        public ReimaginedSessionResults? Results { get; } = finale is null ? null : new(startedAt);
        public int FinaleCleared { get; set; }
        public long NextFinaleAt { get; set; }
        public Dictionary<string, StoredEntity> Signals { get; } = new(StringComparer.Ordinal);
        public List<Enemy> Enemies { get; } = new();
        public List<EnemyProjectile> Shots { get; } = new();
        public int IslandsCleared { get; set; }
        public int Shards { get; set; }
        public int BossTier { get; set; }
        public int ThresholdFailures { get; set; }
        public bool FinaleFinished { get; set; }
        public Dictionary<long, IslandRewardChest> Chests { get; } = [];
        public (StoredEntity Entity, int RequiredIslands)? Threshold { get; set; }
    }

    private sealed class Enemy(SpawnPoint spawn, Encounter encounter, bool countsForWave, long now)
    {
        public SpawnPoint Spawn { get; } = spawn;
        public Encounter Encounter { get; } = encounter;
        public bool CountsForWave { get; } = countsForWave;
        public StoredEntity? Entity { get; set; }
        public (float X, float Y, float Z) Position { get; set; } = spawn.Position;
        public int? NavigationCell { get; set; }
        public int? RouteGoal { get; set; }
        public int? RouteStart { get; set; }
        public Queue<int> Route { get; set; } = [];
        public long PlanRouteAt { get; set; }
        public int Health { get; set; } = spawn.Kind.Health;
        public int Vulnerability { get; set; } = spawn.Kind.MaxVulnerability;
        public long? StaggerStartedAt { get; set; }
        public long AilmentUntil { get; set; }
        public TripleShotExposure? ArmorExposure { get; set; }
        public HashSet<long> Contributors { get; } = [];
        public long Target { get; set; }
        public long LastAttacker { get; set; }
        public long PreferAttackerUntil { get; set; }
        public bool Approaching { get; set; } = spawn.Approach is not null;
        public long NextAttack { get; set; }
        public long CombatStartedAt { get; set; }
        public EnemyAttack[] Attacks { get; } = EnemyAttack.For(spawn.Kind.Prefab);
        public Dictionary<int, long> AttackReadyAt { get; } = [];
        public ActiveAttack? Action { get; set; }
        public int ComboState { get; set; }
        public int ComboSteps { get; set; }
        public long RemoveAt { get; set; }
        public float Speed { get; set; }
        public uint Rotation { get; set; } = spawn.Rotation;
        public double TransformTimestamp { get; set; } = now / 1000d;
    }

    private sealed record ActiveAttack(EnemyAttack Definition, Player Target, (float X, float Y, float Z) Origin,
        float Yaw, long StartedAt)
    {
        public int NextCue { get; set; }
        public int NextWarning { get; set; }
        public int NextEffect { get; set; }
        public Dictionary<EnemyAttack.AttackCue, (float X, float Y, float Z)> AreaCenters { get; } = [];
    }

    internal readonly record struct Player(long WorkerId, long CharacterId, (double X, double Y, double Z) Position);
    internal sealed record Defeat(long EnemyId, (float X, float Y, float Z) Position, int Experience, bool DropsLoot,
        bool Boss, HashSet<long> Contributors);

    private readonly Dictionary<(string Realm, string Area), AreaRun> _areas = new();
    private readonly Dictionary<long, Enemy> _byId = new();
    private readonly IReadOnlyDictionary<string, EncounterNavigation> _navigation = EncounterNavigation.Load();
    private readonly Dictionary<string, (EncounterCollision Collision, IslandFinales.Route? Finale)> _preparedAreas =
        new(StringComparer.Ordinal);

    public void PrepareAreas(IEnumerable<WorldEntry.Area> areas)
    {
        foreach (var area in areas)
            _preparedAreas.Add(area.Prefab, (EncounterCollision.Load(area), IslandFinales.For(area.Prefab)));
    }

    public void Enter(ZenFabricRuntime rt, WorkerConnection worker, WorldEntry.Area? area, long characterId)
    {
        if (worker.SharedSpace is not { } space) return;
        if (_areas.TryGetValue(space, out var existing))
        {
            if (worker.Session is { } player) existing.Results?.Join(characterId, player.PlayFabId);
            return;
        }
        if (area is null || ForArea(area) is not { } definitions) return;
        var (collision, finale) = _preparedAreas[area.Prefab];
        var run = new AreaRun(definitions, finale, _navigation, collision, Environment.TickCount64);
        _areas.Add(space, run);
        if (worker.Session is { } session) run.Results?.Join(characterId, session.PlayFabId);
        if (ProgressForArea(area) is { } progress)
        {
            var threshold = EncounterSignals.Create(rt, space, progress.Anchor, progress.RequiredIslands);
            run.Signals.Add(progress.Anchor.Id, threshold);
            run.Threshold = (threshold, progress.RequiredIslands);
        }
        foreach (var encounter in run.Encounters)
        {
            if (encounter.Definition.Anchor is not { } anchor) continue;
            if (!run.Signals.TryGetValue(anchor.Id, out var signal))
            {
                signal = EncounterSignals.Create(rt, space, anchor);
                run.Signals.Add(anchor.Id, signal);
            }
            encounter.SignalEntity = signal;
            if (encounter.Definition.BossRushEffects)
                EncounterSignals.SetBossRushWave(rt, encounter.SignalEntity, 0,
                    encounter.Definition.Waves.Select(wave => wave.Spawns.Length).ToArray());
        }
        if (run.Finale is not null && run.Encounters[^1].SignalEntity is { } pinnacle)
        {
            EncounterSignals.SendEvent(rt, pinnacle, "ResetPinnacleEvents");
            var pinnacleWaves = run.Encounters.Where(encounter => encounter.SignalEntity == pinnacle)
                .SelectMany(encounter => encounter.Definition.Waves);
            foreach (var wave in pinnacleWaves)
                if (wave.EndEvent is { } endEvent)
                    EncounterSignals.SendEvent(rt, pinnacle, endEvent);
        }
    }

    public byte[]? SessionResults(WorkerConnection worker) =>
        worker.Session is { } player && worker.SharedSpace is { } space && _areas.TryGetValue(space, out var run)
            ? run.Results?.Write(player.PlayFabId, Environment.TickCount64)
            : null;

    public void RecordPlayerHit(StoredEntity character, long attacker, int damage, bool killed)
    {
        if (character.SharedSpace is { } space && _areas.TryGetValue(space, out var run))
            run.Results?.HitPlayer(character.Id, _byId.GetValueOrDefault(attacker)?.Spawn.Kind.Name, damage, killed);
    }

    public void RecordFall(StoredEntity character)
    {
        if (character.SharedSpace is { } space && _areas.TryGetValue(space, out var run))
            run.Results?.Fall(character.Id);
    }

    public (float X, float Y, float Z)? WaterCheckpoint(WorkerConnection worker, (double X, double Y, double Z) position)
    {
        if (worker.SharedSpace is not { } space || !_areas.TryGetValue(space, out var run) ||
            !run.Collision.IsInWater(position)) return null;
        return run.Encounters.Where(encounter => encounter.Definition.Checkpoint is not null &&
                encounter.Definition.Finale is { Boss: false, Collect: null } && IsInArena(encounter.Definition, position))
            .MinBy(encounter => HorizontalDistanceSquared(encounter.Definition.Center, position))?.Definition.Checkpoint;
    }

    public bool Hit(ZenFabricRuntime rt, WorkerConnection worker, long target, long attacker, int damage,
        (double X, double Y, double Z) impact, (double X, double Y, double Z) origin, double range, long now,
        bool canApplyAilment, out Defeat? defeat)
    {
        var enemy = FindProjectileTarget(worker, target, impact, origin, range, now);
        defeat = enemy is null ? null : ApplyProjectileDamage(rt, enemy, attacker, damage, now, canApplyAilment);
        return enemy is not null;
    }

    public bool HitTripleShot(ZenFabricRuntime rt, WorkerConnection worker, long target, long attacker, int damage,
        (double X, double Y, double Z) impact, (double X, double Y, double Z) origin, double range, long now, bool charged,
        Action<Defeat> award)
    {
        if (worker.SharedSpace is not { } space || FindProjectileTarget(worker, target, impact, origin, range, now) is not { } direct)
            return false;

        var area = _areas[space];
        var nearby = area.Enemies.Where(enemy => enemy != direct && CanHit(enemy, space, now) &&
            HorizontalDistanceSquared(impact, enemy.Position) <= 1 && Math.Abs(impact.Y - enemy.Position.Y) <= 2.5 &&
            DistanceSquared(origin, enemy.Position) <= range * range &&
            area.Collision.HasLineOfSight(direct.Position, enemy.Position)).ToArray();
        if (ApplyProjectileDamage(rt, direct, attacker, damage, now, exposesArmor: charged) is { } directDefeat)
            award(directDefeat);
        foreach (var enemy in nearby)
        {
            if (CanHit(enemy, space, now) &&
                ApplyProjectileDamage(rt, enemy, attacker, damage, now, exposesArmor: charged) is { } defeat)
                award(defeat);
        }
        return true;
    }

    private Enemy? FindProjectileTarget(WorkerConnection worker, long target, (double X, double Y, double Z) impact,
        (double X, double Y, double Z) origin, double range, long now) =>
        worker.SharedSpace is { } space && _byId.TryGetValue(target, out var enemy) && CanHit(enemy, space, now) &&
        DistanceSquared(impact, enemy.Position) <= enemy.Spawn.Kind.HitRadius * enemy.Spawn.Kind.HitRadius &&
        DistanceSquared(origin, enemy.Position) <= range * range ? enemy : null;

    private static bool CanHit(Enemy enemy, (string Realm, string Area) space, long now) =>
        enemy.Entity?.SharedSpace == space && enemy.Health > 0 &&
        (enemy.Encounter.PublicEvent is not { } timed || now < timed.EndsAt);

    private Defeat? ApplyProjectileDamage(ZenFabricRuntime rt, Enemy enemy, long attacker, int damage, long now,
        bool canApplyAilment = false, bool exposesArmor = false)
    {
        var entity = enemy.Entity!;
        if (enemy.ArmorExposure is { } exposure) damage = damage * exposure.DamageTakenPercent(now) / 100;
        var dealt = Math.Min(damage, enemy.Health);
        enemy.Encounter.Alerted = true;
        enemy.LastAttacker = attacker;
        enemy.Contributors.Add(attacker);
        enemy.PreferAttackerUntil = now + 6000;
        enemy.Health -= dealt;
        var run = _areas[entity.SharedSpace!.Value];
        run.Results?.HitEnemy(attacker, enemy.Spawn.Kind.Name, dealt, enemy.Health == 0);
        if (canApplyAilment && enemy.Health > 0 && Random.Shared.Next(100) < 60)
            enemy.AilmentUntil = now + 5_000;
        if (exposesArmor && enemy.Health > 0)
            (enemy.ArmorExposure ??= new()).Apply(now);
        if (enemy.StaggerStartedAt is null)
        {
            enemy.Vulnerability = Math.Max(0, enemy.Vulnerability - dealt);
            if (enemy.Vulnerability == 0 && enemy.Health > 0)
            {
                SetSpeed(rt, enemy, 0);
                SetStagger(rt, enemy, now);
            }
        }
        var update = HealthUpdate(enemy.Health, dealt, attacker, entity.Id, enemy.Vulnerability);
        rt.ReplaceComponentSnapshot(entity, CharacterEntities.PublicActorStats,
            Stats(enemy), update.ToArray());
        if (enemy.Health == 0)
        {
            enemy.Action = null;
            UpdateTarget(rt, enemy, 0, now);
            SetSpeed(rt, enemy, 0);
            enemy.RemoveAt = now + 2000;
            var boss = !enemy.CountsForWave || enemy.Encounter.Definition.BossRushEffects ||
                enemy.Encounter.Definition.Finale?.Boss == true;
            var dropsLoot = boss || (regularDropEvery > 0 && enemy.Encounter.Defeated % regularDropEvery == 0);
            if (enemy.CountsForWave)
            {
                enemy.Encounter.Defeated++;
                enemy.Encounter.PublicEvent?.Publish(rt, now, enemy.Encounter.Defeated);
            }
            // Retrying a timed-out wave does not roll shards again for the same objective progress.
            if (!boss && enemy.Encounter.Defeated > enemy.Encounter.MostDefeated &&
                run.Finale is { } route && run.Encounters[^1].WaveIndex < 0 &&
                run.Shards < route.ShardsPerTier * 3 &&
                Random.Shared.Next(100) <= 50)
            {
                run.Shards = Math.Min(run.Shards + route.ShardsPerDrop, route.ShardsPerTier * 3);
                var pinnacle = run.Encounters[^1].SignalEntity!;
                EncounterSignals.SetShardProgress(rt, pinnacle, run.Shards, enemy.Position);
            }
            enemy.Encounter.MostDefeated = Math.Max(enemy.Encounter.MostDefeated, enemy.Encounter.Defeated);
            // The finale chest supplies the Pinnacle loot. Preserve direct drops for other bosses.
            var defeat = new Defeat(entity.Id, enemy.Position, enemy.Spawn.Kind.Experience,
                dropsLoot && enemy.Encounter.Definition.Finale?.Boss != true, boss, enemy.Contributors);
            if (enemy.CountsForWave) EnemyDefeated(enemy.Encounter, enemy.Spawn, now);
            return defeat;
        }
        return null;
    }

    public void Tick(ZenFabricRuntime rt, long now, Func<WorkerConnection, Player?> getPlayer,
        Action<Player, long, int> damagePlayer, Action<WorkerConnection, long[]> publishAggro)
    {
        if (_areas.Count == 0) return;
        foreach (var (space, run) in _areas.ToArray())
        {
            var workers = rt.WorkersInArea(space);
            if (workers.Count == 0)
            {
                foreach (var enemy in run.Enemies) Remove(rt, enemy);
                foreach (var shot in run.Shots) rt.DeleteEntity(shot.Entity.Id, null);
                foreach (var signal in run.Signals.Values) rt.DeleteEntity(signal.Id, null);
                foreach (var chest in run.Chests.Values) rt.DeleteEntity(chest.Entity.Id, null);
                foreach (var encounter in run.Encounters)
                {
                    if (encounter.PublicEvent is { } active) rt.DeleteEntity(active.Entity.Id, null);
                    encounter.Souls?.Remove(rt);
                }
                _areas.Remove(space);
                continue;
            }

            foreach (var encounter in run.Encounters)
                AdvanceEncounter(rt, space, run, encounter, workers, getPlayer, now);

            for (var i = run.Shots.Count - 1; i >= 0; i--)
            {
                var shot = run.Shots[i];
                if (!shot.Advance(rt, now, workers, getPlayer, out var hit)) continue;
                if (hit is { } victim) damagePlayer(victim, shot.Shooter, shot.Damage);
                foreach (var worker in workers)
                    if (getPlayer(worker) is { } player && shot.InBlast(player.Position))
                        damagePlayer(player, shot.Shooter, shot.Damage);
                rt.DeleteEntity(shot.Entity.Id, null);
                run.Shots.RemoveAt(i);
            }

            for (var i = run.Enemies.Count - 1; i >= 0; i--)
            {
                var enemy = run.Enemies[i];
                if (enemy.Health == 0)
                {
                    if (now >= enemy.RemoveAt)
                    {
                        Remove(rt, enemy);
                        run.Enemies.RemoveAt(i);
                    }
                    continue;
                }
                // Re-read eligible players between enemies because an attack can down a player.
                var target = ChooseTarget(enemy, workers, getPlayer, now);
                TickEnemy(rt, space, run, enemy, target, workers, getPlayer, now, damagePlayer);
            }

            foreach (var encounter in run.Encounters)
                RegenerateEnemies(rt, run, encounter, workers, getPlayer, now);

            var targeting = run.Enemies.Where(enemy => enemy.Health > 0 && enemy.Target != 0 && enemy.Entity is not null)
                .ToLookup(enemy => enemy.Target, enemy => enemy.Entity!.Id);
            foreach (var worker in workers)
            {
                RefreshEnemyVitals(rt, worker, now);
                var aggro = getPlayer(worker) is { } player ? targeting[player.CharacterId].Order().ToArray() : [];
                publishAggro(worker, aggro);
            }
        }
    }

    private void RefreshEnemyVitals(ZenFabricRuntime rt, WorkerConnection worker, long now)
    {
        while (worker.EnemyVitals.TryPeek(out var entityId, out var dueAt) && dueAt <= now)
        {
            worker.EnemyVitals.Dequeue();
            if (!worker.VisibleEntities.Contains(entityId) ||
                !_byId.TryGetValue(entityId, out var enemy) ||
                enemy.Entity?.SharedSpace != worker.SharedSpace || enemy.Health <= 0) continue;

            var update = HealthUpdate(enemy.Health, vulnerability: enemy.Vulnerability);
            update.AddFloat(21, enemy.Spawn.Kind.StaggerSeconds);
            update.AddFloat(22, InitialStaggerScalar);
            update.AddFloat(28, enemy.Spawn.Kind.StaggerSeconds * 2);
            update.AddInt32(29, enemy.Spawn.Kind.Health);
            update.AddInt32(30, enemy.Spawn.Kind.MaxVulnerability);
            rt.Send(worker, new ComponentUpdateOp
            {
                EntityId = entityId, ComponentId = CharacterEntities.PublicActorStats, Data = update.ToArray(),
            });
        }
    }

    public IslandRewardChest? FindChest(WorkerConnection worker, long id) =>
        worker.SharedSpace is { } space && _areas.TryGetValue(space, out var run) ? run.Chests.GetValueOrDefault(id) : null;

    public FinaleSoulCollection? FindSouls(WorkerConnection worker, long id) =>
        worker.SharedSpace is { } space && _areas.TryGetValue(space, out var run)
            ? run.Encounters.Select(encounter => encounter.Souls).FirstOrDefault(souls => souls?.Contains(id) == true)
            : null;

    private static Player? ChooseTarget(Enemy enemy, IEnumerable<WorkerConnection> workers,
        Func<WorkerConnection, Player?> getPlayer, long now)
    {
        var kind = enemy.Spawn.Kind;
        var encounter = enemy.Encounter;
        var tracksParticipants = encounter.Definition.Finale is not null;
        Player? best = null;
        var bestScore = double.PositiveInfinity;
        foreach (var worker in workers)
        {
            if (getPlayer(worker) is not { } player || !IsInArena(encounter.Definition, player.Position) ||
                !tracksParticipants && Math.Abs(player.Position.Y - enemy.Position.Y) > Math.Max(kind.VerticalReach, 12)) continue;
            var distance = DistanceSquared(player.Position, enemy.Position);
            var nearEnemy = HorizontalDistanceSquared(player.Position, enemy.Position) <= kind.AggroRange * kind.AggroRange;
            if (!nearEnemy && !encounter.Alerted && !tracksParticipants) continue;

            var score = player.CharacterId == enemy.Target ? distance * 0.8 : distance;
            if (player.CharacterId == enemy.LastAttacker && now < enemy.PreferAttackerUntil) score = -1;
            if (score >= bestScore) continue;
            best = player;
            bestScore = score;
        }
        return best;
    }

    private static bool IsInArena(Definition arena, (double X, double Y, double Z) position)
    {
        var radius = arena.StartRadius + 5;
        return Math.Abs(position.Y - arena.Center.Y) <= 24 &&
            HorizontalDistanceSquared(position, arena.Center) <= radius * radius;
    }

    private static void RegenerateEnemies(ZenFabricRuntime rt, AreaRun run, Encounter encounter,
        IEnumerable<WorkerConnection> workers, Func<WorkerConnection, Player?> getPlayer, long now)
    {
        if (!encounter.Alerted || workers.Any(worker => getPlayer(worker) is { } player && IsInArena(encounter.Definition, player.Position)))
        {
            encounter.NextHealAt = 0;
            return;
        }

        if (encounter.NextHealAt == 0) encounter.NextHealAt = now + 1500;
        if (now < encounter.NextHealAt) return;
        encounter.NextHealAt = now + 1000;
        foreach (var enemy in run.Enemies)
        {
            var maximum = enemy.Spawn.Kind.Health;
            if (enemy.Encounter != encounter || enemy.Entity is not { } entity || enemy.Health <= 0 || enemy.Health >= maximum)
                continue;

            var healed = Math.Min(maximum - enemy.Health, (maximum + 19) / 20);
            enemy.Health += healed;
            if (enemy.Health == maximum) enemy.Contributors.Clear();
            if (enemy.StaggerStartedAt is null)
                enemy.Vulnerability = Math.Min(enemy.Spawn.Kind.MaxVulnerability, enemy.Vulnerability + healed);
            var update = HealthUpdate(enemy.Health, vulnerability: enemy.Vulnerability);
            WriteHeal(update, healed, entity.Id, ambient: false);
            rt.ReplaceComponentSnapshot(entity, CharacterEntities.PublicActorStats, Stats(enemy), update.ToArray());
        }
    }

    private static void TickEnemy(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run, Enemy enemy,
        Player? target, IEnumerable<WorkerConnection> workers, Func<WorkerConnection, Player?> getPlayer,
        long now, Action<Player, long, int> damagePlayer)
    {
        var kind = enemy.Spawn.Kind;
        if (target is not null) enemy.Encounter.Alerted = true;
        UpdateTarget(rt, enemy, target?.CharacterId ?? 0, now);
        if (enemy.StaggerStartedAt is { } stagger)
        {
            if (now - stagger < kind.StaggerSeconds * 1000) return;
            SetStagger(rt, enemy, null);
            enemy.Vulnerability = kind.MaxVulnerability;
            var update = new SchemaWriter();
            update.AddInt32(18, enemy.Vulnerability);
            update.AddFloat(21, kind.StaggerSeconds);
            update.AddFloat(22, InitialStaggerScalar);
            rt.ReplaceComponentSnapshot(enemy.Entity!, CharacterEntities.PublicActorStats, Stats(enemy), update.ToArray());
            enemy.NextAttack = Math.Max(enemy.NextAttack, now + 900);
        }
        if (enemy.Approaching && target is null && enemy.Spawn.Approach is { } approach)
        {
            enemy.Approaching = !Chase(rt, enemy, approach, now, followApproach: true);
            return;
        }
        enemy.Approaching = false;

        if (enemy.Action is { } action)
        {
            TickAttack(rt, space, run, enemy, action, workers, getPlayer, now, damagePlayer);
            if (now < action.StartedAt + action.Definition.Duration) return;
            enemy.Action = null;
            var definition = action.Definition;
            if (definition.Node is 1 or 2)
            {
                enemy.ComboState = definition.To;
                enemy.ComboSteps++;
            }
            else enemy.ComboSteps = 0;
        }

        if (target is { } victim)
        {
            var attack = SelectAttack(run.Collision, enemy, victim, now, out var inRange);
            if (attack is not null)
            {
                Move(rt, enemy, enemy.Position, victim.Position, 0);
                var yaw = (float)Math.Atan2(victim.Position.X - enemy.Position.X, victim.Position.Z - enemy.Position.Z);
                enemy.Action = new(attack, victim, enemy.Position, yaw, now);
                enemy.NextAttack = now + kind.AttackIntervalMs;
                enemy.AttackReadyAt[attack.Index] = now + attack.Cooldown;
                var update = attack.Start(enemy.Position, (yaw * 180 / MathF.PI + 360) % 360, victim.CharacterId, now);
                var entity = enemy.Entity!;
                rt.ReplaceComponentSnapshot(entity, CharacterEntities.Combat, entity.Components[CharacterEntities.Combat].Data, update);
                return;
            }
            if (inRange)
            {
                Move(rt, enemy, enemy.Position, victim.Position, 0);
                return;
            }
        }

        var home = enemy.Spawn.Approach ?? enemy.Spawn.Position;
        var destination = target is { } tracked
            ? tracked.Position
            : ((double)home.X, home.Y, (double)home.Z);
        Chase(rt, enemy, destination, now, followApproach: target is null, collision: run.Collision);
    }

    private static EnemyAttack? SelectAttack(EncounterCollision collision, Enemy enemy, Player victim, long now, out bool inRange)
    {
        var kind = enemy.Spawn.Kind;
        var distance = HorizontalDistanceSquared(enemy.Position, victim.Position);
        var vertical = Math.Abs(victim.Position.Y - enemy.Position.Y);
        var health = enemy.Health / (float)kind.Health;
        var ready = new List<EnemyAttack>();
        bool? reachable = null;
        bool? hasSight = null;
        inRange = false;
        var nextAttack = AttackReadyWithAilment(enemy.NextAttack, kind.AttackIntervalMs, enemy.AilmentUntil, now);
        foreach (var attack in enemy.Attacks)
        {
            if (enemy.ComboSteps == 0 ? attack.Node > 1 : attack.Node < 2 || attack.From != enemy.ComboState ||
                enemy.ComboSteps >= 3 && attack.Node != 3) continue;
            if (vertical > kind.VerticalReach || distance > attack.Range * attack.Range ||
                distance < attack.MinRange * attack.MinRange || health < attack.MinHealth || health > attack.MaxHealth) continue;
            if (attack.RequiresGroundContact && !(reachable ??= CanReachForMelee(collision, enemy, victim.Position)))
                continue;
            if (!attack.RequiresGroundContact && !(hasSight ??= collision.HasLineOfSight(enemy.Position, victim.Position)))
                continue;
            inRange = true;
            var readyAt = AttackReadyWithAilment(enemy.AttackReadyAt.GetValueOrDefault(attack.Index), attack.Cooldown,
                enemy.AilmentUntil, now);
            if (now < readyAt || now - enemy.CombatStartedAt < attack.InitialDelay ||
                enemy.ComboSteps == 0 && now < nextAttack) continue;
            ready.Add(attack);
        }
        if (ready.Count == 0)
        {
            enemy.ComboSteps = 0;
            return null;
        }
        var roll = Random.Shared.NextSingle() * ready.Sum(attack => attack.Weight);
        foreach (var attack in ready)
        {
            roll -= attack.Weight;
            if (roll < 0) return attack;
        }
        return ready[^1];
    }

    // Ailment slows the attack cadence while active and leaves attacks already in progress alone.
    internal static long AttackReadyWithAilment(long readyAt, int interval, long expires, long now) =>
        readyAt > 0 && readyAt < expires && now < expires ? Math.Min(expires, readyAt + interval * 15L / 85) : readyAt;

    private static void TickAttack(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run, Enemy enemy,
        ActiveAttack action, IEnumerable<WorkerConnection> workers, Func<WorkerConnection, Player?> getPlayer,
        long now, Action<Player, long, int> damagePlayer)
    {
        var attack = action.Definition;
        var elapsed = now - action.StartedAt;
        var victim = workers.Select(getPlayer).FirstOrDefault(player => player?.CharacterId == action.Target.CharacterId);
        var moved = false;
        foreach (var motion in attack.Movement)
        {
            if (elapsed < motion.From || elapsed >= motion.To || victim is not { } movingTarget) continue;
            if (HorizontalDistanceSquared(movingTarget.Position, enemy.Position) > motion.Stop * motion.Stop &&
                HorizontalDistanceSquared(action.Origin, enemy.Position) < motion.Range * motion.Range)
            {
                Chase(rt, enemy, movingTarget.Position, now, followApproach: false, speed: motion.Speed);
                moved = true;
            }
            break;
        }
        if (!moved) SetSpeed(rt, enemy, 0);

        var entity = enemy.Entity!;
        while (action.NextEffect < attack.Effects.Length && attack.Effects[action.NextEffect].EffectAt <= elapsed)
        {
            var cue = attack.Effects[action.NextEffect++];
            var area = cue.Area!;
            var (x, y, z) = AttackCenter(run.Collision, cue, action, enemy.Position);
            EncounterSignals.PlayEffect(rt, entity, area.VfxBank!, area.VfxIndex, (x, y + area.VfxHeight, z),
                action.Yaw + area.Rotation * (MathF.PI / 180));
        }
        while (action.NextWarning < attack.Warnings.Length && attack.Warnings[action.NextWarning].WarnAt <= elapsed)
        {
            var warning = attack.Warnings[action.NextWarning++];
            if (warning.At <= elapsed) continue;
            var area = warning.Area!;
            var update = EnemyAttack.Warn(area, AttackCenter(run.Collision, warning, action, enemy.Position), action.Yaw,
                (warning.At - elapsed) / 1000f);
            rt.ReplaceComponentSnapshot(entity, CharacterEntities.PublicActorStats,
                entity.Components[CharacterEntities.PublicActorStats].Data, update);
        }
        var damage = Math.Max(1, enemy.Spawn.Kind.Damage / Math.Max(1, attack.DamageCues));
        while (action.NextCue < attack.Cues.Length && attack.Cues[action.NextCue].At <= elapsed)
        {
            var at = attack.Cues[action.NextCue].At;
            HashSet<long> hit = [];
            while (action.NextCue < attack.Cues.Length && attack.Cues[action.NextCue].At == at)
            {
                var cue = attack.Cues[action.NextCue++];
                if (cue.Shot is { } projectile)
                {
                    var shot = new EnemyProjectile(rt, space, run.Collision, projectile, entity.Id, damage, enemy.Position,
                        victim?.Position ?? action.Target.Position, attack.Range + 4, enemy.Rotation, now);
                    run.Shots.Add(shot);
                    rt.ReplaceComponentSnapshot(entity, CharacterEntities.Combat, entity.Components[CharacterEntities.Combat].Data,
                        EnemyAttack.ProjectileSpawned(shot.Entity.Id, projectile));
                }
                else if (cue.Area is { } area)
                {
                    var center = AttackCenter(run.Collision, cue, action, enemy.Position);
                    foreach (var worker in workers)
                    {
                        if (getPlayer(worker) is not { } player || !InAttackArea(area, action.Yaw, center, player.Position) ||
                            !run.Collision.HasLineOfSight(center, player.Position) || !hit.Add(player.CharacterId)) continue;
                        if (area.Push != 0) PushPlayer(rt, player, area.PushFromCaster ? enemy.Position : center, area);
                        damagePlayer(player, entity.Id, damage);
                    }
                }
                else if (victim is { } player && CanMeleeHit(run.Collision, enemy, action, player) && hit.Add(player.CharacterId))
                    damagePlayer(player, entity.Id, damage);
            }
        }
    }

    private void AdvanceEncounter(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run,
        Encounter encounter, IEnumerable<WorkerConnection> workers, Func<WorkerConnection, Player?> getPlayer, long now)
    {
        var definition = encounter.Definition;
        if (encounter.CloseWavePortalsAt != 0 && now >= encounter.CloseWavePortalsAt) CloseWavePortals(rt, encounter);

        if (encounter.WaveIndex < 0)
        {
            var finale = definition.Finale;
            if (finale is not null && (run.FinaleFinished || run.FinaleCleared != finale.Order || now < run.NextFinaleAt ||
                run.Threshold is { } threshold && run.IslandsCleared < threshold.RequiredIslands)) return;
            var trigger = finale?.Trigger ?? definition.Center;
            // The gate clear enables the well for everyone already in its event area.
            var radius = finale is { Collect: not null, Order: > 0 }
                ? definition.StartRadius : finale?.TriggerRadius ?? definition.StartRadius;
            // Players can glide directly to the locked gate from the combat islands.
            var gate = finale is { Order: 0 } ? finale.Collect : null;
            if (encounter.SelectBossAt == 0 && !workers.Any(worker => getPlayer(worker) is { } player &&
                    (DistanceSquared(player.Position, trigger) <= radius * radius ||
                     gate is not null && DistanceSquared(player.Position, gate.Collector) <= ThresholdGateRadius * ThresholdGateRadius)))
                return;
            if (finale?.Boss == true)
            {
                if (encounter.SelectBossAt == 0)
                {
                    foreach (var signal in finale.StartSignals.Where(signal => signal == "StartPinnacleEvent"))
                        EncounterSignals.SendEvent(rt, encounter.SignalEntity!, signal);
                    EncounterSignals.SendEvent(rt, encounter.SignalEntity!, "LowerColumns");
                    EncounterSignals.SendEvent(rt, encounter.SignalEntity!, "StartCollector");
                    encounter.SelectBossAt = now + 20_000;
                    return;
                }
                if (now < encounter.SelectBossAt) return;
                run.BossTier = Math.Min(run.Shards / run.Finale!.ShardsPerTier, 2);
                encounter.Definition = definition = IslandFinales.SelectBoss(definition, run.BossTier);
                finale = definition.Finale!;
            }
            encounter.WaveIndex = 0;
            if (finale is not null)
            {
                if (encounter.SignalEntity is { } signal)
                    foreach (var message in finale.StartSignals.Where(message => !finale.Boss || message != "StartPinnacleEvent"))
                        EncounterSignals.SendEvent(rt, signal, message);
                encounter.PublicEvent = new IslandPublicEvent(rt, space, definition, finale, now,
                    EventParticipants(definition, workers, getPlayer));
                encounter.NextClockUpdate = encounter.PublicEvent.StartsAt;
                if (finale.Boss) EncounterSignals.SendEvent(rt, encounter.SignalEntity!, "UpdateHUD");
            }
            if (finale?.Collect is null) ScheduleWave(rt, encounter, encounter.PublicEvent?.StartsAt ?? now);
            log.LogInformation("Encounter started in {Realm}: {Encounter}", space.Realm, definition.Name);
        }

        if (encounter.PublicEvent is { RemoveAt: 0 } active)
        {
            active.UpdateParticipants(rt, EventParticipants(definition, workers, getPlayer));
            if (now < active.StartsAt) return;
            if (now >= active.EndsAt && !ObjectivesMet(encounter))
            {
                FinishTimedOut(rt, space, run, encounter, now);
                return;
            }
            if (now >= encounter.NextClockUpdate)
            {
                if (encounter.NextClockUpdate == active.StartsAt && run.Threshold is { } threshold &&
                    encounter.SignalEntity == threshold.Entity &&
                    definition.Finale is { } stage && (stage.Collect is null || stage.Order != 0))
                    EncounterSignals.SetActive(rt, threshold.Entity);
                active.Publish(rt, now);
                encounter.NextClockUpdate = now + 1000;
            }
            if (definition.Finale?.Collect is { } collection && encounter.Souls is null)
                encounter.Souls = new FinaleSoulCollection(rt, space, collection, now);
        }

        if (encounter.Souls is { } souls)
        {
            souls.Tick(rt, workers.Select(getPlayer).OfType<Player>().ToDictionary(player => player.WorkerId), now);
            if (souls.Complete)
            {
                encounter.Souls = null;
                CompleteEncounter(rt, space, run, encounter, now, souls.Collected);
            }
            else if (souls.Collected != encounter.PublishedSouls)
            {
                encounter.PublishedSouls = souls.Collected;
                encounter.PublicEvent?.Publish(rt, now, souls.Collected);
            }
            return;
        }
        while (encounter.PendingSpawns.TryPeek(out var pending, out var spawnAt) && now >= spawnAt)
        {
            encounter.PendingSpawns.Dequeue();
            Spawn(rt, space, run, pending.Point, encounter, now, pending.CountsForWave);
        }

        if (encounter.WaveIndex == definition.Waves.Length)
        {
            if (encounter.PublicEvent is { RemoveAt: > 0 } completed && now >= completed.RemoveAt)
            {
                rt.DeleteEntity(completed.Entity.Id, null);
                encounter.PublicEvent = null;
                if (definition.Finale is { Boss: false } finale && run.FinaleCleared == finale.Order)
                {
                    encounter.WaveIndex = -1;
                    encounter.Defeated = encounter.Alive = encounter.RemainingReplacements = encounter.PublishedSouls = 0;
                    encounter.Alerted = false;
                    return;
                }
            }
            if (encounter.SpawnMinibossAt != 0 && now >= encounter.SpawnMinibossAt && definition.Miniboss is { } miniboss)
            {
                encounter.SpawnMinibossAt = 0;
                BeginSpawn(rt, space, run, PickMiniboss(miniboss), encounter, now, effect: true, countsForWave: false);
            }
            return;
        }

        var wave = definition.Waves[encounter.WaveIndex];
        if (encounter.StartWaveAt != 0)
        {
            if (encounter.EnableBossPortalsAt != 0 && now >= encounter.EnableBossPortalsAt)
            {
                encounter.EnableBossPortalsAt = 0;
                if (encounter.SignalEntity is { } signal) EncounterSignals.SendEvent(rt, signal, "SpawnEffectsOnOff", replay: false);
            }
            if (now < encounter.StartWaveAt) return;
            encounter.StartWaveAt = 0;
            encounter.Alive = wave.Spawns.Length;
            encounter.RemainingReplacements = wave.Replacements;
            if (definition.BossRushEffects && encounter.SignalEntity is { } bossRush)
                EncounterSignals.SendEvent(rt, bossRush, "SpawnEffectsSpawn", replay: false);
            var useSpawnEffect = !definition.BossRushEffects && wave.EndEvent is null &&
                wave.StartEvent != CombatPortalStart && (wave.StartEvent is not null || definition.Finale is not null);
            foreach (var spawn in wave.Spawns)
                BeginSpawn(rt, space, run, spawn, encounter, now, effect: useSpawnEffect);
            if (wave.EndEvent is not null) encounter.CloseWavePortalsAt = now + CloseSpawnPortalsAfterMs;
            return;
        }

        while (encounter.Replacements.TryPeek(out var replacement, out var readyAt) && now >= readyAt)
        {
            encounter.Replacements.Dequeue();
            encounter.Alive++;
            BeginSpawn(rt, space, run, replacement, encounter, now,
                effect: !definition.BossRushEffects && wave.StartEvent != CombatPortalStart);
        }

        if (encounter.Alive != 0 || encounter.Replacements.Count != 0) return;
        CloseWavePortals(rt, encounter);
        encounter.WaveIndex++;
        if (definition.Finale is { Boss: false })
            encounter.PublicEvent!.CompleteWave(rt, encounter.WaveIndex);
        if (encounter.WaveIndex < definition.Waves.Length)
        {
            ScheduleWave(rt, encounter, now);
            return;
        }

        CompleteEncounter(rt, space, run, encounter, now, encounter.Defeated);
    }

    private static long[] EventParticipants(Definition definition, IEnumerable<WorkerConnection> workers,
        Func<WorkerConnection, Player?> getPlayer) =>
        workers.Select(getPlayer).OfType<Player>()
            .Where(player => DistanceSquared(player.Position, definition.Center) <= definition.StartRadius * definition.StartRadius)
            .Select(player => player.CharacterId).Order().ToArray();

    private void CompleteEncounter(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run,
        Encounter encounter, long now, int progress)
    {
        var definition = encounter.Definition;
        if (definition.Finale?.Boss == true) run.Results?.Finish(now);
        log.LogInformation("Encounter cleared in {Realm}: {Encounter}", space.Realm, definition.Name);
        encounter.PublicEvent?.Publish(rt, now, progress, IslandPublicEvent.Status.Complete);
        if (encounter.SignalEntity is { } cleared)
        {
            if (definition.ClearEvent is { } message) EncounterSignals.SendEvent(rt, cleared, message);
            if (definition.Finale is null || definition.Finale.Boss) EncounterSignals.SetActive(rt, cleared);
        }
        if (definition.RewardChest is { } rewardChest)
            SpawnChest(rt, space, run, rewardChest, boss: false);
        if (definition.Finale is { } stage)
        {
            run.FinaleCleared++;
            run.NextFinaleAt = encounter.PublicEvent?.RemoveAt ?? now;
            if (stage.Boss)
            {
                SpawnChest(rt, space, run, run.Finale!.PinnacleChests[run.BossTier], boss: true);
                run.FinaleFinished = true;
            }
            else if (stage.Order == run.Finale!.LastThresholdStage)
            {
                // The second collector or the final skirmish unlocks the Threshold chest.
                EncounterSignals.SetProgress(rt, encounter.SignalEntity!, 1);
                SpawnChest(rt, space, run, run.Finale.ThresholdChests[run.ThresholdFailures == 0 ? 1 : 0], boss: false);
            }
        }
        if (definition.CountsTowardClear && run.Threshold is { } threshold)
        {
            run.IslandsCleared++;
            EncounterSignals.SetIslandCount(rt, threshold.Entity, run.IslandsCleared, threshold.RequiredIslands);
        }
        if (definition.Miniboss is not null && Random.Shared.NextDouble() < minibossChance)
            encounter.SpawnMinibossAt = now + 3000;
    }

    private void FinishTimedOut(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run,
        Encounter encounter, long now)
    {
        var stage = encounter.Definition.Finale!;
        if (stage.Boss) run.Results?.Finish(now);
        encounter.PublicEvent!.Publish(rt, now, status: IslandPublicEvent.Status.Failed);
        encounter.Souls?.Remove(rt);
        encounter.Souls = null;
        encounter.Replacements.Clear();
        encounter.PendingSpawns.Clear();
        encounter.StartWaveAt = encounter.EnableBossPortalsAt = 0;
        CloseWavePortals(rt, encounter);
        encounter.WaveIndex = encounter.Definition.Waves.Length;
        var removed = new HashSet<long>();
        foreach (var enemy in run.Enemies.Where(enemy => enemy.Encounter == encounter).ToArray())
        {
            if (enemy.Entity is { } entity) removed.Add(entity.Id);
            Remove(rt, enemy);
            run.Enemies.Remove(enemy);
        }
        foreach (var shot in run.Shots.Where(shot => removed.Contains(shot.Shooter)).ToArray())
        {
            rt.DeleteEntity(shot.Entity.Id, null);
            run.Shots.Remove(shot);
        }
        if (stage.Boss)
        {
            var signal = encounter.SignalEntity!;
            EncounterSignals.SendEvent(rt, signal, "Failed");
            EncounterSignals.SetActive(rt, signal);
            // The timeout reward is on the exit approach, away from the changing arena floor.
            SpawnChest(rt, space, run, run.Finale!.PinnacleChests[3], boss: false);
            run.FinaleFinished = true;
        }
        else if (stage.Order <= run.Finale!.LastThresholdStage) run.ThresholdFailures++;
        log.LogInformation("Encounter timed out in {Realm}: {Encounter}", space.Realm, encounter.Definition.Name);
    }

    private static bool ObjectivesMet(Encounter encounter) =>
        encounter.Souls?.AllDeposited == true || encounter.Definition.Finale?.Collect is null &&
        encounter.Defeated == encounter.Definition.Waves.Sum(wave => wave.Spawns.Length);

    private static void SpawnChest(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run,
        IslandFinales.Chest definition, bool boss)
    {
        var chest = new IslandRewardChest(rt, space, definition, boss);
        run.Chests.Add(chest.Entity.Id, chest);
    }

    private static void ScheduleWave(ZenFabricRuntime rt, Encounter encounter, long now)
    {
        var definition = encounter.Definition;
        var wave = definition.Waves[encounter.WaveIndex];
        encounter.StartWaveAt = now + wave.DelayMs;
        if (wave.StartEvent is { } message && encounter.SignalEntity is { } portal)
        {
            if (message == CombatPortalStart)
            {
                EncounterSignals.SetCombatPortals(rt, portal, open: true);
                encounter.PortalCloseEvent = EncounterSignals.CloseCombatPortals;
            }
            else
            {
                EncounterSignals.SendEvent(rt, portal, message, replay: wave.EndEvent is null);
                encounter.PortalCloseEvent = wave.EndEvent;
            }
            encounter.StartWaveAt += 500;
        }
        if (!definition.BossRushEffects || encounter.SignalEntity is not { } signal) return;
        encounter.EnableBossPortalsAt = encounter.StartWaveAt;
        encounter.StartWaveAt += 2000;
        EncounterSignals.SetBossRushWave(rt, signal, encounter.WaveIndex, definition.Waves.Select(wave => wave.Spawns.Length).ToArray());
        if (encounter.WaveIndex == 0) EncounterSignals.SendEvent(rt, signal, "StartInstance");
        EncounterSignals.SendEvent(rt, signal, "SpawnEffectsPre", replay: false);
    }

    private static void CloseWavePortals(ZenFabricRuntime rt, Encounter encounter)
    {
        if (encounter.PortalCloseEvent is { } message && encounter.SignalEntity is { } signal)
        {
            if (message == EncounterSignals.CloseCombatPortals)
                EncounterSignals.SetCombatPortals(rt, signal, open: false);
            else
                EncounterSignals.SendEvent(rt, signal, message, replay: false);
        }
        encounter.PortalCloseEvent = null;
        encounter.CloseWavePortalsAt = 0;
    }

    private static void EnemyDefeated(Encounter encounter, SpawnPoint spawn, long now)
    {
        encounter.Alive--;
        if (encounter.RemainingReplacements == 0) return;
        encounter.RemainingReplacements--;
        encounter.Replacements.Enqueue(spawn, now + 2000);
    }

    private void BeginSpawn(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run, SpawnPoint spawn,
        Encounter encounter, long now, bool effect, bool countsForWave = true)
    {
        if (!effect || encounter.SignalEntity is not { } signal)
        {
            Spawn(rt, space, run, spawn, encounter, now, countsForWave);
            return;
        }
        EncounterSignals.PlayEffect(rt, signal, "VFX_Telos_SpawnExplosion", 4, spawn.Position);
        encounter.PendingSpawns.Enqueue((spawn, countsForWave), now + SpawnEffectLeadMs);
    }

    private void Spawn(ZenFabricRuntime rt, (string Realm, string Area) space, AreaRun run, SpawnPoint spawn,
        Encounter encounter, long now, bool countsForWave)
    {
        var enemy = new Enemy(spawn, encounter, countsForWave, now);
        if (encounter.Navigation is { } navigation &&
            navigation.Nearest(spawn.Position, radius: 6, vertical: 5) is { } cell)
        {
            enemy.NavigationCell = cell;
            enemy.Position = navigation.Point(cell);
        }
        else log.LogWarning("Enemy spawn at {Position} is outside the navigation mesh for {Encounter}",
            spawn.Position, encounter.Definition.Name);
        var entity = rt.CreateAreaEntity(space, Components(enemy));
        enemy.Entity = entity;
        run.Enemies.Add(enemy);
        _byId.Add(entity.Id, enemy);
    }

    private void Remove(ZenFabricRuntime rt, Enemy enemy)
    {
        if (enemy.Entity is not { } entity) return;
        rt.DeleteEntity(entity.Id, null);
        _byId.Remove(entity.Id);
        enemy.Entity = null;
    }

    private static void UpdateTarget(ZenFabricRuntime rt, Enemy enemy, long target, long now)
    {
        if (enemy.Target == target) return;
        enemy.Target = target;
        if (target == 0) enemy.CombatStartedAt = 0;
        else if (enemy.CombatStartedAt == 0) enemy.CombatStartedAt = now;
        enemy.NextAttack = now + 900;
        var update = new SchemaWriter();
        CharacterEntities.WriteCombatTarget(update, 3, target);
        update.AddBool(5, target != 0);
        CharacterEntities.WriteCombatTarget(update, 8, target);
        rt.ReplaceComponentSnapshot(enemy.Entity!, CharacterEntities.Combat, CombatState(enemy), update.ToArray());
    }

    private static void SetStagger(ZenFabricRuntime rt, Enemy enemy, long? now)
    {
        enemy.StaggerStartedAt = now;
        enemy.Action = null;
        enemy.ComboSteps = 0;
        var update = new SchemaWriter();
        update.AddBool(1, now.HasValue);
        CharacterEntities.WriteCombatVulnerabilityTime(update, CombatVulnerability(enemy));
        rt.ReplaceComponentSnapshot(enemy.Entity!, CharacterEntities.Combat, CombatState(enemy), update.ToArray());
    }

    private static (float Duration, double Start)? CombatVulnerability(Enemy enemy) =>
        enemy.StaggerStartedAt is { } start ? (enemy.Spawn.Kind.StaggerSeconds, start / 1000d) : null;

    private static bool CanMeleeHit(EncounterCollision collision, Enemy enemy, ActiveAttack action, Player player)
    {
        var kind = enemy.Spawn.Kind;
        var maxReach = action.Definition.Movement.Length == 0 ? action.Definition.Range :
            Math.Min(action.Definition.Range, Math.Max(kind.AttackRange, 3));
        var dx = player.Position.X - enemy.Position.X;
        var dz = player.Position.Z - enemy.Position.Z;
        var forward = dx * Math.Sin(action.Yaw) + dz * Math.Cos(action.Yaw);
        return Math.Abs(player.Position.Y - enemy.Position.Y) <= kind.VerticalReach &&
            dx * dx + dz * dz <= maxReach * maxReach && forward >= -0.5 &&
            CanReachForMelee(collision, enemy, player.Position);
    }

    private static (float X, float Y, float Z) AttackCenter(EncounterCollision collision, EnemyAttack.AttackCue cue,
        ActiveAttack action, (float X, float Y, float Z) source)
    {
        if (action.AreaCenters.TryGetValue(cue, out var center)) return center;
        var area = cue.Area!;
        var sin = MathF.Sin(action.Yaw);
        var cos = MathF.Cos(action.Yaw);
        (double X, double Y, double Z) origin = area.Targeted ? action.Target.Position : source;
        center = ((float)origin.X + area.X * cos + area.Z * sin, (float)origin.Y + area.Y,
            (float)origin.Z - area.X * sin + area.Z * cos);
        if (area.Y == 0) center = collision.GroundNear(center);
        action.AreaCenters.Add(cue, center);
        return center;
    }

    private static bool InAttackArea(EnemyAttack.AttackArea area, float facing,
        (float X, float Y, float Z) center, (double X, double Y, double Z) player)
    {
        var dx = player.X - center.X;
        var dz = player.Z - center.Z;
        if (Math.Abs(player.Y - center.Y) > area.Height) return false;
        var distance = dx * dx + dz * dz;
        var yaw = facing + area.Rotation * Math.PI / 180;
        var forward = dx * Math.Sin(yaw) + dz * Math.Cos(yaw);
        return area.Shape switch
        {
            1 => distance <= area.Radius * area.Radius && forward >= Math.Sqrt(distance) * Math.Cos(area.Angle * Math.PI / 360),
            2 => forward >= 0 && forward <= area.Length && Math.Abs(dx * Math.Cos(yaw) - dz * Math.Sin(yaw)) <= area.Width / 2,
            4 => distance >= area.Inner * area.Inner && distance <= area.Radius * area.Radius,
            _ => distance <= area.Radius * area.Radius,
        };
    }

    private static void PushPlayer(ZenFabricRuntime rt, Player player, (float X, float Y, float Z) source,
        EnemyAttack.AttackArea area)
    {
        if (rt.Entities.Get(player.CharacterId) is not { } character) return;
        var dx = player.Position.X - source.X;
        var dz = player.Position.Z - source.Z;
        var separation = Math.Sqrt(dx * dx + dz * dz);
        if (separation < 0.01) return;
        var sign = Math.Sign(area.Push);
        var distance = sign < 0 ? Math.Min(-area.Push, separation - area.PullStop) : area.Push;
        if (distance <= 0) return;
        var update = EnemyAttack.Knockback((float)distance, area.PushSpeed, (float)(sign * dx / separation),
            (float)(sign * dz / separation));
        rt.ReplaceComponentSnapshot(character, CharacterEntities.Combat, character.Components[CharacterEntities.Combat].Data, update);
    }

    private static bool CanReachForMelee(EncounterCollision collision, Enemy enemy, (double X, double Y, double Z) target)
    {
        if (!collision.HasLineOfSight(enemy.Position, target)) return false;
        if (enemy.Encounter.Navigation is not { } navigation || enemy.NavigationCell is not { } from) return true;
        var ground = navigation.Nearest(target, radius: 1, vertical: 1.5f);
        return ground is null || navigation.CanWalkDirect(from, ground.Value);
    }

    private static bool Chase(ZenFabricRuntime rt, Enemy enemy, (double X, double Y, double Z) target, long now,
        bool followApproach, float speed = 3.6f, EncounterCollision? collision = null)
    {
        var pursuingParticipant = !followApproach && enemy.Target != 0 && enemy.Encounter.Definition.Finale is not null;
        if (enemy.Encounter.Navigation is not { } navigation || enemy.NavigationCell is not { } cell ||
            navigation.Nearest(target, radius: 8, vertical: followApproach ? 8 : 16, reachableFrom: cell) is not { } goal)
        {
            SetSpeed(rt, enemy, 0);
            return true;
        }

        var origin = navigation.Point(cell);
        if (enemy.Position == origin && now >= enemy.PlanRouteAt &&
            (enemy.RouteGoal != goal || enemy.Route.Count == 0 && enemy.RouteStart != cell))
        {
            var home = enemy.Spawn.Approach ?? enemy.Spawn.Position;
            var arena = enemy.Encounter.Definition;
            bool CanEnter(int candidate)
            {
                if (followApproach) return true;
                var next = navigation.Point(candidate);
                return (pursuingParticipant || WithinOrReturning(next, origin, home, enemy.Spawn.Kind.Leash)) &&
                    WithinOrReturning(next, origin, arena.Center, arena.StartRadius + 5);
            }
            enemy.Route = navigation.FindRoute(cell, goal, CanEnter);
            var routeEnd = enemy.Route.Count > 0 ? enemy.Route.Last() : cell;
            if (!followApproach && enemy.Target != 0 && collision is not null &&
                !collision.HasLineOfSight(navigation.Point(routeEnd), target) &&
                navigation.Nearest(target, radius: 8, vertical: enemy.Spawn.Kind.VerticalReach, reachableFrom: cell,
                    canUse: candidate => candidate != cell && candidate != routeEnd && CanEnter(candidate) &&
                        collision.HasLineOfSight(navigation.Point(candidate), target)) is { } vantage)
            {
                var route = navigation.FindRoute(cell, vantage, CanEnter);
                if (route.Count > 0 && route.Last() == vantage) enemy.Route = route;
            }
            enemy.RouteGoal = goal;
            enemy.RouteStart = cell;
            enemy.PlanRouteAt = now + 600;
        }
        if (!enemy.Route.TryPeek(out var nextCell))
        {
            SetSpeed(rt, enemy, 0);
            return enemy.RouteGoal == goal;
        }

        var step = speed * ZenFabricRuntime.TickPeriodMs / 1000;
        var waypoint = navigation.Point(nextCell);
        var distance = Math.Sqrt(DistanceSquared(waypoint, enemy.Position));
        var nextPosition = waypoint;
        if (distance > step)
        {
            var ratio = (float)(step / distance);
            nextPosition = (enemy.Position.X + (waypoint.X - enemy.Position.X) * ratio,
                enemy.Position.Y + (waypoint.Y - enemy.Position.Y) * ratio,
                enemy.Position.Z + (waypoint.Z - enemy.Position.Z) * ratio);
        }
        else
        {
            enemy.NavigationCell = nextCell;
            enemy.Route.Dequeue();
        }
        Move(rt, enemy, nextPosition, waypoint, speed);
        return false;
    }

    private static bool WithinOrReturning((float X, float Y, float Z) next, (float X, float Y, float Z) current,
        (float X, float Y, float Z) center, float radius)
    {
        var distance = HorizontalDistanceSquared(next, center);
        return distance <= radius * radius || distance < HorizontalDistanceSquared(current, center);
    }

    private static void Move(ZenFabricRuntime rt, Enemy enemy, (float X, float Y, float Z) next,
        (double X, double Y, double Z) facing, float speed)
    {
        var dx = facing.X - enemy.Position.X;
        var dz = facing.Z - enemy.Position.Z;
        var rotation = dx * dx + dz * dz > 0.0004 ? FacingRotation(Math.Atan2(dx, dz)) : enemy.Rotation;
        var moved = enemy.Position != next;
        if (moved)
        {
            var position = StandardComponents.Position(next.X, next.Y, next.Z);
            rt.ReplaceComponentSnapshot(enemy.Entity!, Ids.Position, position, position);
        }
        if (moved || enemy.Rotation != rotation)
        {
            enemy.Position = next;
            enemy.Rotation = rotation;
            enemy.TransformTimestamp = Environment.TickCount64 / 1000d;
            var update = new SchemaWriter();
            CharacterEntities.WriteZSyncPose(update, next, rotation);
            update.AddDouble(5, enemy.TransformTimestamp);
            rt.ReplaceComponentSnapshot(enemy.Entity!, Ids.ZSyncComponent, Transform(enemy), update.ToArray());
        }
        SetSpeed(rt, enemy, speed);
    }

    private static uint FacingRotation(double yaw)
    {
        // ZSync stores the three smallest quaternion components and the omitted component's index.
        const uint zero = 511;
        var y = Math.Sin(yaw / 2);
        var w = Math.Cos(yaw / 2);
        static uint Pack(double component) => (uint)Math.Clamp((component * Math.Sqrt(2) + 1) * 511.5, 0, 1023);
        return Math.Abs(y) > w
            ? (1u << 30) | (Pack(w * Math.Sign(y)) << 20) | (zero << 10) | zero
            : (3u << 30) | (zero << 20) | (Pack(y) << 10) | zero;
    }

    private static void SetSpeed(ZenFabricRuntime rt, Enemy enemy, float speed)
    {
        if (enemy.Speed == speed) return;
        enemy.Speed = speed;
        var update = new SchemaWriter();
        update.AddFloat(1, speed);
        rt.ReplaceComponentSnapshot(enemy.Entity!, Animation, AnimationState(speed), update.ToArray());
    }

    private static ComponentData[] Components(Enemy enemy) =>
    [
        new(Ids.Metadata, StandardComponents.Metadata(enemy.Spawn.Kind.Prefab)),
        new(Ids.Position, StandardComponents.Position(enemy.Position.X, enemy.Position.Y, enemy.Position.Z)),
        new(Ids.ZSyncComponent, Transform(enemy)),
        Make(Ids.ActorInfoComponent, w =>
        {
            w.AddEntityId(1, 0);
            w.AddString(2, enemy.Spawn.Kind.Name);
            w.AddUInt32(3, 1); // Enemy
            w.AddString(4, "");
        }),
        Make(1009, w => w.AddEmptyList(1)), // Actor status effects
        new(Animation, AnimationState(0)),
        new(CharacterEntities.Combat, CombatState(enemy)),
        Make(1016, w => { w.AddEmptyList(1); w.AddString(2, ""); }), // Equipment
        new(3028, []), // Indicator
        Make(3016, w => { w.AddBool(1, false); w.AddBool(2, false); }), // Transform ownership
        Make(Lootable, w =>
        {
            w.AddString(1, "");
            w.AddBool(2, false);
            w.AddInt32(3, 1);
            w.AddEmptyList(4);
            w.AddInt32(5, 1);
            w.AddEmptyList(6);
        }),
        new(CharacterEntities.PublicActorStats, Stats(enemy)),
        new(2029, []), // Ranged combat
        new(1014, []), // SFX
        Make(2028, w => w.AddFloat(1, 1)), // Time scale
        Make(CharacterEntities.Vfx, w => w.AddEmptyOption(1)),
    ];

    private static byte[] Transform(Enemy enemy) => CharacterEntities.ZSyncSnapshot(enemy.Position, 0,
        rotation: enemy.Rotation, timestamp: enemy.TransformTimestamp);

    private static byte[] AnimationState(float speed)
    {
        var w = new SchemaWriter();
        w.AddFloat(1, speed);
        w.AddFloat(2, 0);
        w.AddEmptyList(5);
        w.AddBool(6, false);
        return w.ToArray();
    }

    private static byte[] CombatState(Enemy enemy)
    {
        var w = new SchemaWriter();
        CharacterEntities.WriteCombatState(w, null, enemy.Target, CombatVulnerability(enemy));
        return w.ToArray();
    }

    private static byte[] Stats(Enemy enemy) =>
        CharacterEntities.PublicStatsSnapshot(role: 0, enemy.Health, enemy.Spawn.Kind.Health,
            enemy.Spawn.Kind.Damage, enemy.Spawn.Kind.Damage, enemy.Vulnerability, enemy.Spawn.Kind.MaxVulnerability,
            enemy.Spawn.Kind.StaggerSeconds, enemy.Spawn.Kind.StaggerSeconds * 2, level: 200, staggerScalar: InitialStaggerScalar);

    internal static SchemaWriter HealthUpdate(int health, int damage = 0, long attacker = 0, long victim = 0,
        int? vulnerability = null)
    {
        var w = new SchemaWriter();
        w.AddInt32(9, health);
        if (vulnerability is { } remaining) w.AddInt32(18, remaining);
        if (damage == 0) return w;
        w.AddObject(1001, hit =>
        {
            hit.AddInt32(1, damage);
            hit.AddBool(2, health == 0);
            hit.AddString(3, attacker.ToString(CultureInfo.InvariantCulture));
            hit.AddString(4, victim.ToString(CultureInfo.InvariantCulture));
            hit.AddUInt32(5, 0); // Normal damage
            hit.AddBool(6, true); // Text popup is sent separately.
            hit.AddInt32(7, damage);
        });
        w.AddObject(1008, popup =>
        {
            popup.AddEmptyOption(1);
            popup.AddInt32(2, damage, isOption: true);
            popup.AddInt32(3, damage, isOption: true);
        });
        if (health == 0) w.AddObject(1010, death => death.AddEntityId(1, attacker));
        return w;
    }

    internal static void WriteHeal(SchemaWriter update, int amount, long entityId, bool ambient) =>
        update.AddObject(1003, heal =>
        {
            var id = entityId.ToString(CultureInfo.InvariantCulture);
            heal.AddInt32(1, amount);
            heal.AddBool(2, false);
            heal.AddString(3, id);
            heal.AddString(4, id);
            heal.AddBool(5, ambient);
        });

    private static double DistanceSquared((double X, double Y, double Z) first, (double X, double Y, double Z) second)
    {
        var dy = first.Y - second.Y;
        return HorizontalDistanceSquared(first, second) + dy * dy;
    }

    private static double HorizontalDistanceSquared((double X, double Y, double Z) first, (double X, double Y, double Z) second)
    {
        var dx = first.X - second.X;
        var dz = first.Z - second.Z;
        return dx * dx + dz * dz;
    }

    private static ComponentData Make(uint id, Action<SchemaWriter> write)
    {
        var w = new SchemaWriter();
        write(w);
        return new(id, w.ToArray());
    }
}
