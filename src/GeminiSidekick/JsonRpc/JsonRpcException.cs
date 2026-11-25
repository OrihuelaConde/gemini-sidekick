using System.Text.Json.Nodes;

namespace GeminiSidekick.JsonRpc;

/// <summary>Represents a JSON-RPC error, either received from the peer or raised by a local handler.</summary>
public sealed class JsonRpcException : Exception
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    /// <summary>Initializes a new instance of the <see cref="JsonRpcException"/> class.</summary>
    /// <param name="code">The JSON-RPC error code.</param>
    /// <param name="message">The human-readable error message.</param>
    /// <param name="data">The optional structured payload that accompanies the error.</param>
    public JsonRpcException(int code, string message, JsonNode? data = null)
        : base(message)
    {
        Code = code;
        ErrorData = data;
    }

    /// <summary>Gets the JSON-RPC error code.</summary>
    public int Code { get; }

    /// <summary>Gets the structured payload that accompanies the error, or <see langword="null"/> if there is none.</summary>
    public JsonNode? ErrorData { get; }
}
