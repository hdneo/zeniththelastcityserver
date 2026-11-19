using Zenith.Protocol.Schema;
using ZenithServer.ZenFabric;
using Xunit;

namespace ZenithServer.Tests;

public sealed class ReimaginedSessionResultsTests
{
    [Fact]
    public void SessionResponseEncodesParticipantStatsAndFreezesAtCompletion()
    {
        var results = new ReimaginedSessionResults(1_000);
        results.Join(23, "player");
        results.HitEnemy(23, "Boulger", 98, killed: false);
        results.HitEnemy(23, "Boulger", 42, killed: true);
        results.HitPlayer(23, "Boulger", 100, killed: true);
        results.Fall(23);
        results.Finish(15_300);
        results.HitEnemy(23, "Boulger", 100, killed: true);
        results.Join(24, "visitor");
        Assert.Null(results.Write("visitor", 20_000));

        var response = new SchemaReader(Assert.IsType<byte[]>(results.Write("player", 20_000)));
        Assert.Equal(1u, response.ReadFieldId());
        Assert.Equal(14, response.ReadInt32());
        Assert.Equal(2u, response.ReadFieldId());
        Assert.Equal(1, response.ReadInt32());
        var entry = new SchemaReader(response.ReadBytesSpan());
        Assert.Equal(1u, entry.ReadFieldId());
        Assert.Equal("player", entry.ReadOptionalString());
        Assert.Equal(2u, entry.ReadFieldId());
        var player = new SchemaReader(entry.ReadBytesSpan());
        ReadMobCount(ref player, 1);
        ReadMobCount(ref player, 2);
        Assert.Equal(3u, player.ReadFieldId());
        Assert.Equal(1, player.ReadInt32());
        Assert.Equal(4u, player.ReadFieldId());
        Assert.Equal(140, player.ReadInt32());
        Assert.Equal(5u, player.ReadFieldId());
        Assert.Equal(100, player.ReadInt32());
        Assert.Equal(6u, player.ReadFieldId());
        Assert.Equal(0, player.ReadInt32());
        Assert.False(player.HasMore);
        Assert.False(entry.HasMore);
        Assert.False(response.HasMore);
    }

    private static void ReadMobCount(ref SchemaReader player, uint field)
    {
        Assert.Equal(field, player.ReadFieldId());
        Assert.Equal(1, player.ReadInt32());
        var mob = new SchemaReader(player.ReadBytesSpan());
        Assert.Equal(1u, mob.ReadFieldId());
        Assert.Equal("Boulger", mob.ReadOptionalString());
        Assert.Equal(2u, mob.ReadFieldId());
        Assert.Equal(1, mob.ReadInt32());
        Assert.False(mob.HasMore);
    }
}
