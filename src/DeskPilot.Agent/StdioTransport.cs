using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace DeskPilot.Agent;

// Bound each UTF-8 frame before SDK deserialization, including replies to server-initiated requests.
internal sealed class StdioTransport(Stream input, Stream output, CancellationTokenSource lifetime,
    Func<string, Task> cancelTask) : ITransport
{
    private enum Phase { New, Negotiating, AwaitingNotification, Ready }
    private const int MaxLine = 64 * 1024;
    private readonly Channel<JsonRpcMessage> inbox = Channel.CreateBounded<JsonRpcMessage>(8);
    private readonly SemaphoreSlim writer = new(1);
    private readonly Lock gate = new();
    private readonly HashSet<RequestId> pending = [];
    private Phase phase;
    private RequestId initializeId;
    private Call? active;

    internal sealed class Call(RequestId id)
    {
        internal RequestId Id { get; } = id;
        internal CancellationTokenSource Stop { get; } = new();
        internal string? TaskName { get; set; }
        internal RequestId? Form { get; set; }
    }

    public string? SessionId => null;
    public ChannelReader<JsonRpcMessage> MessageReader => inbox.Reader;
    internal bool SupportsForms { get; private set; }

    internal Call Current(RequestId id)
    {
        lock (gate)
            return active is { } call && call.Id == id ? call : throw Refusal.Request();
    }

    internal async Task ReadAsync()
    {
        var token = lifetime.Token;
        var buffer = new byte[MaxLine + 1];
        int used = 0;
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(used), token).AsTask().WaitAsync(token);
                if (read == 0)
                    return;
                var end = used + read;
                var start = 0;
                for (var i = used; i < end; i++)
                {
                    if (buffer[i] != '\n')
                        continue;
                    var message = Decode(buffer.AsMemory(start, i - start));
                    await ReceiveAsync(message, token);
                    start = i + 1;
                }
                used = end - start;
                if (used > MaxLine)
                    throw new JsonException();
                if (start != 0)
                    buffer.AsSpan(start, used).CopyTo(buffer);
            }
        }
        catch (JsonException)
        {
            Task? stopping;
            lock (gate)
                stopping = active?.Stop.CancelAsync();
            if (stopping != null)
                await stopping;
            await RejectAsync(null, -32700, "Malformed or oversized MCP frame.");
        }
        finally
        {
            lifetime.Cancel();
            inbox.Writer.TryComplete();
        }
    }

    private static JsonRpcMessage Decode(ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 16, AllowDuplicateProperties = false });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("jsonrpc", out var version) ||
            version.ValueKind != JsonValueKind.String || !version.ValueEquals("2.0"))
            throw new JsonException();
        var hasId = root.TryGetProperty("id", out var id);
        if (hasId && !(id.ValueKind == JsonValueKind.String && id.GetString()!.Length <= 128 ||
            id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out _)))
            throw new JsonException();
        if (root.TryGetProperty("method", out var method))
        {
            if (method.ValueKind != JsonValueKind.String ||
                root.EnumerateObject().Any(p => p.Name is not ("jsonrpc" or "id" or "method" or "params")))
                throw new JsonException();
        }
        else if (!hasId || root.GetPropertyCount() != 3 ||
            !(root.TryGetProperty("result", out _) || root.TryGetProperty("error", out _)))
            throw new JsonException();
        return root.Deserialize<JsonRpcMessage>(McpJsonUtilities.ProtocolOptions) ?? throw new JsonException();
    }

    private async Task ReceiveAsync(JsonRpcMessage message, CancellationToken token)
    {
        if (message is JsonRpcRequest request)
        {
            var error = Admit(request);
            if (error != 0)
            {
                var detail = request.Method == "server/discover" || (error == -32600 && request.Method == "tools/call")
                    ? FormConsent.UnsupportedMessage
                    : error == -32000 ? "Another request is active." : "Invalid MCP request.";
                await RejectAsync(request.Id.Id, error, detail);
                return;
            }
        }
        else if (message is JsonRpcNotification notification)
        {
            if (notification.Method == NotificationMethods.InitializedNotification)
            {
                lock (gate)
                {
                    if (phase != Phase.AwaitingNotification)
                        throw new JsonException();
                    phase = Phase.Ready;
                }
                lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            }
            else if (notification.Method == NotificationMethods.CancelledNotification)
            {
                // Cancel synchronously on the receive path, before a racing form reply can be forwarded.
                var cancellation = notification.Params?.Deserialize<CancelledNotificationParams>(McpJsonUtilities.ProtocolOptions);
                Task? stopping = null;
                lock (gate)
                {
                    if (active is { } call && cancellation is not null &&
                        (call.Id == cancellation.RequestId || call.Form == cancellation.RequestId))
                        stopping = call.Stop.CancelAsync();
                }
                if (stopping is not null)
                    await stopping;
                return;
            }
            else
                return;
        }
        else if (message is JsonRpcMessageWithId reply)
        {
            lock (gate)
            {
                if (active?.Form != reply.Id || active.Stop.IsCancellationRequested)
                    return;
                active.Form = null;
            }
        }
        await inbox.Writer.WriteAsync(message, token);
    }

    private int Admit(JsonRpcRequest request)
    {
        lock (gate)
        {
            if (pending.Contains(request.Id))
                throw new JsonException();
            if (pending.Count >= 8)
                return -32000;
            if (request.Params is JsonObject parameters)
                parameters.Remove("_meta"); // No per-request capability overrides, task continuation or alternate input.
            switch (request.Method)
            {
                case "initialize":
                    if (phase != Phase.New || request.Params is not JsonObject init ||
                        init["capabilities"] is not JsonObject capabilities || init["clientInfo"] is not JsonObject client ||
                        client["name"]?.GetValueKind() != JsonValueKind.String || client["version"]?.GetValueKind() != JsonValueKind.String)
                        return -32600;
                    SupportsForms = init["protocolVersion"] is JsonValue version &&
                        version.TryGetValue<string>(out var value) && value is "2025-06-18" or "2025-11-25" &&
                        capabilities["elicitation"] is JsonObject modes && (modes.Count == 0 || modes["form"] is JsonObject);
                    initializeId = request.Id;
                    phase = Phase.Negotiating;
                    break;
                case "ping": break;
                case "tools/list" or "tools/call" when phase != Phase.Ready: return -32600;
                case "tools/list":
                    if (request.Params is not (null or JsonObject { Count: 0 }))
                        return -32602;
                    break;
                case "tools/call":
                    if (active != null)
                        return -32000;
                    if (request.Params is not JsonObject args || args.Count != 2 ||
                        args["name"] is not JsonValue name || !name.TryGetValue<string>(out var tool) ||
                        tool != DeskPilotTool.Name || args["arguments"] is not JsonObject)
                        return -32602;
                    active = new(request.Id);
                    break;
                default: return -32601;
            }
            pending.Add(request.Id);
            return 0;
        }
    }

    public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
    {
        var bytes = message is JsonRpcError error
            ? ErrorBytes(error.Id.Id, (int)error.Error.Code, phase == Phase.Negotiating
                ? FormConsent.UnsupportedMessage : "MCP request failed.")
            : JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.DefaultOptions);
        return WriteAsync(bytes, cancellationToken, message);
    }

    // Do not release an admission slot while an SDK response is still waiting behind a blocked pipe.
    private Call? BeginWrite(JsonRpcMessage? message)
    {
        lock (gate)
        {
            if (message is JsonRpcRequest request)
            {
                if (request.Method != RequestMethods.ElicitationCreate || active == null || active.Stop.IsCancellationRequested)
                    throw new OperationCanceledException();
                active.Form = request.Id;
            }
            else if (message is JsonRpcMessageWithId reply)
            {
                if (phase == Phase.Negotiating && reply.Id == initializeId && message is JsonRpcResponse)
                    phase = Phase.AwaitingNotification;
                if (active is { } call && call.Id == reply.Id)
                {
                    if (!call.Stop.IsCancellationRequested)
                        active = null;
                    return call;
                }
            }
            return null;
        }
    }

    private static byte[] ErrorBytes(object? id, int code, string message) =>
        JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error = new { code, message } });

    private Task RejectAsync(object? id, int code, string message) =>
        WriteAsync(ErrorBytes(id, code, message), lifetime.Token, null);

    private async Task WriteAsync(byte[] data, CancellationToken cancellationToken, JsonRpcMessage? message)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            if (data.Length > 20 * 1024 * 1024)
                throw new InvalidDataException();
            await writer.WaitAsync(timeout.Token);
            try
            {
                var completed = BeginWrite(message);
                using var stop = completed?.Stop;
                if (stop?.IsCancellationRequested == true)
                {
                    // Cancellation can race with a grant already committed by the controller.
                    if (completed?.TaskName is { } task)
                        await cancelTask(task);
                    return;
                }
                await output.WriteAsync(data, timeout.Token).AsTask().WaitAsync(timeout.Token);
                await output.WriteAsync("\n"u8.ToArray(), timeout.Token).AsTask().WaitAsync(timeout.Token);
                await output.FlushAsync(timeout.Token).WaitAsync(timeout.Token);
            }
            finally
            {
                if (message is JsonRpcResponse or JsonRpcError)
                {
                    var id = ((JsonRpcMessageWithId)message).Id;
                    lock (gate)
                    {
                        pending.Remove(id);
                        if (active?.Id == id)
                            active = null;
                    }
                }
                writer.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        {
            lifetime.Cancel();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        inbox.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
