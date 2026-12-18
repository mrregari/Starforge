using System.Security.Cryptography;

namespace Starforge.Server.World;

/// <summary>Загрузка ключа сохранений из внешнего секрета. В файлы мира ключ не записывается.</summary>
public static class SectorSaveKey
{
    public const string EnvironmentVariableName = "STARFORGE_WORLD_SAVE_KEY";
    public const int KeySizeBytes = 32;

    public static byte[] LoadFromEnvironment(string variableName = EnvironmentVariableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variableName);
        return ParseBase64(Environment.GetEnvironmentVariable(variableName), variableName);
    }

    /// <summary>Проверяет Base64-представление 256-битного ключа.</summary>
    public static byte[] ParseBase64(string? encoded, string sourceName = EnvironmentVariableName)
    {
        if (string.IsNullOrWhiteSpace(encoded))
            throw new InvalidOperationException(
                $"Не задан секрет {sourceName}. Создайте случайный 32-байтовый ключ и передайте его через защищённое хранилище секретов.");

        byte[] key;
        try
        {
            key = Convert.FromBase64String(encoded);
        }
        catch (FormatException exception)
        {
            throw new InvalidOperationException($"Секрет {sourceName} должен быть корректной строкой Base64.", exception);
        }

        if (key.Length != KeySizeBytes)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException(
                $"Секрет {sourceName} должен декодироваться ровно в {KeySizeBytes} байт.");
        }

        return key;
    }
}
