using GameShared.World;
using Starforge.Server.Debugging;
using Starforge.Server.Diagnostics;
using Xunit;

namespace Starforge.Tests;

public sealed class DeveloperCommandRegistryTests
{
    private static DeveloperCommandContext CreateContext(bool isHomeSector = true) =>
        new(
            Guid.Parse("3f4dbb8c-82e4-4f4e-a9a8-0936a1286210"u8),
            IsBuilderMode: true,
            IsHomeSector: isHomeSector,
            SectorId: new SectorId(Guid.Parse("a60b31d5-bb27-4b9d-9e80-18edbe75af80"u8)),
            ControlledEntityId: 42,
            ConnectedClients: 3,
            LoadedSectors: 5,
            ActiveSectors: 2,
            DynamicCollisionMetrics: new ServerDynamicCollisionMetrics(12, 34, 5, 6, 7, 8));

    [Fact]
    public void EmptyDeveloperAllowList_DisablesDeveloperAccessByDefault()
    {
        Assert.Empty(DeveloperAccessList.Parse(null));
        Assert.Empty(DeveloperAccessList.Parse("  "));
    }

    [Fact]
    public void DeveloperAllowList_ParsesCommaAndWhitespaceSeparatedPlayerIds()
    {
        Guid first = Guid.NewGuid();
        Guid second = Guid.NewGuid();

        IReadOnlySet<Guid> ids = DeveloperAccessList.Parse($"{first}, {second}");

        Assert.Equal(2, ids.Count);
        Assert.Contains(first, ids);
        Assert.Contains(second, ids);
    }

    [Fact]
    public void DeveloperAllowList_RejectsMalformedAndEmptyGuids()
    {
        Assert.Throws<FormatException>(() => DeveloperAccessList.Parse("not-a-guid"));
        Assert.Throws<FormatException>(() => DeveloperAccessList.Parse(Guid.Empty.ToString()));
    }

    [Fact]
    public void HelpCommand_ListsAllImplementedCommandsAndMarksWorldMutations()
    {
        var registry = new DeveloperCommandRegistry();

        Assert.True(registry.TryExecute("help", CreateContext(), out string response));

        Assert.Contains("help, status, physics, arena, spawnship, spawnasteroid, arena_reset", response);
        Assert.Contains("Home Sector", response, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void StatusCommand_ReportsAuthenticatedSessionAndServerCounts()
    {
        var registry = new DeveloperCommandRegistry();

        Assert.True(registry.TryExecute("STATUS", CreateContext(), out string response));

        Assert.Contains("PlayerId=3f4dbb8c-82e4-4f4e-a9a8-0936a1286210", response);
        Assert.Contains("mode=Builder", response);
        Assert.Contains("clients=3", response);
        Assert.Contains("sectors=2/5", response);
    }

    [Fact]
    public void PhysicsCommand_ReportsAuthoritativeLastTickCollisionCounters()
    {
        var registry = new DeveloperCommandRegistry();

        Assert.True(registry.TryExecute("physics", CreateContext(), out string response));

        Assert.Contains("bodies=12", response);
        Assert.Contains("broadphaseChecks=34", response);
        Assert.Contains("broadphasePairs=5", response);
        Assert.Contains("narrowphaseTests=6", response);
        Assert.Contains("resolvedContacts=7", response);
        Assert.Contains("sweptContacts=8", response);
        Assert.Contains("последний серверный тик", response, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ArenaCommand_ReportsServerObstacleCountOnlyInHomeSector()
    {
        var registry = new DeveloperCommandRegistry();

        Assert.True(registry.TryExecute("arena", CreateContext(), out string homeResponse));
        Assert.Contains("серверная физика", homeResponse, StringComparison.OrdinalIgnoreCase);

        Assert.True(registry.TryExecute("arena", CreateContext(isHomeSector: false), out string remoteResponse));
        Assert.Contains("только в Home Sector", remoteResponse);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("unknown")]
    [InlineData("status --all")]
    [InlineData("status\nhelp")]
    public void InvalidOrUnknownCommands_AreRejected(string command)
    {
        var registry = new DeveloperCommandRegistry();

        Assert.False(registry.TryExecute(command, CreateContext(), out _));
    }

    [Fact]
    public void OversizedCommand_IsRejected()
    {
        var registry = new DeveloperCommandRegistry();

        Assert.False(registry.TryExecute(
            new string('x', DeveloperCommandRegistry.MaximumCommandLength + 1),
            CreateContext(),
            out _));
    }
}
