namespace GameShared.Networking;

public static class ServerAccessMessageTypes
{
    public const string LoginRequest = "serverAccessLoginRequest";
    public const string LoginResponse = "serverAccessLoginResponse";
    public const string LoginProof = "serverAccessLoginProof";
    public const string LoginResult = "serverAccessLoginResult";
}

public sealed record ClientServerAccessLoginRequest(string Type, string LoginRequest);
public sealed record ServerServerAccessLoginResponse(string Type, string LoginResponse);
public sealed record ClientServerAccessLoginProof(string Type, string FinishLoginRequest);
public sealed record ServerServerAccessLoginResult(string Type, bool Accepted, string Message);
