using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using GeminiSidekick.JsonRpc;

namespace GeminiSidekick.Acp;

/// <summary>Represents a failure that the caller can fix by signing in to the agent.</summary>
public sealed class AuthenticationRequiredException(string message) : Exception(message);

/// <summary>Decides the answer to a <c>session/request_permission</c> request.</summary>
/// <param name="sessionId">The session that asks for permission.</param>
/// <param name="request">The request parameters.</param>
/// <returns>The <c>optionId</c> to select, or <see langword="null"/> to answer that the request is cancelled.</returns>
public delegate Task<string?> PermissionHandler(string sessionId, JsonObject request);

/// <summary>
/// Implements the client side of the Agent Client Protocol (ACP) against an agent that runs as a child process.
/// </summary>
/// <remarks>
/// The client speaks protocol versions 1 and 2. It offers version 2 and follows the version that the agent selects.
/// A single agent process serves every session. The process starts on first use and restarts after a crash.
/// </remarks>
public sealed partial class AcpClient : IAsyncDisposable
{
    private const int HighestProtocolVersion = 2;

    private readonly Settings _settings;
    private readonly SemaphoreSlim _startLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _idleWaiters = new();
    private AgentProcess? _process;
    private JsonRpcConnection? _connection;
    private Task<string?>? _login;
    private readonly Lock _loginGate = new();
    private int _offerVersion = HighestProtocolVersion;
    private volatile bool _ready;

    /// <summary>Initializes a new instance of the <see cref="AcpClient"/> class.</summary>
    /// <param name="settings">The process-wide configuration.</param>
    public AcpClient(Settings settings) => _settings = settings;

    /// <summary>Gets or sets the handler that receives every <c>session/update</c> notification.</summary>
    public Action<string, JsonObject>? UpdateHandler { get; set; }

    /// <summary>Gets or sets the handler that answers permission requests.</summary>
    public PermissionHandler? PermissionHandler { get; set; }

    /// <summary>Gets or sets the handler that runs when the agent process exits or the connection drops.</summary>
    public Action<string>? DisconnectedHandler { get; set; }

    /// <summary>Gets the protocol version that the agent selected, or 0 before the first connection.</summary>
    public int ProtocolVersion { get; private set; }

    /// <summary>Gets the result of the last successful <c>initialize</c> request.</summary>
    public JsonObject? InitializeResult { get; private set; }

    /// <summary>Gets a value indicating whether the agent process is running and initialized.</summary>
    public bool IsConnected => _ready && _connection is { } connection && !connection.Closed.IsCancellationRequested && _process is { HasExited: false };

    /// <summary>Gets the full path of the running agent executable, or <see langword="null"/> if the agent isn't running.</summary>
    public string? AgentPath => _process?.ResolvedPath;

    /// <summary>Gets the name and version that the agent reports about itself.</summary>
    public string AgentDescription
    {
        get
        {
            JsonObject? info = InitializeResult.Obj("agentInfo") ?? InitializeResult.Obj("info");
            string name = info.Str("title") ?? info.Str("name") ?? "unknown agent";
            string? version = info.Str("version");
            return version is null ? name : $"{name} {version}";
        }
    }

    /// <summary>Starts the agent process and negotiates the protocol, unless a connection is already open.</summary>
    /// <param name="cancellationToken">A token that abandons the start.</param>
    /// <returns>A task that completes when the agent is ready for session requests.</returns>
    /// <exception cref="FileNotFoundException">The agent executable isn't found.</exception>
    /// <exception cref="TimeoutException">The agent doesn't answer <c>initialize</c> in time.</exception>
    public async Task EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (IsConnected)
        {
            return;
        }

