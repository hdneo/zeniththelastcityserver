using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using Zenith.Protocol.ZenFabric;

internal sealed class SkillTreeScenario
{
    private const uint Godstone = 2035;
    private const uint Unlock = 14, LevelUp = 15, Reset = 16, LevelDown = 17;
    private const string Fury = "a7a1bae8-24f8-4ea5-a0b9-176018a12d87";
    private const string Tempestuous = "f153dade-54ff-4586-8dac-490cc05c327b";
    private const string TripleShot = "0584fba6-fe80-43b3-83c5-bd678a020441";
    private const string Unsupported = "3f1c5d28-5e00-431b-b9d1-b675948c8fc3";
    private static readonly int[] FuryBonuses = [0, 5, 8, 12, 19, 25];

    internal readonly record struct Snapshot(int Points, int Fury, int Tempestuous, int TripleShot = 0);
    private sealed record Step(uint Command, string Node, (int Fury, int Tempestuous, int TripleShot)? ChangedRanks = null,
        bool Replay = false);

    private Step[] _steps = [];
    private int _step;
    private Snapshot _snapshot;
    private CommandRequestOp? _last;
    private int _mana;
    private int _initialMana;
    private int _casts;
    private long _secondCastAt;
    private bool _awaitingProgress;
    public bool Completed { get; private set; }

    public static int FuryPercent(int rank) => FuryBonuses[rank];

    public void Load(Snapshot snapshot) => _snapshot = snapshot;

    public void ObserveMana(int value)
    {
        _mana = value;
        if (_casts == 2 && value == _initialMana)
        {
            Console.WriteLine("   [OK] Classless mana regenerates after casting");
            Completed = true;
        }
    }

    public ZfOp? Start(long requestId, long entity, Func<long, CommandRequestOp> cast)
    {
        if (_snapshot == new Snapshot(3, 1, 2))
        {
            Console.WriteLine("   [OK] Loaded saved Fury rank 1 and Tempestuous rank 2");
            return StartManaCheck(requestId, cast);
        }

        Require(_snapshot is { Points: 0 or 3, Fury: 0, Tempestuous: 0, TripleShot: 0 },
            "skill-tree scenario expects a fresh level 1 or level 4 character");
        _steps = _snapshot.Points == 0 ? [new(Unlock, Fury)] :
        [
            new(Unlock, Unsupported),
            new(Unlock, TripleShot),
            new(LevelUp, Fury),
            new(Unlock, Fury, (1, 0, 0)),
            new(Unlock, TripleShot, (1, 0, 1)),
            new(LevelUp, TripleShot),
            new(Reset, Fury, (0, 0, 0)),
            new(Unlock, Fury, (1, 0, 0)),
            new(LevelUp, Fury, (2, 0, 0)),
            new(LevelUp, Fury, Replay: true),
            new(Unlock, Tempestuous, (2, 1, 0)),
            new(LevelUp, Tempestuous),
            new(LevelDown, Fury, (1, 1, 0)),
            new(LevelUp, Tempestuous, (1, 2, 0)),
            new(Reset, Tempestuous, (1, 0, 0)),
            new(Unlock, Tempestuous, (1, 1, 0)),
            new(LevelUp, Tempestuous, (1, 2, 0)),
        ];
        return Request(requestId, entity, _steps[0]);
    }

    public bool Handles(CommandResponseOp response) =>
        response.ComponentId == Godstone && response.CommandIndex is >= Unlock and <= LevelDown ||
        response.ComponentId == Ids.ActorStatsComponent && response.CommandIndex == 15;

