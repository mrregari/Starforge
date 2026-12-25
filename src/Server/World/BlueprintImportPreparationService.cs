using System.Security.Cryptography;
using Engine.Structures;

namespace Starforge.Server.World;

/// <summary>Проверенный документ и изолированная кандидатная структура для предпросмотра.</summary>
internal readonly record struct BlueprintImportPreparationCandidate(
    ShipBlueprintDocument Document,
    BlockStructure Structure);

/// <summary>
/// Проверяет SHA-256 перед разбором JSON и восстанавливает blueprint в отдельную BlockStructure.
/// Не управляет chunk transfer, сессионными токенами, revision fence, заменой BuilderWorld или persistence.
/// </summary>
internal static class BlueprintImportPreparationService
{
    internal static BlueprintImportPreparationCandidate PrepareCandidate(
        byte[] payload,
        string expectedSha256,
        BlockRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);
        ArgumentNullException.ThrowIfNull(registry);

        byte[] expectedHash = Convert.FromHexString(expectedSha256);
        byte[] actualHash = SHA256.HashData(payload);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                throw new InvalidDataException("Контрольная сумма чертежа не совпала.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(actualHash);
        }

        ShipBlueprintDocument document = ShipBlueprintService.Deserialize(payload);
        BlockStructure candidate = ShipBlueprintService.Restore(document, registry);
        return new BlueprintImportPreparationCandidate(document, candidate);
    }
}
