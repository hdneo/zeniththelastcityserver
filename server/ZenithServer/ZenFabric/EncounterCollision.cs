using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace ZenithServer.ZenFabric;

internal sealed class EncounterCollision
{
    private readonly Mesh _solid;
    private readonly Mesh _water;

    private EncounterCollision(BinaryReader reader, WorldEntry.Area area)
    {
        if (reader.ReadUInt32() != 0x4C4F435A || Encoding.ASCII.GetString(reader.ReadBytes(32)) != area.Prefab)
            throw new InvalidDataException($"Collision data does not match {area.Prefab}");
        var prefabOrigin = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var (x, y, z) = area.Origin;
        var offset = new Vector3(x, y, z) - prefabOrigin;
        _solid = new(reader, offset);
        _water = new(reader, offset);
    }

    public static EncounterCollision Load(WorldEntry.Area area)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "ClientData", "Collision", area.Prefab + ".bin.gz");
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new BinaryReader(new BufferedStream(gzip));
        return new(reader, area);
    }

    public float Trace(Vector3 start, Vector3 end) => _solid.Trace(start, end);

    public (float X, float Y, float Z) GroundNear((float X, float Y, float Z) point)
    {
        var above = new Vector3(point.X, point.Y + 0.6f, point.Z);
        var below = new Vector3(point.X, point.Y - 3, point.Z);
        var ground = Trace(above, below);
        return ground < 1 ? (point.X, float.Lerp(above.Y, below.Y, ground), point.Z) : point;
    }

    public bool IsInWater((double X, double Y, double Z) position)
    {
        var feet = new Vector3((float)position.X, (float)position.Y, (float)position.Z);
        return _water.Trace(feet + Vector3.UnitY * 8, feet - Vector3.UnitY * 0.2f) < 1;
    }

    public bool HasLineOfSight((float X, float Y, float Z) source, (double X, double Y, double Z) target) =>
        Trace(new Vector3(source.X, source.Y + 1, source.Z),
            new Vector3((float)target.X, (float)target.Y + 1, (float)target.Z)) == 1;

    // Unity's active solid colliders and skirmish water meshes for client build 56557, in world coordinates.
    private readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C)
    {
        public Vector3 Min => Vector3.Min(A, Vector3.Min(B, C));
        public Vector3 Max => Vector3.Max(A, Vector3.Max(B, C));
        public Vector3 Center => (A + B + C) / 3;

        public float Intersect(Vector3 start, Vector3 delta, float limit)
        {
            var ab = B - A;
            var ac = C - A;
            var normal = Vector3.Cross(delta, ac);
            var divisor = Vector3.Dot(ab, normal);
            if (MathF.Abs(divisor) < 0.000001f) return limit;
            var offset = start - A;
            var u = Vector3.Dot(offset, normal) / divisor;
            if (u is < 0 or > 1) return limit;
            var cross = Vector3.Cross(offset, ab);
            var v = Vector3.Dot(delta, cross) / divisor;
            if (v < 0 || u + v > 1) return limit;
            var distance = Vector3.Dot(ac, cross) / divisor;
            return distance > 0.0001f && distance < limit ? distance : limit;
        }
    }

    private sealed class Mesh
    {
        private readonly Triangle[] _triangles;
        private readonly List<Node> _nodes = [];

        private readonly record struct Node(Vector3 Min, Vector3 Max, int Start, int Count, int Right);

        public Mesh(BinaryReader reader, Vector3 offset)
        {
            _triangles = new Triangle[reader.ReadInt32()];
            for (var i = 0; i < _triangles.Length; i++) _triangles[i] = new(ReadPoint(), ReadPoint(), ReadPoint());
            if (_triangles.Length != 0) Build(0, _triangles.Length);

            Vector3 ReadPoint() => new Vector3(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32()) * 0.01f + offset;
        }

        private int Build(int start, int count)
        {
            var index = _nodes.Count;
            _nodes.Add(default);
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            for (var i = start; i < start + count; i++)
            {
                min = Vector3.Min(min, _triangles[i].Min);
                max = Vector3.Max(max, _triangles[i].Max);
            }
            if (count <= 12)
            {
                _nodes[index] = new(min, max, start, count, 0);
                return index;
            }

            var extent = max - min;
            var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
            Array.Sort(_triangles, start, count, AxisComparers[axis]);
            var left = Build(start, count / 2);
            var right = Build(start + count / 2, count - count / 2);
            _nodes[index] = new(min, max, left, 0, right);
            return index;
        }

        private static readonly IComparer<Triangle>[] AxisComparers = Enumerable.Range(0, 3)
            .Select(axis => Comparer<Triangle>.Create((first, second) => first.Center[axis].CompareTo(second.Center[axis])))
            .ToArray();

        public float Trace(Vector3 start, Vector3 end) =>
            _nodes.Count == 0 ? 1 : TraceNode(0, start, end - start, 1);

        private float TraceNode(int index, Vector3 start, Vector3 delta, float best)
        {
            var node = _nodes[index];
            var entry = 0f;
            var exit = best;
            for (var axis = 0; axis < 3; axis++)
            {
                if (MathF.Abs(delta[axis]) < 0.00001f)
                {
                    if (start[axis] < node.Min[axis] || start[axis] > node.Max[axis]) return best;
                    continue;
                }
                var a = (node.Min[axis] - start[axis]) / delta[axis];
                var b = (node.Max[axis] - start[axis]) / delta[axis];
                entry = MathF.Max(entry, MathF.Min(a, b));
                exit = MathF.Min(exit, MathF.Max(a, b));
                if (entry > exit) return best;
            }
            if (node.Count == 0)
                return TraceNode(node.Right, start, delta, TraceNode(node.Start, start, delta, best));
            for (var i = node.Start; i < node.Start + node.Count; i++)
                best = _triangles[i].Intersect(start, delta, best);
            return best;
        }
    }
}
