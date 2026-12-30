using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeskPilot.Windowing;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DeskPilot.Agent;

internal sealed class FormConsent(McpServer server) : IAgentConsent
{
    internal const string UnsupportedMessage = "客户端不支持对话确认。需要受信任的交互式 MCP 客户端，并协商 2025-06-18 或 2025-11-25 表单能力。";
    internal static Refusal Unsupported() => new("unavailable", UnsupportedMessage, "form_required");

    public Task<bool> ConfirmWindowAsync(WindowInfo window, bool control, CancellationToken token)
    {
        var app = window.App;
        if (app.Length > 128 || !app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            app.Any(c => !char.IsLetterOrDigit(c) && c is not ('.' or '-' or '_' or ' ' or '(' or ')')))
            throw Refusal.Protected(Protection.WindowPolicy);

        var scope = control
            ? "控制：读取控件、单窗截图、本机文字识别、还原、激活及键鼠操作。控制时屏幕显示蓝色边框，按 Esc 断开控制。"
            : "只读：读取控件、单窗截图和本机文字识别；不允许控制窗口或键鼠。";
        return AskAsync($"Agent 自行提出使用 DeskPilot，请求仅授权一个窗口，最长 5 分钟。\n程序：{app}　PID：{window.Pid}　窗口编号 (HWND)：{window.Id}\n" +
            $"{scope}\n仅在你同意这次操作且已核对目标时同意。请勿授权敏感界面。", token);
    }

    public Task<bool> ConfirmLaunchAsync(string appId, CancellationToken token)
    {
        if (!DeskPilotTool.IsAppId(appId))
            throw Refusal.SelectionUnavailable();
        return AskAsync($"Agent 自行提出用 DeskPilot 无参数启动已核实的 Windows 应用一次：{appId}。\n不授予读屏或键鼠控制权限。仅在你同意启动时同意。", token);
    }

    private async Task<bool> AskAsync(string message, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (server.ClientCapabilities?.Elicitation?.Form is null ||
            server.NegotiatedProtocolVersion is not ("2025-06-18" or "2025-11-25"))
            throw Unsupported();

        var form = new ElicitRequestParams
        {
            Message = message,
            Mode = "form",
            RequestedSchema = new()
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    ["allow"] = new ElicitRequestParams.BooleanSchema { Title = "我同意上述请求", Default = false }
                },
                Required = ["allow"]
            }
        };
        var parameters = JsonSerializer.SerializeToNode(form, McpJsonUtilities.DefaultOptions)!.AsObject();
        if (server.NegotiatedProtocolVersion == "2025-06-18")
            parameters.Remove("mode");

        // Use a fresh opaque RPC id and inspect the exact response, without coercion or schema defaults.
        var request = new JsonRpcRequest
        {
            Id = new RequestId(RandomNumberGenerator.GetHexString(32)),
            Method = RequestMethods.ElicitationCreate,
            Params = parameters
        };
        try
        {
            var reply = await server.SendRequestAsync(request, token);
            token.ThrowIfCancellationRequested();
            if (reply.Result is not JsonObject result || result.Any(p => p.Key is not ("action" or "content" or "_meta")) ||
                result["action"] is not JsonValue action || !action.TryGetValue<string>(out var name))
                return false;
            if (name == "cancel")
                throw new Refusal("interrupted", "The confirmation was cancelled. Stop.", "elicitation_cancelled");
            return name == "accept" && result["content"] is JsonObject { Count: 1 } content &&
                content["allow"]?.GetValueKind() == JsonValueKind.True;
        }
        catch (McpProtocolException ex) when (ex.ErrorCode == McpErrorCode.MethodNotFound)
        {
            throw Unsupported();
        }
        catch (Exception ex) when (ex is McpException or InvalidOperationException or JsonException or IOException)
        {
            token.ThrowIfCancellationRequested();
            throw new Refusal("unavailable", "The client could not confirm permission. Stop.", "elicitation_failed");
        }
    }
}
