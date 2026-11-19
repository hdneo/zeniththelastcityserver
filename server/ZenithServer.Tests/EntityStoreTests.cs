using Zenith.Protocol.Components;
using Zenith.Protocol.Schema;
using ZenithServer.ZenFabric;
using Xunit;

namespace ZenithServer.Tests;

public sealed class EntityStoreTests
{
    [Fact]
    public void PoseReplayKeepsLatestCompletePoseOnEachSideOfOtherUpdates()
    {
        var store = new EntityStore();
        var snapshot = CharacterEntities.ZSyncSnapshot(default, 1000);
        var entity = store.Create(1001, [new(Ids.ZSyncComponent, snapshot)], visibleToWorker: 1000, shareInArea: true);
        var component = entity.Components[Ids.ZSyncComponent];
        var attachment = new SchemaWriter();
        attachment.AddEmptyOption(4);
        var detach = attachment.ToArray();
        var first = Pose(1);
        var beforeDetach = Pose(2);
        var afterDetach = Pose(3);
        var latest = Pose(4);
        var older = Pose(3.5);
        var noTime = Pose(5, includeTime: false);
        var latestNoTime = Pose(6, includeTime: false);

        foreach (var update in new[] { first, beforeDetach, detach, afterDetach, latest, older, noTime, latestNoTime })
            store.ApplyUpdate(entity, Ids.ZSyncComponent, update, 256);

        Assert.Same(snapshot, component.Data);
        Assert.Collection(component.UpdateLog, update => Assert.Same(beforeDetach, update),
            update => Assert.Same(detach, update), update => Assert.Same(latest, update),
            update => Assert.Same(older, update), update => Assert.Same(latestNoTime, update));
    }

    private static byte[] Pose(double timestamp, bool includeTime = true)
    {
        var writer = new SchemaWriter();
        CharacterEntities.WriteZSyncPose(writer, ((float)timestamp, 0, 0), 0xDFF7FDFF);
        if (includeTime) writer.AddDouble(5, timestamp);
        return writer.ToArray();
    }
}
