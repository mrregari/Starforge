using System.Security.Cryptography;
using Engine.Entities;
using GameShared.Content;
using GameShared.World;
using Starforge.Server.World;
using Xunit;

namespace Starforge.Tests;

public sealed class SectorTransitionTests
{
    [Fact]
    public void Hyperjump_AllowsAdjacentGalaxyMapPosition()
    {
        Assert.True(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(1, 0, 0)));
    }

    [Fact]
    public void Hyperjump_AllowsNegativeGalaxyMapPosition()
    {
        Assert.True(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(-5, 2, 7),
            new SectorCoordinates(-5, 1, 7)));
    }

    [Fact]
    public void Hyperjump_RejectsSameSector()
    {
        var sector = new SectorCoordinates(4, -2, 8);
        Assert.False(SectorTransitionRules.CanHyperjump(sector, sector));
    }

    [Theory]
    [InlineData(1, 1, 0)]
    [InlineData(2, 0, 0)]
    [InlineData(0, 0, 0)]
    [InlineData(-1, -1, -1)]
    public void Hyperjump_RejectsTargetsOutsideDefaultRange(int x, int y, int z)
    {
        Assert.False(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(x, y, z)));
    }

    [Fact]
    public void Hyperjump_UsesConfigurableGalaxyMapRange()
    {
        Assert.True(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(2, -1, 0),
            maximumRange: 3));
        Assert.False(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(2, -1, 0),
            maximumRange: 2));
    }

    [Fact]
    public void Hyperjump_RejectsNonPositiveRange()
    {
        Assert.False(SectorTransitionRules.CanHyperjump(
            new SectorCoordinates(0, 0, 0),
            new SectorCoordinates(1, 0, 0),
            maximumRange: 0));
    }
    [Fact]
    public async Task SectorTransitionPersistenceCoordinator_CommitsDestinationBeforeSourceCleanup()
    {
        string directory = Path.Combine(
            Path.GetTempPath(),
            "starforge-sector-transition-persistence",
            Guid.NewGuid().ToString("N"));
        byte[] key = RandomNumberGenerator.GetBytes(SectorSaveKey.KeySizeBytes);

        try
        {
            GameContent content = ContentLoader.Load();
            GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
            using var store = new FileSectorSnapshotStore(directory, key);
            CryptographicOperations.ZeroMemory(key);

            var runtimes = new SectorRuntimeManager(galaxy, content, store);
            SectorRuntime source = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
            SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
            DateTimeOffset transferTime = DateTimeOffset.UtcNow.AddSeconds(1);

            SectorSnapshot sourceSnapshot = SectorSnapshotService.Capture(source) with
            {
                SavedAtUtc = transferTime
            };
            SectorSnapshot destinationSnapshot = SectorSnapshotService.Capture(destination) with
            {
                SavedAtUtc = transferTime.AddMilliseconds(1)
            };

            SectorTransitionPersistenceResult result =
                await SectorTransitionPersistenceCoordinator.PersistAsync(
                    runtimes,
                    sourceSnapshot,
                    destinationSnapshot);

            Assert.True(result.DestinationSaved);
            Assert.True(result.SourceCleanupSaved);
            Assert.Null(result.DestinationFailure);
            Assert.Null(result.SourceCleanupFailure);

            SectorSnapshot? savedSource = await store.LoadAsync(source.Id);
            SectorSnapshot? savedDestination = await store.LoadAsync(destination.Id);
            Assert.NotNull(savedSource);
            Assert.NotNull(savedDestination);
            Assert.Equal(sourceSnapshot.SavedAtUtc.ToUnixTimeMilliseconds(), savedSource.SavedAtUtc.ToUnixTimeMilliseconds());
            Assert.Equal(destinationSnapshot.SavedAtUtc.ToUnixTimeMilliseconds(), savedDestination.SavedAtUtc.ToUnixTimeMilliseconds());
            Assert.True(savedDestination.SavedAtUtc > savedSource.SavedAtUtc);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task SectorTransitionPersistenceCoordinator_DoesNotAttemptSourceCleanupWhenDestinationSaveFails()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        DateTimeOffset transferTime = DateTimeOffset.UtcNow.AddSeconds(1);

        SectorSnapshot sourceSnapshot = SectorSnapshotService.Capture(source) with
        {
            SavedAtUtc = transferTime
        };
        SectorSnapshot destinationSnapshot = SectorSnapshotService.Capture(destination) with
        {
            SavedAtUtc = transferTime.AddMilliseconds(1)
        };

        SectorTransitionPersistenceResult result =
            await SectorTransitionPersistenceCoordinator.PersistAsync(
                runtimes,
                sourceSnapshot,
                destinationSnapshot);

        Assert.False(result.DestinationSaved);
        Assert.False(result.SourceCleanupSaved);
        Assert.IsType<InvalidOperationException>(result.DestinationFailure);
        Assert.Null(result.SourceCleanupFailure);
    }

    [Fact]
    public async Task SectorTransitionPersistenceCoordinator_RejectsDestinationWithOlderTimestamp()
    {
        GameContent content = ContentLoader.Load();
        GalaxyRegistry galaxy = GalaxyRegistry.CreateDevelopmentRegistry();
        var runtimes = new SectorRuntimeManager(galaxy, content);
        SectorRuntime source = runtimes.GetOrCreate(GalaxyRegistry.HomeSectorId);
        SectorRuntime destination = runtimes.GetOrCreate(GalaxyRegistry.PositiveXSectorId);
        DateTimeOffset timestamp = DateTimeOffset.UtcNow;

        SectorSnapshot sourceSnapshot = SectorSnapshotService.Capture(source) with { SavedAtUtc = timestamp };
        SectorSnapshot destinationSnapshot = SectorSnapshotService.Capture(destination) with
        {
            SavedAtUtc = timestamp.AddMilliseconds(-1)
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            SectorTransitionPersistenceCoordinator.PersistAsync(
                runtimes,
                sourceSnapshot,
                destinationSnapshot));
    }


}
