namespace Starforge.Client;

/// <summary>Одноразовые данные лаунчера, передаваемые дочернему клиенту через stdin.</summary>
internal sealed record ClientLoginCredentials(
    string UserName,
    string Password,
    bool RegisterAccount,
    string ServerAccessPassword = "");
