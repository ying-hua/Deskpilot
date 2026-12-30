namespace DeskPilot.Agent.Tests;

// JSON-RPC peer over real UTF-8 lines, not calls into the server's request/consent handlers.
internal sealed class Client(StreamWriter input, StreamReader output)
{
    internal const string Current = "2025-11-25", Legacy = "2025-06-18";
    internal static readonly object Form = new { elicitation = new { form = new { } } };
    internal static readonly object Yes = new { action = "accept", content = new { allow = true } };
    private int sequence;
    private string protocol = Current;

    internal Task Raw(string text) => input.WriteLineAsync(text);
    internal Task Write(object value) => Raw(JsonSerializer.Serialize(value));
    internal async Task<int> Request(string method, object parameters)
    {
        var id = ++sequence;
        await Write(new { jsonrpc = "2.0", id, method, @params = parameters });
        return id;
    }

    internal async Task<JsonElement> Read()
    {
        while (true)
        {
            var line = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) ??
                throw new InvalidOperationException("Unexpected EOF from MCP server.");
            var message = JsonSerializer.Deserialize<JsonElement>(line);
            Require(message.GetProperty("jsonrpc").ValueEquals("2.0"), "Invalid JSON-RPC version.");
            if (!message.TryGetProperty("method", out var method) || !method.ValueEquals("notifications/cancelled"))
                return message;
        }
    }

    internal async Task<JsonElement> Response(int id, bool error = false)
    {
        var message = await Read();
        Require(message.TryGetProperty("id", out var current) && current.ValueKind == JsonValueKind.Number && current.GetInt32() == id,
            "Unexpected request, replay or mismatched response id.");
        if (!message.TryGetProperty(error ? "error" : "result", out var result))
            throw new InvalidOperationException($"Unexpected JSON-RPC response for request {id}.");
        return result;
    }

    internal async Task Initialize(string version = Current, object? capabilities = null, bool ready = true)
    {
        protocol = version;
        var response = await Response(await Request("initialize", new
        {
            protocolVersion = version,
            capabilities = capabilities ?? Form,
            clientInfo = new { name = "fixture", version = "1" }
        }));
        Require(response.GetProperty("serverInfo").GetProperty("name").ValueEquals("deskpilot") &&
            response.GetProperty("capabilities").TryGetProperty("tools", out _), "Not a DeskPilot MCP server.");
        if (version is Current or Legacy)
            Require(response.GetProperty("protocolVersion").ValueEquals(version), "Protocol negotiation failed.");
        if (ready)
            await Ready();
    }

    internal Task Ready() => Write(new { jsonrpc = "2.0", method = "notifications/initialized" });
    internal Task Cancel(int requestId) => Write(new
    {
        jsonrpc = "2.0", method = "notifications/cancelled", @params = new { requestId, reason = "synthetic-private-reason" }
    });
    internal async Task Ping() => await Response(await Request("ping", new { }));

    internal async Task Discovery()
    {
        var list = await Response(await Request("tools/list", new { }));
        var tools = list.GetProperty("tools");
        Require(tools.GetArrayLength() == 1 && tools[0].GetProperty("name").ValueEquals("deskpilot"), "Unexpected tool list.");
        var schema = tools[0].GetProperty("inputSchema");
        var properties = schema.GetProperty("properties");
        var enumerated = properties.GetProperty("command").GetProperty("enum").EnumerateArray().Select(v => v.GetString());
        var cli = JsonSerializer.SerializeToElement(Command.Help, Program.Json).GetProperty("commands");
        Require(enumerated.Order().SequenceEqual(cli.EnumerateObject().Select(p => p.Name).Order()) &&
            !schema.GetProperty("additionalProperties").GetBoolean() &&
            !properties.GetProperty("input").GetProperty("additionalProperties").GetBoolean() &&
            schema.GetProperty("required").GetArrayLength() == 2, "Unsafe or incomplete command schema.");
        var verbs = properties.GetProperty("input").GetProperty("properties").GetProperty("steps").GetProperty("items")
            .GetProperty("properties").GetProperty("do").GetProperty("enum").EnumerateArray().Select(v => v.GetString()!).ToArray();
        Require(verbs.Contains("type") && !verbs.Intersect(Command.Paused).Any(), "A disabled command is offered as a step.");
        await Ping();
    }

    internal Task<int> Start(string command, object? fields = null, string task = "demo") =>
        Arguments(fields == null ? new { command, task } : new { command, task, input = fields });
    internal Task<int> Arguments(object arguments) => Request("tools/call", new { name = "deskpilot", arguments });

    internal async Task<JsonElement> Result(int id, string? reason = null, byte[]? png = null)
    {
        var rpc = await Response(id);
        var value = rpc.GetProperty("structuredContent");
        var data = rpc.GetProperty("content");
        Require(rpc.GetProperty("isError").GetBoolean() == (reason != null) &&
            value.GetProperty("ok").GetBoolean() == (reason == null),
            $"Unexpected tool outcome for request {id}: {(value.TryGetProperty("reason", out var why) ? why.GetString() : "success")}.");
        if (reason != null)
            Require(value.GetProperty("reason").ValueEquals(reason), $"Expected {reason}, got {value.GetProperty("reason")}.");
        Require(data.GetArrayLength() == (png == null ? 1 : 2) &&
            JsonElement.DeepEquals(value, JsonSerializer.Deserialize<JsonElement>(data[0].GetProperty("text").GetString()!)),
            "Structured and text content differ.");
        if (png != null)
            Require(data[1].GetProperty("type").ValueEquals("image") && data[1].GetProperty("mimeType").ValueEquals("image/png") &&
                data[1].GetProperty("data").GetBytesFromBase64().SequenceEqual(png) &&
                !value.GetProperty("screenshot").TryGetProperty("path", out _), "PNG was not safely handed off.");
        Require(!value.TryGetProperty("ticket", out _) && !value.TryGetProperty("grant", out _) &&
            !value.TryGetProperty("observation", out _) && !value.TryGetProperty("allow", out _) &&
            !rpc.GetRawText().Contains("private-provider-error", StringComparison.Ordinal), "Leaked internal data.");
        return value;
    }

    internal async Task<JsonElement> Call(string command, object? fields = null, string task = "demo",
        string? reason = null, byte[]? png = null) => await Result(await Start(command, fields, task), reason, png);

    internal async Task<string> Prompt(bool control = true, bool launch = false)
    {
        var message = await Read();
        Require(message.TryGetProperty("method", out var method) && method.ValueEquals("elicitation/create"),
            "Expected a native elicitation request.");
        var parameters = message.GetProperty("params");
        var text = parameters.GetProperty("message").GetString()!;
        var schema = parameters.GetProperty("requestedSchema");
        var properties = schema.GetProperty("properties");
        var allow = properties.GetProperty("allow");
        Require((protocol == Legacy ? !parameters.TryGetProperty("mode", out _) : parameters.GetProperty("mode").ValueEquals("form")) &&
            schema.GetProperty("type").ValueEquals("object") && properties.GetPropertyCount() == 1 &&
            allow.GetProperty("type").ValueEquals("boolean") && !allow.GetProperty("default").GetBoolean() &&
            schema.GetProperty("required")[0].ValueEquals("allow"), "Not a default-deny form for this protocol.");
        Require(!text.Contains("private") && !text.Contains('\\') && !text.Contains("demo") &&
            (launch ? text.Contains(TestDesktop.App) && text.Contains("一次") && text.Contains("不授予")
                : text.Contains("Fixture.exe") && text.Contains("5483") && text.Contains("3104") && text.Contains("5 分钟") &&
                    (control ? text.Contains("蓝色") && text.Contains("Esc") && text.Contains("键鼠") : text.Contains("只读"))),
            "The form leaked data or did not identify the verified target and scope.");
        return message.GetProperty("id").GetString()!;
    }

    internal Task Answer(string id, object answer) => Write(new { jsonrpc = "2.0", id, result = answer });
    internal async Task<JsonElement> Authorize(bool control = true, string task = "demo")
    {
        var windows = await Call("windows", task: task);
        var list = windows.GetProperty("windows");
        Require(list.GetArrayLength() == 1 && !list[0].TryGetProperty("title", out _), "Unapproved window content leaked.");
        var call = await Start("authorize", new { window = list[0].GetProperty("id"), access = control ? "control" : "read", then = "none" }, task);
        await Answer(await Prompt(control), Yes);
        return await Result(call);
    }
}
