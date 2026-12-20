namespace Starforge.Client;

/// <summary>Одноразовые данные, передаваемые лаунчером дочернему клиенту через stdin.</summary>
internal sealed record ClientLoginCredentials(
    string UserName,
    string Password,
    bool RegisterAccount);
