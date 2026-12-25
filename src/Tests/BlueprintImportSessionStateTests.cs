using System.Numerics;
using System.Security.Cryptography;
using Engine.Prototypes;
using Engine.Structures;
using Engine.World;
using GameShared.Content;
using GameShared.Networking;
using GameShared.Systems;
using Starforge.Server.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class BlueprintImportSessionStateTests
{
    private static ClientBlueprintImportBegin CreateBegin(
        int totalBytes,
        int chunkCount,
        long requestId = 1,
        long expectedRevision = 4) =>
        new(
            NetworkMessageTypes.BlueprintImportBegin,
            requestId,
            expectedRevision,
            totalBytes,
            chunkCount,
            new string('A', 64));

    private static BlockRegistry CreateRegistry()
    {
        var prototypes = new PrototypeManager();
        prototypes.LoadYaml("""
            id: core
            name: Core
            components:
              - type: shipBlock
                properties:
                  mass: "10"
                  maxHealth: "100"
                  isCore: "true"
                  canResize: "false"
            """);
        return BlockRegistry.Build(prototypes, GameComponentFactories.CreateDefault());
    }

    [Fact]
    public void TryAppend_ReturnsPayloadOnlyAfterAllSequentialChunksArrive()
    {
        var state = new BlueprintImportSessionState();
        byte[] payload = new byte[ClientBlueprintImportBegin.ChunkBytes + 3];
        RandomNumberGenerator.Fill(payload);
        ClientBlueprintImportBegin begin = CreateBegin(
            payload.Length,
            chunkCount: 2,
            requestId: 7,
            expectedRevision: 11);

        Assert.True(state.TryBegin(begin, isBuilderMode: true, currentRevision: 11, out string beginError), beginError);
        Assert.True(state.HasActiveUpload);

        var firstChunk = new ClientBlueprintImportChunk(
            NetworkMessageTypes.BlueprintImportChunk,
            RequestId: 7,
            Index: 0,
            Data: payload.AsSpan(0, ClientBlueprintImportBegin.ChunkBytes).ToArray());
        Assert.True(state.TryAppend(
            firstChunk,
            out byte[]? partialPayload,
            out long partialRevision,
            out string partialSha,
            out string firstError), firstError);
        Assert.Null(partialPayload);
        Assert.Equal(0, partialRevision);
        Assert.Equal(string.Empty, partialSha);
        Assert.True(state.HasActiveUpload);

        var finalChunk = new ClientBlueprintImportChunk(
            NetworkMessageTypes.BlueprintImportChunk,
            RequestId: 7,
            Index: 1,
            Data: payload.AsSpan(ClientBlueprintImportBegin.ChunkBytes).ToArray());
        Assert.True(state.TryAppend(
            finalChunk,
            out byte[]? completedPayload,
            out long expectedRevision,
            out string expectedSha,
            out string finalError), finalError);
        Assert.Equal(payload, completedPayload);
        Assert.Equal(11, expectedRevision);
        Assert.Equal(new string('A', 64), expectedSha);
        Assert.False(state.HasActiveUpload);
    }

    [Fact]
    public void TryAppend_RejectsOutOfOrderChunkAndClearsUploadState()
    {
        var state = new BlueprintImportSessionState();
        ClientBlueprintImportBegin begin = CreateBegin(
            ClientBlueprintImportBegin.ChunkBytes + 1,
            chunkCount: 2,
            requestId: 8);
        Assert.True(state.TryBegin(begin, isBuilderMode: true, currentRevision: 4, out string beginError), beginError);

        var outOfOrder = new ClientBlueprintImportChunk(
            NetworkMessageTypes.BlueprintImportChunk,
            RequestId: 8,
            Index: 1,
            Data: [0x42]);
        Assert.False(state.TryAppend(
            outOfOrder,
            out byte[]? payload,
            out _,
            out _,
            out string error));
        Assert.Null(payload);
        Assert.Equal("Чанки чертежа пришли не по порядку или превышают заявленный размер.", error);
        Assert.False(state.HasActiveUpload);
    }

    [Fact]
    public void TryBegin_RequiresBuilderModeAndCurrentRevision()
    {
        var state = new BlueprintImportSessionState();
        ClientBlueprintImportBegin begin = CreateBegin(totalBytes: 3, chunkCount: 1);

        Assert.False(state.TryBegin(begin, isBuilderMode: false, currentRevision: 4, out string modeError));
        Assert.Equal("Передача чертежа доступна только в личной строительной комнате.", modeError);
        Assert.False(state.HasActiveUpload);

        Assert.False(state.TryBegin(begin, isBuilderMode: true, currentRevision: 5, out string revisionError));
        Assert.Equal("Верфь уже изменилась (revision 5); обновите предпросмотр.", revisionError);
        Assert.False(state.HasActiveUpload);
    }

    [Fact]
    public void Preview_IsBoundToTokenAndExpectedRevision()
    {
        var state = new BlueprintImportSessionState();
        var structure = new BlockStructure("preview-session-test", 3, 3, 3, CreateRegistry());
        var preview = new BlueprintImportSessionState.PendingBlueprintImport(
            Guid.NewGuid(),
            ExpectedRevision: 17,
            structure,
            "Preview",
            BlockCount: 1,
            Mass: 10f,
            BoundsSize: Vector3.One,
            DateTimeOffset.UtcNow.AddSeconds(30));

        state.SetPreview(preview, isBuilderMode: true);
        Assert.Same(preview, state.Preview);
        Assert.True(state.TryGetPreview(
            preview.Token,
            expectedRevision: 17,
            isBuilderMode: true,
            currentRevision: 17,
            out BlueprintImportSessionState.PendingBlueprintImport? found,
            out string getError), getError);
        Assert.Same(preview, found);

        Assert.False(state.TryGetPreview(
            preview.Token,
            expectedRevision: 18,
            isBuilderMode: true,
            currentRevision: 18,
            out _,
            out string revisionError));
        Assert.Equal("Верфь изменилась после предпросмотра; проверьте чертёж заново.", revisionError);
        Assert.Null(state.Preview);
    }

    [Fact]
    public void Cancel_ClearsMatchingUploadOrPreviewToken()
    {
        var uploadState = new BlueprintImportSessionState();
        ClientBlueprintImportBegin begin = CreateBegin(totalBytes: 3, chunkCount: 1, requestId: 9);
        Assert.True(uploadState.TryBegin(begin, isBuilderMode: true, currentRevision: 4, out string beginError), beginError);
        Assert.True(uploadState.Cancel(uploadRequestId: 9, token: null));
        Assert.False(uploadState.HasActiveUpload);

        var previewState = new BlueprintImportSessionState();
        var structure = new BlockStructure("preview-cancel-test", 3, 3, 3, CreateRegistry());
        var preview = new BlueprintImportSessionState.PendingBlueprintImport(
            Guid.NewGuid(),
            ExpectedRevision: 4,
            structure,
            "Cancel me",
            BlockCount: 1,
            Mass: 10f,
            BoundsSize: Vector3.One,
            DateTimeOffset.UtcNow.AddSeconds(30));
        previewState.SetPreview(preview, isBuilderMode: true);
        Assert.True(previewState.Cancel(uploadRequestId: 0, token: preview.Token));
        Assert.Null(previewState.Preview);
    }
    private sealed class ManualTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan duration) => _utcNow += duration;
    }

    [Fact]
    public void TryExpire_ExpiresOnlyMatchingUploadAfterItsDeadline()
    {
        DateTimeOffset start = new(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var state = new BlueprintImportSessionState(clock);
        ClientBlueprintImportBegin begin = CreateBegin(
            totalBytes: 3,
            chunkCount: 1,
            requestId: 61);

        Assert.True(state.TryBegin(begin, isBuilderMode: true, currentRevision: 4, out string error), error);
        Assert.True(state.HasActiveUpload);
        Assert.False(state.TryExpire(requestId: 60));

        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.False(state.TryExpire(requestId: 61));
        Assert.True(state.HasActiveUpload);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(state.TryExpire(requestId: 61));
        Assert.False(state.HasActiveUpload);
        Assert.False(state.TryExpire(requestId: 61));
    }

    [Fact]
    public void TryBegin_ClearsExpiredPreviewAndAllowsNextUpload()
    {
        DateTimeOffset start = new(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var state = new BlueprintImportSessionState(clock);
        var structure = new BlockStructure("expired-preview-test", 3, 3, 3, CreateRegistry());
        var preview = new BlueprintImportSessionState.PendingBlueprintImport(
            Guid.NewGuid(),
            ExpectedRevision: 4,
            structure,
            "Expired preview",
            BlockCount: 1,
            Mass: 10f,
            BoundsSize: Vector3.One,
            start.AddSeconds(1));

        state.SetPreview(preview, isBuilderMode: true);
        clock.Advance(TimeSpan.FromSeconds(2));

        ClientBlueprintImportBegin begin = CreateBegin(
            totalBytes: 3,
            chunkCount: 1,
            requestId: 62);
        Assert.True(state.TryBegin(begin, isBuilderMode: true, currentRevision: 4, out string error), error);
        Assert.Null(state.Preview);
        Assert.True(state.HasActiveUpload);
    }

    [Fact]
    public void TryGetPreview_RejectsExpiredTokenAndClearsIt()
    {
        DateTimeOffset start = new(2026, 12, 25, 16, 0, 0, TimeSpan.Zero);
        var clock = new ManualTimeProvider(start);
        var state = new BlueprintImportSessionState(clock);
        var structure = new BlockStructure("expired-preview-lookup-test", 3, 3, 3, CreateRegistry());
        var preview = new BlueprintImportSessionState.PendingBlueprintImport(
            Guid.NewGuid(),
            ExpectedRevision: 4,
            structure,
            "Expired preview",
            BlockCount: 1,
            Mass: 10f,
            BoundsSize: Vector3.One,
            start.AddSeconds(1));
        state.SetPreview(preview, isBuilderMode: true);

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(state.TryGetPreview(
            preview.Token,
            expectedRevision: 4,
            isBuilderMode: true,
            currentRevision: 4,
            out BlueprintImportSessionState.PendingBlueprintImport? found,
            out _));
        Assert.Null(found);
        Assert.Null(state.Preview);
    }


}
