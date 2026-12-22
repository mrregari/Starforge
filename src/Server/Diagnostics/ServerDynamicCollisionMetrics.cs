using GameShared.Systems;

namespace Starforge.Server.Diagnostics;

/// <summary>Суммарные счётчики dynamic collision для одного серверного тика.</summary>
public readonly record struct ServerDynamicCollisionMetrics(
    int BodyCount,
    int BroadphaseCandidateChecks,
    int BroadphasePairs,
    int NarrowphaseTests,
    int ResolvedContacts,
    int SweptContacts)
{
    public ServerDynamicCollisionMetrics Add(DynamicShipCollisionSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        return new ServerDynamicCollisionMetrics(
            BodyCount + system.LastBodyCount,
            BroadphaseCandidateChecks + system.LastBroadphaseCandidateCheckCount,
            BroadphasePairs + system.LastBroadphasePairCount,
            NarrowphaseTests + system.LastNarrowphaseTestCount,
            ResolvedContacts + system.LastResolvedContactCount,
            SweptContacts + system.LastSweptContactCount);
    }
}