    public ZfOp? Respond(CommandResponseOp response, long requestId, long entity, Func<long, CommandRequestOp> cast)
    {
        if (response.ComponentId == Ids.ActorStatsComponent)
        {
            Require(response.Status == StatusCode.Success && response.Data is [1, 0, 1], "Tempest Blades cast accepted");
            _casts++;
            Require(_mana == _initialMana - (_casts == 1 ? 7 : 13), "rank 2 casts consume exactly 6.5 mana each");
            if (_casts == 1) _secondCastAt = Environment.TickCount64 + 160;
            else Console.WriteLine("   [OK] Tempestuous rank 2 charges 13 mana across two Tempest Blades casts");
            return null;
        }

        var step = _steps[_step];
        Require(response.RequestId == _last?.RequestId && response.CommandIndex == step.Command,
            "skill-tree command response matches the request");
        var expected = step.Replay || step.ChangedRanks is not null ? StatusCode.Success : StatusCode.ApplicationError;
        Require(response.Status == expected, $"skill-tree command {step.Command} on {step.Node} returned {response.Status}");
        if (step.ChangedRanks is not null)
        {
            _awaitingProgress = true;
            return null;
        }
        return Advance(requestId, entity, cast);
    }

    public ZfOp? Progress(Snapshot snapshot, long requestId, long entity, Func<long, CommandRequestOp> cast)
    {
        var ranks = _steps[_step].ChangedRanks;
        Require(_awaitingProgress && ranks == (snapshot.Fury, snapshot.Tempestuous, snapshot.TripleShot) &&
            snapshot.Points == _snapshot.Points,
            "skill-tree update reports the purchased ranks and unchanged total points");
        _snapshot = snapshot;
        _awaitingProgress = false;
        return Advance(requestId, entity, cast);
    }

    public ZfOp? Poll(long now, long requestId, Func<long, CommandRequestOp> cast)
    {
        if (_secondCastAt == 0 || now < _secondCastAt) return null;
        _secondCastAt = 0;
        return cast(requestId);
    }

    private ZfOp? Advance(long requestId, long entity, Func<long, CommandRequestOp> cast)
    {
        if (++_step < _steps.Length) return Request(requestId, entity, _steps[_step]);
        if (_snapshot.Points != 0)
        {
            Console.WriteLine("   [OK] Skill purchases, rank changes, refunds, replay and point limits");
            return StartManaCheck(requestId, cast);
        }
        Console.WriteLine("   [OK] A level 1 character has no points and cannot buy an upgrade");
        Completed = true;
        return null;
    }

    private CommandRequestOp StartManaCheck(long requestId, Func<long, CommandRequestOp> cast)
    {
        _initialMana = _mana;
        Require(_initialMana >= 13, "enough starting mana for the cast test");
        return cast(requestId);
    }

    private CommandRequestOp Request(long requestId, long entity, Step step)
    {
        if (step.Replay) return _last!;
        var data = new SchemaWriter();
        data.AddInt32(1, 0);
        data.AddString(2, step.Node);
        return _last = new CommandRequestOp
        {
            RequestId = requestId, EntityId = entity, ComponentId = Godstone, CommandIndex = step.Command, Data = data.ToArray(),
        };
    }

