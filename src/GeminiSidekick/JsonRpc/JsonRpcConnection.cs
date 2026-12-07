using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GeminiSidekick.JsonRpc;

/// <summary>Handles a request received from the peer and produces its result.</summary>
/// <param name="method">The JSON-RPC method name.</param>
/// <param name="parameters">The request parameters, or <see langword="null"/> if the request has none.</param>
/// <param name="cancellationToken">A token that is cancelled when the peer cancels the request or the connection closes.</param>
/// <returns>The value to send back as the <c>result</c> member.</returns>
public delegate Task<JsonNode?> JsonRpcRequestHandler(string method, JsonNode? parameters, CancellationToken cancellationToken);

/// <summary>Handles a notification received from the peer.</summary>
/// <param name="method">The JSON-RPC method name.</param>
/// <param name="parameters">The notification parameters, or <see langword="null"/> if the notification has none.</param>
public delegate void JsonRpcNotificationHandler(string method, JsonNode? parameters);

/// <summary>
/// Implements a bidirectional JSON-RPC 2.0 peer over a pair of streams, with one JSON message per line.
/// </summary>
/// <remarks>
/// Both the Model Context Protocol (MCP) stdio transport and the Agent Client Protocol (ACP) stdio transport
/// use this framing, so the same class serves the MCP server side and the ACP client side.
/// Notifications are dispatched inline, in arrival order. Requests are dispatched concurrently.
/// </remarks>
public sealed class JsonRpcConnection
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = false };

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly string _name;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _incoming = new();
    private readonly CancellationTokenSource _closed = new();
    private long _nextId;

    private static readonly AsyncLocal<JsonNode?> CurrentId = new();

    /// <summary>Gets the <c>id</c> member of the request that the current handler is serving, or <see langword="null"/> outside a handler.</summary>
    public static JsonNode? CurrentRequestId => CurrentId.Value;

    /// <summary>Initializes a new instance of the <see cref="JsonRpcConnection"/> class.</summary>
    /// <param name="input">The stream that carries messages from the peer.</param>
    /// <param name="output">The stream that carries messages to the peer.</param>
    /// <param name="name">A short label that identifies the connection in log lines.</param>
    public JsonRpcConnection(Stream input, Stream output, string name)
    {
        _input = input;
        _output = output;
        _name = name;
    }

    /// <summary>Gets or sets the handler for requests received from the peer.</summary>
    public JsonRpcRequestHandler? RequestHandler { get; set; }

    /// <summary>Gets or sets the handler for notifications received from the peer.</summary>
    public JsonRpcNotificationHandler? NotificationHandler { get; set; }

    /// <summary>Gets a token that is cancelled when the connection closes.</summary>
    public CancellationToken Closed => _closed.Token;

    /// <summary>Reads and dispatches messages until the peer closes the stream.</summary>
    /// <param name="cancellationToken">A token that stops the read loop.</param>
    /// <returns>A task that completes when the stream ends or the token is cancelled.</returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(_input, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 16 * 1024, leaveOpen: true);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                Log.Trace($"{_name} <- {line}");
                JsonNode? message;
                try
                {
                    message = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    // Agents sometimes print banners or warnings on stdout. Skip anything that is not JSON.
                    Log.Debug($"{_name}: ignored a non-JSON line: {Truncate(line)}");
                    continue;
                }

                if (message is JsonArray batch)
                {
                    foreach (JsonNode? item in batch)
                    {
                        Dispatch(item);
                    }
                }
                else
                {
                    Dispatch(message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (IOException ex)
        {
            Log.Debug($"{_name}: the read loop ended: {ex.Message}");
        }
        finally
        {
            Close(new IOException($"The {_name} connection closed."));
        }
    }

    /// <summary>Sends a request and waits for the peer's response.</summary>
    /// <param name="method">The JSON-RPC method name.</param>
    /// <param name="parameters">The request parameters, or <see langword="null"/> to omit them.</param>
    /// <param name="cancellationToken">A token that abandons the wait. It doesn't notify the peer.</param>
    /// <returns>The <c>result</c> member of the response, or <see langword="null"/> if the result is JSON <c>null</c>.</returns>
    /// <exception cref="JsonRpcException">The peer answers with an error.</exception>
    /// <exception cref="IOException">The connection closes before the response arrives.</exception>
    public async Task<JsonNode?> RequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken = default)
    {
        long id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;

        try
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null)
            {
                message["params"] = parameters;
            }

            await WriteAsync(message).ConfigureAwait(false);
            using (cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken)))
            using (_closed.Token.Register(() => completion.TrySetException(new IOException($"The {_name} connection closed."))))
            {
                return await completion.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>Sends a notification to the peer.</summary>
    /// <param name="method">The JSON-RPC method name.</param>
    /// <param name="parameters">The notification parameters, or <see langword="null"/> to omit them.</param>
    /// <returns>A task that completes when the message is written.</returns>
    public Task NotifyAsync(string method, JsonNode? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters;
        }

        return WriteAsync(message);
    }

    /// <summary>Cancels the handler of a request that the peer sent earlier and that is still running.</summary>
    /// <param name="id">The <c>id</c> member of the request to cancel.</param>
    public void CancelIncoming(JsonNode? id)
    {
        if (id is not null && _incoming.TryGetValue(id.ToJsonString(), out CancellationTokenSource? source))
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Closes the connection and fails every pending request.</summary>
    public void Close() => Close(new IOException($"The {_name} connection closed."));

    private void Close(Exception reason)
    {
        if (_closed.IsCancellationRequested)
        {
            return;
        }

        try
        {
            _closed.Cancel();
        }
        catch (AggregateException)
        {
        }

        foreach (TaskCompletionSource<JsonNode?> completion in _pending.Values)
        {
            completion.TrySetException(reason);
        }
    }

    private void Dispatch(JsonNode? message)
    {
        if (message is not JsonObject obj)
        {
            return;
        }

        JsonNode? id = obj["id"];
        string? method = GetString(obj["method"]);

        if (method is null)
        {
            HandleResponse(obj, id);
            return;
        }

        JsonNode? parameters = obj["params"];
        if (id is null)
        {
            try
            {
                NotificationHandler?.Invoke(method, parameters);
            }
            catch (Exception ex)
            {
                Log.Warn($"{_name}: the handler for notification '{method}' failed: {ex.Message}");
            }

            return;
        }

        // Register the request before its handler starts, so that a cancellation that follows it at once finds it.
        var source = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        string key = id.ToJsonString();
        _incoming[key] = source;
        _ = Task.Run(() => HandleRequestAsync(id.DeepClone(), key, source, method, parameters));
    }

    private void HandleResponse(JsonObject obj, JsonNode? id)
    {
        if (id is not JsonValue idValue || !idValue.TryGetValue(out long key) || !_pending.TryGetValue(key, out TaskCompletionSource<JsonNode?>? completion))
        {
            return;
        }

        if (obj["error"] is JsonObject error)
        {
            int code = error["code"] is JsonValue codeValue && codeValue.TryGetValue(out int parsed) ? parsed : JsonRpcException.InternalError;
            string text = GetString(error["message"]) ?? "Unknown error";
            completion.TrySetException(new JsonRpcException(code, text, error["data"]?.DeepClone()));
        }
        else
        {
            completion.TrySetResult(obj["result"]?.DeepClone());
        }
    }

    private async Task HandleRequestAsync(JsonNode id, string key, CancellationTokenSource registered, string method, JsonNode? parameters)
    {
        using CancellationTokenSource source = registered;

        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        try
        {
            if (RequestHandler is null)
            {
                throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
            }

            CurrentId.Value = id;
            JsonNode? result = await RequestHandler(method, parameters, source.Token).ConfigureAwait(false);
            response["result"] = result ?? new JsonObject();
        }
        catch (JsonRpcException ex)
        {
            response["error"] = BuildError(ex.Code, ex.Message, ex.ErrorData);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
            // MCP and ACP both say to send nothing more for a request that the peer cancelled.
            return;
        }
        catch (Exception ex)
        {
            Log.Warn($"{_name}: the handler for '{method}' failed: {ex}");
            response["error"] = BuildError(JsonRpcException.InternalError, ex.Message, null);
        }
        finally
        {
            _incoming.TryRemove(new KeyValuePair<string, CancellationTokenSource>(key, source));
        }

        try
        {
            await WriteAsync(response).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Log.Debug($"{_name}: could not write the response to '{method}': {ex.Message}");
        }
    }

    private static JsonObject BuildError(int code, string message, JsonNode? data)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = Secrets.Redact(message) };
        if (data is not null)
        {
            error["data"] = data.DeepClone();
        }

        return error;
    }

    private async Task WriteAsync(JsonObject message)
    {
        string text = message.ToJsonString(WriteOptions);
        Log.Trace($"{_name} -> {text}");
        byte[] bytes = Utf8NoBom.GetBytes(text + "\n");

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(bytes).ConfigureAwait(false);
            await _output.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "…";
}
