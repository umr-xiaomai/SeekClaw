namespace SeekClaw.Runtime.Acp;

public enum AcpError
{
    Unavailable,
    AuthenticationRequired,
    Protocol,
    SessionNotFound,
    RequestFailed
}

public sealed class AcpException(AcpError kind, string message, int? rpcCode = null) : Exception(message)
{
    public AcpError Kind { get; } = kind;
    public int? RpcCode { get; } = rpcCode;
}