    public static Snapshot Read(ReadOnlySpan<byte> data)
    {
        var wire = new SchemaReader(data);
        Require(wire.ReadFieldId() == 5 && wire.ReadListCount() == 1, "one skill tree for the active role");
        var role = new SchemaReader(wire.ReadBytesSpan());
        Require(role.ReadFieldId() == 1 && role.ReadUInt32() == 0 && role.ReadFieldId() == 2, "DPS skill tree role");
        var progress = new SchemaReader(role.ReadBytesSpan());
        Require(progress.ReadFieldId() == 1 && progress.ReadListCount() == 4, "four stock skill pools");
        var pool = new SchemaReader(progress.ReadBytesSpan());
        Require(pool.ReadFieldId() == 1 && pool.ReadInt32() == 0 && pool.ReadFieldId() == 2, "basic skill pool");
        var basic = new SchemaReader(pool.ReadBytesSpan());
        Require(basic.ReadFieldId() == 1 && basic.ReadInt32() == 0 &&
            basic.ReadFieldId() == 2 && basic.ReadOptionalString() == "Basic" &&
            basic.ReadFieldId() == 3 && basic.ReadListCount() == 1, "basic skill graph map");
        var row = new SchemaReader(basic.ReadBytesSpan());
        Require(row.ReadFieldId() == 1 && row.ReadOptionalString() == "Basic" && row.ReadFieldId() == 2, "basic graph key");
        var graph = new SchemaReader(row.ReadBytesSpan());
        Require(graph.ReadFieldId() == 1 && graph.ReadOptionalString() == "c6c2dfb1-b19f-4a2d-8079-97109bd43146" &&
            graph.ReadFieldId() == 2 && graph.ReadOptionalString() == "Basic", "stock basic graph ID");
        for (var field = 3; field <= 5; field++)
        {
            Require(graph.ReadFieldId() == field, "basic graph progress fields");
            graph.ReadInt32();
        }
        Require(graph.ReadFieldId() == 6, "basic graph root");
        var ranks = new Dictionary<string, int>();
        ReadNodes(graph.ReadBytesSpan(), ranks);
        foreach (var (level, group) in new[] { (2, "Core"), (5, "Utility"), (9, "Ultimate") })
        {
            var otherPool = new SchemaReader(progress.ReadBytesSpan());
            Require(otherPool.ReadFieldId() == 1 && otherPool.ReadInt32() == level && otherPool.ReadFieldId() == 2,
                $"{group} skill pool");
            var selection = new SchemaReader(otherPool.ReadBytesSpan());
            Require(selection.ReadFieldId() == 1 && selection.ReadInt32() == level && selection.ReadFieldId() == 2 &&
                selection.ReadOptionalString() == group && selection.ReadFieldId() == 3 && selection.ReadListCount() == 1,
                $"{group} skill graph selection");
            var selectedGraph = new SchemaReader(selection.ReadBytesSpan());
            Require(selectedGraph.ReadFieldId() == 1 && selectedGraph.ReadOptionalString() == group,
                $"{group} skill selection matches its graph key");
        }
        Require(progress.ReadFieldId() == 2, "total skill points field");
        var points = progress.ReadInt32();
        Require(points is >= 0 and <= 50 && ranks.TryGetValue(Fury, out _) && ranks.TryGetValue(Tempestuous, out _) &&
            ranks.TryGetValue(TripleShot, out _) && ranks.Values.Sum() <= points &&
            (ranks[TripleShot] == 0 || ranks[Fury] > 0) && !progress.HasMore && !role.HasMore && !wire.HasMore,
            "tree carries total points and the purchased ranks");
        return new(points, ranks[Fury], ranks[Tempestuous], ranks[TripleShot]);
    }

    private static void ReadNodes(ReadOnlySpan<byte> data, Dictionary<string, int> ranks)
    {
        var node = new SchemaReader(data);
        Require(node.ReadFieldId() == 1, "skill node ID field");
        var id = node.ReadOptionalString();
        Require(node.ReadFieldId() == 2, "skill node rank field");
        var rank = node.ReadInt32();
        if (id is Fury or Tempestuous or TripleShot) ranks.Add(id, rank);
        node.ReadRaw(18); // Modifier index, depth, root flag and split flag.
        Require(node.ReadFieldId() == 8, "skill node branches field");
        foreach (var branch in node.ReadObjectList()) ReadNodes(branch, ranks);
        Require(node.ReadFieldId() == 9, "skill node state field");
        var state = node.ReadInt32();
        if (id is Fury or Tempestuous)
            Require(rank is >= 0 and <= 5 && state == (rank == 0 ? 2 : 3), "supported node state matches its rank");
        if (id == TripleShot)
            Require(rank is 0 or 1 && state == (rank == 1 ? 3 : ranks[Fury] > 0 ? 2 : 0),
                "Triple Shot node depends on Fury");
        if (id == Unsupported) Require(rank == 0 && state == 0, "unsupported node stays locked");
    }

    private static void Require(bool condition, string invariant)
    {
        if (!condition) throw new InvalidDataException(invariant);
    }
}
