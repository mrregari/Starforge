using System.Security.Cryptography;
using Engine.Structures;
using Engine.World;

namespace Starforge.Server.World;

/// <summary>Проверенный документ и восстановленный кандидат приватной верфи.</summary>
internal sealed record BlueprintImportValidationResult(
    ShipBlueprintDocument Document,
    BlockStructure Structure);

/// <summary>
/// Валидирует полученный portable blueprint payload и восстанавливает кандидат структуры.
/// Не управляет TCP upload, chunk buffers, rate limits, preview token или применением в session.
/// </summary>
internal static class BlueprintImportValidationService
{
    internal static BlueprintImportValidationResult ValidateAndRestore(
        byte[] payload,
        string expectedSha256,
        BlockRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedSha256);
        ArgumentNullException.ThrowIfNull(registry);

        byte[] expectedHash;
        try
        {
            expectedHash = Convert.FromHexString(expectedSha256);
        }
        catch (FormatException exception)
        {
            throw new InvalidDataException(
                "Сохранённая контрольная сумма чертежа имеет некорректный формат.",
                exception);
        }

        byte[] actualHash = SHA256.HashData(payload);
        bool hashMatches;
        try
        {
            hashMatches = CryptographicOperations.FixedTimeEquals(expectedHash, actualHash);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedHash);
            CryptographicOperations.ZeroMemory(actualHash);
        }

        if (!hashMatches)
            throw new InvalidDataException("Контрольная сумма чертежа не совпала.");

        ShipBlueprintDocument document = ShipBlueprintService.Deserialize(payload);
        BlockStructure structure = ShipBlueprintService.Restore(document, registry);
        return new BlueprintImportValidationResult(document, structure);
    }
}
