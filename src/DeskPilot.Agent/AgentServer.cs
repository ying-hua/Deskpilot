using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DeskPilot.Agent;

internal sealed class AgentServer(string stateRoot, TimeProvider clock, Func<IDesktop> createDesktop,
    IControlIndicator? indicator = null)
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, Lease> leases = new(StringComparer.Ordinal);
    private readonly HashSet<string> stopped = new(StringComparer.Ordinal);
    private volatile Lease? executing;

    internal async Task RunAsync(Stream input, Stream output, CancellationToken shutdown)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        lifetime.CancelAfter(TimeSpan.FromSeconds(30));
        var transport = new StdioTransport(input, output, lifetime, CancelAsync);
        var options = new McpServerOptions
        {
            ServerInfo = new Implementation { Name = DeskPilotTool.Name, Version = "1.0.0" },
            Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
            Handlers = new McpServerHandlers
            {
                ListToolsHandler = (_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [DeskPilotTool.Definition] }),
                CallToolHandler = (context, token) => CallAsync(context, transport, lifetime, token)
            }
        };
        await using var server = McpServer.Create(transport, options);
        var run = server.RunAsync(lifetime.Token);
        var read = Task.Run(transport.ReadAsync);
        var expire = ExpireAsync(lifetime.Token);
        await Task.WhenAny(run, read, expire);
        await lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(run, read, expire).WaitAsync(TimeSpan.FromSeconds(3));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            // EOF and Ctrl+C both end the connection, including any outstanding elicitation.
        }
        finally
        {
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(2)))
                throw new TimeoutException();
            try
            {
                await Task.WhenAll(leases.Values.Select(lease => lease.CloseAsync()));
                leases.Clear();
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private async ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> context,
        StdioTransport transport, CancellationTokenSource lifetime, CancellationToken request)
    {
        try
        {
            var call = transport.Current(context.JsonRpcRequest.Id);
            var (task, command) = DeskPilotTool.Parse(context.Params ?? throw Refusal.Request());
            if (!transport.SupportsForms || context.Server.ClientCapabilities?.Elicitation?.Form is null ||
                context.Server.NegotiatedProtocolVersion is not ("2025-06-18" or "2025-11-25"))
                throw FormConsent.Unsupported();

            call.TaskName = task;
            var duration = command.Limit;
            using var timeout = new CancellationTokenSource(duration, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                request, lifetime.Token, timeout.Token, call.Stop.Token);
            var token = linked.Token;
            var consent = new FormConsent(context.Server);
            var work = Task.Run(() => ExecuteAsync(task, command, consent, token), token);
            try
            {
                var result = await work.WaitAsync(token);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                try
                {
                    // UI Automation can block in native code. Signal the indicator before waiting for the relay lock.
                    executing?.StopIndicator();
                    if (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(2))) != work)
                    {
                        lifetime.Cancel();
                        throw;
                    }
                    await CancelAsync(task);
                    if (work.IsFaulted)
                        await work;
                }
                catch (Refusal)
                {
                    lifetime.Cancel();
                    throw;
                }
                throw;
            }
        }
        catch (Exception ex)
        {
            return DeskPilotTool.Failure(ex);
        }
    }

    private async Task<CallToolResult> ExecuteAsync(string task, Command command, IAgentConsent consent,
        CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (stopped.Contains(task))
                throw Refusal.TaskStopped();
            if (!leases.TryGetValue(task, out var lease))
            {
                if (!Command.NoInput(command.Name))
                    throw command.Name == "launch" ? Refusal.SelectionUnavailable() : Refusal.GrantUnavailable();
                if (leases.Count + stopped.Count >= 32)
                    throw new Refusal("busy", "This connection has reached its task limit. Stop.", "task_limit");
                var directory = Path.Combine(stateRoot, RandomNumberGenerator.GetHexString(32, lowercase: true));
                lease = new Lease(directory, new TicketStore(directory, clock, indicator), createDesktop());
                leases.Add(task, lease);
            }
            try
            {
                executing = lease;
                var result = await lease.RunAsync(command, consent, token);
                token.ThrowIfCancellationRequested();
                var response = DeskPilotTool.Success(result, lease.Directory, command.Offscreen);
                if (command.Name is "launch" or "revoke" || lease.ExpiresUtc == null)
                    await RemoveAsync(task);
                else if (result["after"] is JsonObject after && after["error"] is { } error &&
                    Controller.EndsControl(error.GetValue<string>(), after["reason"]!.GetValue<string>()))
                {
                    // The action went through, but what it opened may not be read, or it closed the window. Control has ended.
                    if (error.GetValue<string>() != "closed")
                        stopped.Add(task);
                    await RemoveAsync(task);
                }
                return response;
            }
            catch (Exception ex)
            {
                var failure = Program.ToRefusal(ex);
                if (token.IsCancellationRequested || failure.Code is "denied" or "interrupted" or "protected"
                    or "input_incomplete" or "unavailable" or "internal_error" ||
                    failure.Reason is "window_identity_changed" or "frame_size")
                {
                    stopped.Add(task);
                    await RemoveAsync(task);
                }
                else if (!lease.Granted || failure.Reason is "grant_unavailable" or "window_closed")
                    await RemoveAsync(task);
                throw;
            }
        }
        finally
        {
            executing = null;
            gate.Release();
        }
    }

    private async Task CancelAsync(string task)
    {
        await gate.WaitAsync();
        try
        {
            if (leases.ContainsKey(task))
            {
                stopped.Add(task);
                await RemoveAsync(task);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ExpireAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        while (await timer.WaitForNextTickAsync(token))
        {
            await gate.WaitAsync(token);
            try
            {
                var now = clock.GetUtcNow();
                foreach (var (task, lease) in leases.ToArray())
                    if (lease.ExpiresUtc <= now)
                        await RemoveAsync(task);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private async Task RemoveAsync(string task)
    {
        if (leases.Remove(task, out var lease))
            await lease.CloseAsync();
    }

    // Neither the private state directory nor the relay key is derived from the public task name.
    private sealed class Lease(string directory, TicketStore store, IDesktop desktop)
    {
        private readonly string slot = RandomNumberGenerator.GetHexString(64, lowercase: true);
        internal string Directory { get; } = directory;
        internal bool Granted { get; private set; }
        internal DateTimeOffset? ExpiresUtc { get; private set; }
        internal void StopIndicator() => store.StopCurrentIndicator();

        internal async Task<JsonObject> RunAsync(Command command, IAgentConsent? consent, CancellationToken token)
        {
            object response;
            try
            {
                using var relay = store.OpenRelay(slot, command.Name);
                var controller = new Controller(store, desktop, relay, agentConsent: consent);
                response = await controller.Run(command, token);
                if (command.Name == "authorize")
                    Granted = true;
                if (command.Name == "revoke")
                    Granted = false;
            }
            finally
            {
                if (command.Name == "revoke" && Granted)
                {
                    Granted = false;
                    StopIndicator();
                }
            }
            var result = JsonSerializer.SerializeToNode(response, Program.Json)!.AsObject();
            if (command.Name is "windows" or "apps" or "authorize")
                ExpiresUtc = result["expiresUtc"]?.GetValue<DateTimeOffset>();
            return result;
        }

        internal async Task CloseAsync()
        {
            try
            {
                if (Granted)
                    await RunAsync(new Command("revoke"), null, CancellationToken.None);
            }
            finally
            {
                var root = new DirectoryInfo(Directory);
                if (root.Exists)
                {
                    if ((root.Attributes & FileAttributes.ReparsePoint) != 0)
                        throw Refusal.Protected(Protection.LocalState);
                    foreach (var file in root.EnumerateFiles())
                        if (file.Extension is ".bin" or ".png")
                            file.Delete();
                    root.Delete();
                }
            }
        }
    }
}
