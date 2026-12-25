namespace Starforge.Server.World;

/// <summary>
/// Совместимая точка входа для старого кода. Политика создания станций сосредоточена
/// в SectorContentSpawnService вместе с остальными правилами начального содержимого сектора.
/// </summary>
public static class MiningOutpostService
{
    public static bool EnsureInitialized(SectorRuntime runtime, bool allowHomeSector = false) =>
        SectorContentSpawnService.EnsureMiningOutpost(runtime, allowHomeSector);
}
