using Zenith.Protocol.Schema;
using ZenithServer.ZenFabric;
using Xunit;

namespace ZenithServer.Tests;

public sealed class EnemyAttackTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void SharkWarningEncodesTheSameHorizontalDirectionAsTheAttack(int cueIndex)
    {
        var attack = EnemyAttack.For("EnemyBase-SharkPirate-Boss-Reimagined").Single(attack => attack.Index == 3);
        var area = attack.Cues[cueIndex].Area!;
        var reader = new SchemaReader(EnemyAttack.Warn(area, (-250, 4, 90), MathF.Atan2(3, -4), 1));
        Assert.Equal(1007u, reader.ReadFieldId());
        var warning = new SchemaReader(reader.ReadBytesSpan());
        Assert.Equal(1u, warning.ReadFieldId());
        Assert.Equal(area.Shape, warning.ReadInt32());
        Assert.Equal(2u, warning.ReadFieldId());
        warning.ReadFloat();
        Assert.Equal(3u, warning.ReadFieldId());
        warning.ReadFloat();
        Assert.Equal(4u, warning.ReadFieldId());
        var location = new SchemaReader(warning.ReadBytesSpan());
        Assert.Equal(1u, location.ReadFieldId());
        location.ReadBytesSpan();
        Assert.Equal(2u, location.ReadFieldId());
        Assert.True(location.ReadOptionHasValue());
        var direction = new SchemaReader(location.ReadBytesSpan());
        Assert.Equal(1u, direction.ReadFieldId());
        Assert.Equal(60_000, direction.ReadInt32());
        Assert.Equal(2u, direction.ReadFieldId());
        Assert.Equal(0, direction.ReadInt32());
        Assert.Equal(3u, direction.ReadFieldId());
        Assert.Equal(-80_000, direction.ReadInt32());
        Assert.Equal(3u, location.ReadFieldId());
        Assert.False(location.ReadOptionHasValue());
    }
}