        await _startLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsConnected)
            {
                return;
            }

            await ShutdownAsync().ConfigureAwait(false);
            try
            {
                await StartAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException ex) when (_offerVersion > 1)
            {
                // An agent that only knows version 1 can reject a newer version outright. Offer version 1 to a
                // fresh process, because version 1 agents don't accept a second initialize on the same connection.
                Log.Info($"The agent rejected protocol version {_offerVersion} ({ex.Message}). Retrying with version 1.");
                _offerVersion = 1;
                await ShutdownAsync().ConfigureAwait(false);
                await StartAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // A start that fails halfway, for example on a timeout or a rejected sign-in, must not leave the
            // agent process running until the server exits.
            await ShutdownAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _startLock.Release();
        }
    }

    /// <summary>Creates a session rooted at a working directory, signing in first if the agent requires it.</summary>
    /// <param name="workingDirectory">The absolute path of the directory that the agent works in.</param>
    /// <param name="instructions">Text to append to the agent's system instructions, if the agent accepts it.</param>
    /// <param name="additionalDirectories">More directories that the session can reach. Ignored by an agent that doesn't take them.</param>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>The result of <c>session/new</c>, which contains <c>sessionId</c>.</returns>
    /// <exception cref="AuthenticationRequiredException">The agent needs an interactive sign-in that hasn't finished.</exception>
    public async Task<JsonObject> NewSessionAsync(string workingDirectory, string? instructions, IReadOnlyList<string> additionalDirectories, CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendNewSessionAsync(workingDirectory, instructions, additionalDirectories, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException ex) when (IsAuthenticationError(ex))
        {
            await LoginAsync(_settings.LoginWait, cancellationToken).ConfigureAwait(false);
            return await SendNewSessionAsync(workingDirectory, instructions, additionalDirectories, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Creates a session without ever starting a sign-in, to learn what the agent offers.</summary>
    /// <param name="workingDirectory">The absolute path of the directory of the session.</param>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>The result of <c>session/new</c>.</returns>
    /// <exception cref="JsonRpcException">The agent rejects the request, for example because nobody is signed in.</exception>
    public async Task<JsonObject> ProbeSessionAsync(string workingDirectory, CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        return await SendNewSessionAsync(workingDirectory, null, [], cancellationToken).ConfigureAwait(false);
    }

    private JsonObject? AgentCapabilities => InitializeResult.Obj("agentCapabilities") ?? InitializeResult.Obj("capabilities");

    private bool HasSessionCapability(string name) =>
        AgentCapabilities is { } capabilities && (capabilities.Obj("sessionCapabilities") ?? capabilities.Obj("session"))?[name] is JsonObject;

    private bool HasPromptCapability(string name) =>
        AgentCapabilities is { } capabilities && (capabilities.Obj("promptCapabilities") ?? capabilities.Obj("prompt"))?[name] is JsonValue value
        && value.TryGetValue(out bool supported) && supported;

    /// <summary>Gets a value indicating whether the agent can resume a session that an earlier agent process created.</summary>
    /// <remarks>
    /// The server uses <c>session/resume</c> only. Antigravity also offers <c>session/load</c>, which replays the
    /// whole conversation and answers as if it succeeded for a session that doesn't exist.
    /// </remarks>
    public bool CanResumeSessions => HasSessionCapability("resume");

    /// <summary>Gets a value indicating whether the agent can branch a new session from an existing one.</summary>
    public bool CanForkSessions => HasSessionCapability("fork");

    /// <summary>Gets a value indicating whether the agent can release a session that the client no longer uses.</summary>
    public bool CanCloseSessions => HasSessionCapability("close");

    /// <summary>Gets a value indicating whether a session can reach directories besides its working directory.</summary>
    public bool AcceptsAdditionalDirectories => HasSessionCapability("additionalDirectories");

    /// <summary>Gets a value indicating whether a prompt can carry images.</summary>
    public bool AcceptsImages => HasPromptCapability("image");

    /// <summary>Gets a value indicating whether a prompt can carry the content of files.</summary>
    public bool AcceptsEmbeddedContext => HasPromptCapability("embeddedContext");

    /// <summary>Resumes a session that an earlier agent process created, signing in first if the agent requires it.</summary>
    /// <param name="sessionId">The session to resume.</param>
    /// <param name="workingDirectory">The working directory of the session.</param>
    /// <param name="additionalDirectories">More directories that the session can reach.</param>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>The result of <c>session/resume</c>, with the same members as the result of <c>session/new</c>.</returns>
    /// <exception cref="NotSupportedException">The agent can't resume sessions.</exception>
    /// <exception cref="JsonRpcException">The agent doesn't know the session.</exception>
    public Task<JsonObject> ResumeSessionAsync(string sessionId, string workingDirectory, IReadOnlyList<string> additionalDirectories, CancellationToken cancellationToken) =>
        SendSessionRequestAsync("session/resume", () => CanResumeSessions, sessionId, workingDirectory, additionalDirectories, cancellationToken);

    /// <summary>Branches a new session from an existing one. The new session keeps the conversation so far.</summary>
    /// <param name="sessionId">The session to branch from.</param>
    /// <param name="workingDirectory">The working directory of the session.</param>
    /// <param name="additionalDirectories">More directories that the session can reach.</param>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>The result of <c>session/fork</c>, with the <c>sessionId</c> of the new session.</returns>
    /// <exception cref="NotSupportedException">The agent can't fork sessions.</exception>
    public async Task<JsonObject> ForkSessionAsync(string sessionId, string workingDirectory, IReadOnlyList<string> additionalDirectories, CancellationToken cancellationToken)
    {
        JsonObject forked = await SendSessionRequestAsync("session/fork", () => CanForkSessions, sessionId, workingDirectory, additionalDirectories, cancellationToken).ConfigureAwait(false);
        return forked.Str("sessionId") is { } id && id != sessionId
            ? forked
            : throw new InvalidDataException("The agent answered 'session/fork' without a new sessionId.");
    }

    private async Task<JsonObject> SendSessionRequestAsync(string method, Func<bool> supported, string sessionId, string workingDirectory, IReadOnlyList<string> additionalDirectories, CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        if (!supported())
        {
            throw new NotSupportedException($"The agent doesn't offer '{method}'.");
        }

        try
        {
            return await SendAsync().ConfigureAwait(false);
        }
        catch (JsonRpcException ex) when (IsAuthenticationError(ex))
        {
            await LoginAsync(_settings.LoginWait, cancellationToken).ConfigureAwait(false);
            return await SendAsync().ConfigureAwait(false);
        }

        async Task<JsonObject> SendAsync()
        {
            JsonRpcConnection connection = _connection ?? throw new IOException("The agent isn't running.");
            var parameters = new JsonObject { ["sessionId"] = sessionId, ["cwd"] = workingDirectory, ["mcpServers"] = new JsonArray() };
            AddDirectories(parameters, additionalDirectories);
            JsonObject session = await connection.RequestAsync(method, parameters, cancellationToken).ConfigureAwait(false) as JsonObject ?? [];
            session["sessionId"] ??= sessionId;
            return session;
        }
    }

    private void AddDirectories(JsonObject parameters, IReadOnlyList<string> additionalDirectories)
    {
        if (additionalDirectories.Count > 0 && AcceptsAdditionalDirectories)
        {
            var list = new JsonArray();
            foreach (string directory in additionalDirectories)
            {
                list.Add((JsonNode)directory);
            }

            parameters["additionalDirectories"] = list;
        }
    }

    /// <summary>Asks the agent to release a session. The session stays resumable.</summary>
    /// <param name="sessionId">The session to close.</param>
    /// <returns><see langword="true"/> if the agent closed the session.</returns>
    public async Task<bool> CloseSessionAsync(string sessionId)
    {
        if (!CanCloseSessions || _connection is not { } connection)
        {
            return false;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await connection.RequestAsync("session/close", new JsonObject { ["sessionId"] = sessionId }, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is JsonRpcException or IOException or OperationCanceledException or ObjectDisposedException)
        {
            Log.Info($"The agent didn't close session {sessionId}: {ex.Message}");
            return false;
        }
    }

    /// <summary>Signs the user out of the agent.</summary>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>A task that completes when the agent has dropped its credentials.</returns>
    public async Task LogoutAsync(CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        JsonRpcConnection connection = _connection ?? throw new IOException("The agent isn't running.");
        await connection.RequestAsync(ProtocolVersion >= 2 ? "auth/logout" : "logout", new JsonObject(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the settings file that makes the agent ask before every edit and command, or
    /// <see langword="null"/> if the agent runs with its own settings.
    /// </summary>
    public string? EnforcementSettingsPath { get; private set; }

    /// <summary>Gets a value indicating whether the agent accepts instructions appended to its system prompt.</summary>
    /// <remarks>Antigravity advertises this extension under <c>_meta.antigravity</c> in its capabilities.</remarks>
    public bool AcceptsInstructions =>
        InitializeResult.Obj("agentCapabilities").Obj("_meta").Obj("antigravity").Obj("systemPrompt")?["append"] is JsonValue value
        && value.TryGetValue(out bool supported) && supported;

    /// <summary>Sets the reasoning effort of a session through the agent's thinking-level option.</summary>
    /// <param name="sessionId">The session to configure.</param>
    /// <param name="sessionInfo">The result of <c>session/new</c> for the session.</param>
    /// <param name="level">A level identifier or display name, such as <c>low</c> or <c>high</c>.</param>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>The selected value, or <see langword="null"/> if the agent has no such option or level.</returns>
    public async Task<string?> SelectThinkingAsync(string sessionId, JsonObject sessionInfo, string level, CancellationToken cancellationToken)
    {
        JsonRpcConnection connection = _connection ?? throw new IOException("The agent isn't running.");
        if (FindThinkingOption(sessionInfo) is not { } option)
        {
            return null;
        }

        string? value = Match(FlattenOptions(option.Arr("options")), level);
        string? configId = option.Str("configId") ?? option.Str("id");
        if (value is null || configId is null)
        {
            return null;
        }

        var parameters = new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value };
        if (ProtocolVersion >= 2)
        {
            parameters["type"] = "id";
        }

        await connection.RequestAsync("session/set_config_option", parameters, cancellationToken).ConfigureAwait(false);
        return value;
    }

    /// <summary>Lists the thinking levels that a session offers.</summary>
    /// <param name="sessionInfo">The result of <c>session/new</c> for the session.</param>
    /// <returns>The level identifiers. The list is empty if the agent has no thinking-level option.</returns>
    public static List<string> DescribeThinkingLevels(JsonObject sessionInfo) =>
        FindThinkingOption(sessionInfo) is { } option
            ? [.. FlattenOptions(option.Arr("options")).Where(o => o.Id is not null).Select(o => o.Id!)]
            : [];

    /// <summary>Sends a prompt turn and waits for the agent to finish it.</summary>
    /// <param name="sessionId">The session that receives the prompt.</param>
    /// <param name="text">The prompt text.</param>
    /// <param name="cancellationToken">A token that abandons the wait. It doesn't cancel the turn on the agent.</param>
    /// <returns>
    /// An object with the <c>stopReason</c> of the turn and, when the agent reports them, the <c>error</c> that ended it
    /// and the token <c>usage</c>.
    /// </returns>
    public Task<JsonObject> PromptAsync(string sessionId, string text, CancellationToken cancellationToken) =>
        PromptAsync(sessionId, new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }), cancellationToken);

    /// <summary>Sends a prompt turn made of content blocks and waits for the agent to finish it.</summary>
    /// <param name="sessionId">The session that receives the prompt.</param>
    /// <param name="blocks">The ACP content blocks of the prompt: text, images, and resources.</param>
    /// <param name="cancellationToken">A token that abandons the wait. It doesn't cancel the turn on the agent.</param>
    /// <returns>The outcome of the turn.</returns>
    public async Task<JsonObject> PromptAsync(string sessionId, JsonArray blocks, CancellationToken cancellationToken)
    {
        JsonRpcConnection connection = _connection ?? throw new IOException("The agent isn't running.");
        var idle = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _idleWaiters[sessionId] = idle;

        try
        {
            var parameters = new JsonObject { ["sessionId"] = sessionId, ["prompt"] = blocks };

            JsonNode? result = await connection.RequestAsync("session/prompt", parameters, cancellationToken).ConfigureAwait(false);
            if (result.Str("stopReason") is { } stopReason)
            {
                // Version 1 reports the end of the turn in the response.
                var outcome = new JsonObject { ["stopReason"] = stopReason };
                if (result.Obj("usage") is { } usage)
                {
                    outcome["usage"] = usage.DeepClone();
                }

                return outcome;
            }

            // Version 2 acknowledges the prompt and reports the end of the turn with an idle state update.
            using (cancellationToken.Register(() => idle.TrySetCanceled(cancellationToken)))
            using (connection.Closed.Register(() => idle.TrySetException(new IOException("The agent connection closed during the turn."))))
            {
                return await idle.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            _idleWaiters.TryRemove(new KeyValuePair<string, TaskCompletionSource<JsonObject>>(sessionId, idle));
        }
    }

    /// <summary>Asks the agent to stop the current turn of a session.</summary>
    /// <param name="sessionId">The session to cancel.</param>
    /// <returns>A task that completes when the notification is written.</returns>
    public async Task CancelAsync(string sessionId)
    {
        if (_connection is not { } connection)
        {
            return;
        }

        try
        {
            await connection.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    /// <summary>Selects the model of a session by matching a name against what the agent advertises.</summary>
    /// <param name="sessionId">The session to configure.</param>
    /// <param name="sessionInfo">The result of <c>session/new</c> for the session.</param>
    /// <param name="model">A model identifier or display name. The match ignores case and accepts substrings.</param>
    /// <param name="cancellationToken">A token that abandons the request.</param>
    /// <returns>The identifier of the selected model, or <see langword="null"/> if nothing matches.</returns>
    public async Task<string?> SelectModelAsync(string sessionId, JsonObject sessionInfo, string model, CancellationToken cancellationToken)
    {
        JsonRpcConnection connection = _connection ?? throw new IOException("The agent isn't running.");

        // Version 1 agents can publish a dedicated model list.
        if (sessionInfo.Obj("models").Arr("availableModels") is { } models)
        {
            string? id = Match(models.Select(m => (m.Str("modelId"), m.Str("name"))), model);
            if (id is not null)
            {
                await connection.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = sessionId, ["modelId"] = id }, cancellationToken).ConfigureAwait(false);
                return id;
            }
        }

        foreach (JsonNode? option in sessionInfo.Arr("configOptions") ?? [])
        {
            if (!string.Equals(option.Str("category"), "model", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? value = Match(FlattenOptions(option.Arr("options")), model);
            string? configId = option.Str("configId") ?? option.Str("id");
            if (value is null || configId is null)
            {
                continue;
            }

            var parameters = new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value };
            if (ProtocolVersion >= 2)
            {
                parameters["type"] = "id";
            }

            await connection.RequestAsync("session/set_config_option", parameters, cancellationToken).ConfigureAwait(false);
            return value;
        }

        return null;
    }

    /// <summary>Lists the models that a session offers, as display strings.</summary>
    /// <param name="sessionInfo">The result of <c>session/new</c> for the session.</param>
    /// <returns>One entry per model. The list is empty if the agent advertises none.</returns>
    public static List<string> DescribeModels(JsonObject sessionInfo)
    {
        var result = new List<string>();
        string? current = sessionInfo.Obj("models").Str("currentModelId");
        foreach (JsonNode? model in sessionInfo.Obj("models").Arr("availableModels") ?? [])
        {
            Add(model.Str("modelId"), model.Str("name"), current);
        }

        if (result.Count > 0)
        {
            return result;
        }

        foreach (JsonNode? option in sessionInfo.Arr("configOptions") ?? [])
        {
            if (string.Equals(option.Str("category"), "model", StringComparison.OrdinalIgnoreCase))
            {
                foreach ((string? id, string? name) in FlattenOptions(option.Arr("options")))
                {
                    Add(id, name, option.Str("currentValue"));
                }
            }
        }

        return result;

        void Add(string? id, string? name, string? currentId)
        {
            if (id is null)
            {
                return;
            }

            string label = name is null || name == id ? id : $"{id} ({name})";
            result.Add(id == currentId ? label + " [current]" : label);
        }
    }

    /// <summary>Reads the name of the user's plan from the result of a session request.</summary>
    /// <param name="sessionInfo">The result of <c>session/new</c> for the session.</param>
    /// <returns>The name, such as <c>Google AI Pro</c>, or <see langword="null"/> if the agent doesn't report one.</returns>
    public static string? DescribeTier(JsonObject sessionInfo) => sessionInfo.Obj("_meta").Obj("antigravity").Obj("tier").Str("name");

    /// <summary>Starts or resumes the agent's sign-in and waits a bounded time for it to finish.</summary>
    /// <param name="wait">The longest time to wait for the sign-in.</param>
    /// <param name="cancellationToken">A token that abandons the wait. The sign-in keeps running.</param>
    /// <returns>A task that completes when the agent accepts the credentials.</returns>
    /// <exception cref="AuthenticationRequiredException">The sign-in fails or needs more time than <paramref name="wait"/>.</exception>
    public async Task LoginAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        Task<string?> login;
        lock (_loginGate)
        {
            // A finished attempt, successful or not, never blocks a new one.
            if (_login is null || _login.IsCompleted)
            {
                _login = RunLoginAsync();
            }

            login = _login;
        }

        Task finished = await Task.WhenAny(login, Task.Delay(wait, cancellationToken)).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (finished != login)
        {
            // Antigravity opens the browser itself and doesn't tell the client a link.
            throw new AuthenticationRequiredException(
                $"Antigravity needs a Google sign-in (method '{ChooseAuthMethod()}'). A browser window should be open on this computer for the Google sign-in. " +
                "Ask the user to complete the sign-in, then call the tool again. " +
                "Alternatively, the user can run `agy acp --login` in a terminal.");
        }

        string? failure = await login.ConfigureAwait(false);
        if (failure is not null)
        {
            throw new AuthenticationRequiredException(
                $"Antigravity rejected the sign-in (method '{ChooseAuthMethod()}'): {failure}. " +
                "Ask the user to run `agy acp --login` in a terminal, then call the tool again.");
        }
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync() => await ShutdownAsync().ConfigureAwait(false);

    private static bool IsAuthenticationError(JsonRpcException ex) => IsAuthenticationError(ex.Code, ex.Message);

    /// <summary>Determines whether an error from the agent means that the user must sign in.</summary>
    /// <param name="code">The JSON-RPC error code.</param>
    /// <param name="message">The error message.</param>
    /// <returns><see langword="true"/> if the error asks for a sign-in.</returns>
    /// <remarks>
    /// ACP reports a missing sign-in with code -32000 and a message such as "Authentication required". Other
    /// failures use the same code, and words such as "author" contain "auth", so the message must name the
    /// sign-in itself. Errors of the JSON-RPC protocol, such as an unknown method, never ask for one.
    /// </remarks>
    public static bool IsAuthenticationError(int code, string message) =>
        code is not (-32700 or -32600 or -32601) && SignInMessage().IsMatch(message);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\b(authentication (is )?required|auth required|not authenticated|unauthenticated|not (signed|logged) in|(sign|log) ?in (is )?required|(please|must) (sign|log) ?in|login required|credentials? (are |is )?(missing|expired|invalid)|token (has )?expired)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex SignInMessage();

    private static IEnumerable<(string? Id, string? Name)> FlattenOptions(JsonArray? options)
    {
        foreach (JsonNode? option in options ?? [])
        {
            if (option.Arr("options") is { } group)
            {
                foreach ((string? id, string? name) in FlattenOptions(group))
                {
                    yield return (id, name);
                }
            }
            else
            {
                yield return (option.Str("value"), option.Str("name"));
            }
        }
    }

    private static string? Match(IEnumerable<(string? Id, string? Name)> candidates, string wanted)
    {
        List<(string Id, string? Name)> list = [.. candidates.Where(c => c.Id is not null).Select(c => (c.Id!, c.Name))];
        static string Normalize(string text) => new([.. text.ToLowerInvariant().Where(char.IsLetterOrDigit)]);
        string target = Normalize(wanted);
        if (target.Length == 0)
        {
            return null;
        }

        foreach ((string id, string? name) in list)
        {
            if (Normalize(id) == target || (name is not null && Normalize(name) == target))
            {
                return id;
            }
        }

        foreach ((string id, string? name) in list)
        {
            if (Normalize(id).Contains(target) || (name is not null && Normalize(name).Contains(target)))
            {
                return id;
            }
        }

        return null;
    }

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        List<string> arguments = [.. _settings.AgentArguments];
        EnforcementSettingsPath = null;
        if (_settings.AgentDataDirectory is { } dataDirectory)
        {
            EnforcementSettingsPath = AgentProcess.PrepareDataDirectory(dataDirectory);
            if (EnforcementSettingsPath is null)
            {
                // Starting the agent anyway would run the task with the user's own agent settings, where no
                // permission level can stop an edit.
                throw new IOException(
                    $"Could not prepare the agent data directory '{dataDirectory}' under ~/.gemini, so no task was started. "
                    + "Use a plain folder name that Antigravity doesn't already use, and check that its settings.json holds a JSON object and that the folder is writable. "
                    + "To run with Antigravity's own settings and without that safeguard, set GEMINI_SIDEKICK_AGY_DATA_DIR=none.");
            }

            arguments.AddRange(["--app-data-dir", dataDirectory]);
        }

        // The API key reaches the agent only through its environment, never through a request.
        Dictionary<string, string> environment = [];
        if (_settings.ApiKey is { } apiKey)
        {
            environment["GEMINI_API_KEY"] = apiKey;
        }

        AgentProcess process = AgentProcess.Start(_settings.AgentCommand, arguments, environment);
        var connection = new JsonRpcConnection(process.Output, process.Input, "acp")
        {
            NotificationHandler = OnNotification,
            RequestHandler = OnRequestAsync,
        };

        _process = process;
        _connection = connection;
        _ = Task.Run(() => MonitorAsync(process, connection));

        var info = new JsonObject { ["name"] = "gemini-sidekick", ["title"] = "Gemini Sidekick", ["version"] = Program.Version };
        var parameters = new JsonObject
        {
            ["protocolVersion"] = _offerVersion,

            // Version 1 reads clientCapabilities and clientInfo. Version 2 reads capabilities and info.
            // Agents ignore the members they don't know. The client declares no file system or terminal
            // capability, so the agent uses its own tools and asks for permission through the protocol.
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false,
            },
            ["clientInfo"] = info,
        };

        if (_offerVersion >= 2)
        {
            parameters["capabilities"] = new JsonObject();
            parameters["info"] = info.DeepClone();
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_settings.StartTimeout);
        JsonNode? result;
        try
        {
            result = await connection.RequestAsync("initialize", parameters, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The agent didn't answer 'initialize' within {_settings.StartTimeout.TotalSeconds:0} seconds. {DescribeStderr(process)}");
        }
        catch (IOException)
        {
            throw new IOException($"The agent process exited during startup. Check that '{process.ResolvedPath} {string.Join(' ', arguments)}' works in a terminal. {DescribeStderr(process)}");
        }

        InitializeResult = result as JsonObject ?? [];
        ProtocolVersion = (int)(InitializeResult.Num("protocolVersion") ?? 1);
        if (ProtocolVersion is < 1 or > HighestProtocolVersion)
        {
            throw new NotSupportedException($"The agent selected ACP protocol version {ProtocolVersion}, which this client doesn't support.");
        }

        Log.Info($"Connected to {AgentDescription} with ACP protocol version {ProtocolVersion}.");
        if (_settings.SignsInAtStart)
        {
            await SignInWithoutBrowserAsync(connection, cancellationToken).ConfigureAwait(false);
        }

        _ready = true;
    }

    /// <summary>Signs in with a method that needs no browser, such as an API key, before the first session.</summary>
    /// <remarks>
    /// Without this step, the agent would use the Google sign-in that it keeps for the user, and the
    /// configured method would never apply.
    /// </remarks>
    private async Task SignInWithoutBrowserAsync(JsonRpcConnection connection, CancellationToken cancellationToken)
    {
        string method = _settings.AuthMethod;
        List<string> offered = [.. (InitializeResult.Arr("authMethods") ?? []).Select(m => m.Str("methodId") ?? m.Str("id")).OfType<string>()];
        if (!offered.Contains(method))
        {
            throw new AuthenticationRequiredException(
                $"GEMINI_SIDEKICK_AUTH_METHOD is '{method}', but the agent doesn't offer that sign-in method. Methods offered: {(offered.Count == 0 ? "none" : string.Join(", ", offered))}.");
        }

        try
        {
            Log.Info($"Signing in to the agent with method '{method}'.");
            await connection.RequestAsync(ProtocolVersion >= 2 ? "auth/login" : "authenticate", new JsonObject { ["methodId"] = method }, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException ex)
        {
            string hint = method == "gemini-api-key"
                ? "Set GEMINI_SIDEKICK_API_KEY to a key from Google AI Studio, or unset GEMINI_SIDEKICK_AUTH_METHOD to use the Google sign-in."
                : "Set GOOGLE_CLOUD_PROJECT and GOOGLE_CLOUD_LOCATION, and sign in with `gcloud auth application-default login`, or unset GEMINI_SIDEKICK_AUTH_METHOD to use the Google sign-in.";
            throw new AuthenticationRequiredException($"Antigravity rejected the sign-in with method '{method}': {Redact(ex.Message)} {hint}");
        }
    }

    private static string Redact(string text) => Secrets.Redact(text);

    private static string DescribeStderr(AgentProcess process)
    {
        string[] lines = process.Stderr.Snapshot();
        return lines.Length == 0 ? "The agent wrote nothing to standard error." : "Last lines of the agent's standard error:\n" + Redact(string.Join('\n', lines.TakeLast(10)));
    }

    private async Task MonitorAsync(AgentProcess process, JsonRpcConnection connection)
    {
        await connection.RunAsync().ConfigureAwait(false);
        if (ReferenceEquals(_connection, connection))
        {
            Log.Warn("The agent connection closed.");
            DisconnectedHandler?.Invoke($"The agent process exited. {DescribeStderr(process)}");
        }
    }

    private async Task ShutdownAsync()
    {
        JsonRpcConnection? connection = _connection;
        AgentProcess? process = _process;
        _ready = false;
        _connection = null;
        _process = null;
        _login = null;

        // What the agent said about itself belongs to the process that just ended.
        InitializeResult = null;
        ProtocolVersion = 0;

        connection?.Close();
        if (process is not null)
        {
            await process.StopAsync().ConfigureAwait(false);
            process.Dispose();
        }
    }

    private static JsonNode? FindThinkingOption(JsonObject sessionInfo) =>
        (sessionInfo.Arr("configOptions") ?? []).FirstOrDefault(option =>
            option.Str("category") is "thought_level" or "thinking" or "reasoning"
            || (option.Str("configId") ?? option.Str("id")) is "thought_level" or "thinking_level" or "reasoning_effort");

    private async Task<JsonObject> SendNewSessionAsync(string workingDirectory, string? instructions, IReadOnlyList<string> additionalDirectories, CancellationToken cancellationToken)
    {
        JsonRpcConnection connection = _connection ?? throw new IOException("The agent isn't running.");
        var parameters = new JsonObject { ["cwd"] = workingDirectory, ["mcpServers"] = new JsonArray() };
        AddDirectories(parameters, additionalDirectories);
        if (instructions is not null && AcceptsInstructions)
        {
            parameters["_meta"] = new JsonObject
            {
                ["antigravity"] = new JsonObject { ["systemPrompt"] = new JsonObject { ["append"] = instructions } },
            };
        }

        JsonNode? result = await connection.RequestAsync("session/new", parameters, cancellationToken).ConfigureAwait(false);
        if (result is not JsonObject session || session.Str("sessionId") is null)
        {
            throw new InvalidDataException("The agent answered 'session/new' without a sessionId.");
        }

        return session;
    }

    private string ChooseAuthMethod()
    {
        List<string> offered = [];
        foreach (JsonNode? method in InitializeResult.Arr("authMethods") ?? [])
        {
            if ((method.Str("methodId") ?? method.Str("id")) is { } id)
            {
                offered.Add(id);
            }
        }

        // An agent that lists no methods still gets the configured one, because some builds only
        // describe their methods in the documentation.
        return offered.Count == 0 || offered.Contains(_settings.AuthMethod) ? _settings.AuthMethod : offered[0];
    }

    private async Task<string?> RunLoginAsync()
    {
        JsonRpcConnection? connection = _connection;
        if (connection is null)
        {
            return "the agent isn't running";
        }

        string method = ProtocolVersion >= 2 ? "auth/login" : "authenticate";
        try
        {
            Log.Info($"Signing in to the agent with method '{ChooseAuthMethod()}'.");
            await connection.RequestAsync(method, new JsonObject { ["methodId"] = ChooseAuthMethod() }, connection.Closed).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is JsonRpcException or IOException or OperationCanceledException)
        {
            return Redact(ex.Message);
        }
    }

    private void OnNotification(string method, JsonNode? parameters)
    {
        if (method != "session/update" || parameters.Str("sessionId") is not { } sessionId || parameters.Obj("update") is not { } update)
        {
            return;
        }

        UpdateHandler?.Invoke(sessionId, update);

        if (update.Str("sessionUpdate") == "state_update" && update.Str("state") == "idle" && _idleWaiters.TryGetValue(sessionId, out TaskCompletionSource<JsonObject>? waiter))
        {
            var outcome = new JsonObject { ["stopReason"] = update.Str("stopReason") ?? "end_turn" };
            if (update["error"] is { } error)
            {
                outcome["error"] = error.DeepClone();
            }

            if (update.Obj("usage") is { } usage)
            {
                outcome["usage"] = usage.DeepClone();
            }

            waiter.TrySetResult(outcome);
        }
    }

    private async Task<JsonNode?> OnRequestAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        if (method == "session/request_permission" && parameters is JsonObject request && request.Str("sessionId") is { } sessionId)
        {
            // The answer can take a while when the server asks the user.
            string? optionId = PermissionHandler is { } handler ? await handler(sessionId, request).ConfigureAwait(false) : null;
            JsonObject outcome = optionId is null
                ? new JsonObject { ["outcome"] = "cancelled" }
                : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId };
            return new JsonObject { ["outcome"] = outcome };
        }

        // The client advertises no file system, terminal, or elicitation capability, so any other request is unexpected.
        throw new JsonRpcException(JsonRpcException.MethodNotFound, $"Method not found: {method}");
    }
}
