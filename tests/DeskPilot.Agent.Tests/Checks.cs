using System.Diagnostics;
using System.Text;

namespace DeskPilot.Agent.Tests;

internal static class Checks
{
    private static readonly object Control = new { window = 3104, access = "control", then = "none" };

    internal static void Require(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }

    private static async Task Main(string[] args)
    {
        Command.AllowPaused = true;
        if (args is ["--probe", var path])
        {
            await Probe(path);
            Console.WriteLine("PASS: published apphost help, MCP initialize, tools/list, ping and EOF (no tool calls)");
            return;
        }
        (string Description, Func<Task> Check)[] checks =
        [
            ("handshake, discovery, missing/URL-only forms and unsupported protocol", Negotiation),
            ("strict local arguments, limits and no self-approval", Requests),
            ("decline, cancel, malformed consent, wrong ids and client errors", Refusals),
            ("legacy form, read-only access, PNG/OCR handoff and revocation", ReadOnly),
            ("one control form, reuse, restore, activate, revision and action", ControlFlow),
            ("user-initiated grants and launches without a form", UserInitiated),
            ("steps and follow-up observations: one call, short lists, picture, end of control", FastPath),
            ("isolated connections, public tasks, target changes and expiration", Isolation),
            ("no borrowing or revoking an independent CLI task of the same name", CliIsolation),
            ("one-time package selection, launch consent and revalidation", Launch),
            ("Esc, unavailable indicator, intervention and sanitized provider failures", Interruptions),
            ("concurrent call rejected, cancellation racing consent and timeout", Cancellation),
            ("cancellation during control startup, capture, EOF and shutdown", Shutdown)
        ];
        foreach (var (description, check) in checks)
        {
            await check();
            Console.WriteLine("PASS: " + description);
        }
    }

    private static async Task Probe(string path)
    {
        foreach (var help in new[] { true, false })
        {
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = AppContext.BaseDirectory,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
            };
            if (help)
                start.ArgumentList.Add("--help");
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Apphost did not start.");
            var errors = process.StandardError.ReadToEndAsync();
            if (help)
            {
                var text = await process.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Require(text.Contains("deskpilot") && text.Contains("authorize"), "Missing offline help.");
            }
            else
            {
                var client = new Client(process.StandardInput, process.StandardOutput);
                await client.Initialize(capabilities: new { });
                await client.Discovery();
            }
            process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Require(process.ExitCode == 0 && (await errors).Length == 0, "Published apphost did not exit cleanly.");
        }
    }

    private static async Task Negotiation()
    {
        foreach (var (version, capabilities) in new (string, object)[]
        {
            (Client.Current, new { }), (Client.Current, new { elicitation = new { url = new { } } }),
            (Client.Legacy, new { }), ("2025-03-26", Client.Form)
        })
        {
            await using var f = new Fixture();
            var c = f.Peer;
            await c.Initialize(version, capabilities, ready: false);
            await c.Response(await c.Start("windows"), error: true);
            await c.Ready();
            await c.Discovery();
            foreach (var command in new[] { "windows", "apps" })
            {
                var unavailable = await c.Call(command, reason: "form_required");
                Require(unavailable.GetProperty("error").ValueEquals("unavailable") &&
                    unavailable.GetProperty("message").GetString()!.Contains("客户端不支持对话确认"), "Implied user denial.");
            }
            await c.Response(await c.Request("initialize", new { protocolVersion = Client.Current, capabilities = Client.Form }), error: true);
            Require(f.Opened == 0 && !Directory.Exists(f.Root), "Discovery or an unsupported client opened desktop state.");
        }
        await using var unbound = new Fixture();
        var peer = unbound.Peer;
        var discover = await peer.Response(await peer.Request("server/discover", new { }), error: true);
        Require(discover.GetProperty("message").GetString()!.Contains("客户端不支持对话确认"), "No explanation for stateless clients.");
        var modern = await peer.Response(await peer.Request("initialize", new
        {
            protocolVersion = "2026-07-28", capabilities = Client.Form, clientInfo = new { name = "fixture", version = "1" }
        }), error: true);
        Require(modern.GetProperty("message").GetString()!.Contains("客户端不支持对话确认"), "Accepted a stateless handshake.");
        await peer.Response(await peer.Request("tools/call", new
        {
            name = "deskpilot", arguments = new { command = "windows", task = "demo" },
            _meta = new { protocolVersion = "2026-07-28", capabilities = Client.Form }
        }), error: true);
        Require(unbound.Opened == 0, "Per-request metadata became a session.");
    }

    private static async Task Requests()
    {
        await using var f = new Fixture();
        var c = f.Peer;
        await c.Initialize();
        await c.Discovery();
        foreach (var arguments in new object[]
        {
            new { }, new { command = "windows" }, new { command = "windows", task = "../demo" },
            new { command = "windows", task = "A" }, new { command = "windows", task = new string('a', 33) },
            new { command = "help", task = "demo" }, new { command = "execute", task = "demo" },
            new { command = "windows", task = "demo", allow = true },
            new { command = "windows", task = "demo", input = new { approve = true } },
            new { command = "apps", task = "demo", input = new { command = "launch" } },
            new { command = "apps", task = "demo", input = (object?)null },
            new { command = "observe", task = "demo", input = new { grant = new string('a', 64) } },
            new { command = "authorize", task = "demo", input = new { window = 3104, access = "control", ticket = "mine" } },
            new { command = "authorize", task = "demo", input = new { window = 3104, access = "control", allow = true } },
            new { command = "launch", task = "demo", input = new { app = @"C:\sample.exe" } },
            new { command = "click", task = "demo", input = new { element = 2, observation = "mine" } },
            new { command = "key", task = "demo", input = new { revision = 1, element = 2, key = "Escape" } },
            new { command = "observe", task = "demo", input = new { screenshot = "true" } },
            new { command = "observe", task = "demo", input = new { extra = new string('x', 17000) } }
        })
            await c.Result(await c.Arguments(arguments), "bad_request");
        await c.Response(await c.Request("tools/call", new { name = "deskpilot", arguments = new { }, approved = true }), error: true);
        await c.Response(await c.Request("tools/call", new { name = "other", arguments = new { } }), error: true);
        Require(f.Opened == 0, "Invalid requests accessed the desktop.");
        await c.Raw(new string('x', 65537));
        var rejected = await c.Read();
        Require(rejected.GetProperty("error").GetProperty("code").GetInt32() == -32700, "Oversized frame was accepted.");
    }

    private static async Task Refusals()
    {
        foreach (var (answer, reason) in new (object, string)[]
        {
            (new { action = "decline", content = new { allow = true } }, "denied"),
            (new { action = "cancel" }, "elicitation_cancelled"),
            (new { action = "accept" }, "denied"),
            (new { action = "accept", content = new { allow = "true" } }, "denied"),
            (new { action = "accept", content = new { allow = false } }, "denied"),
            (new { action = "accept", content = new { allow = true, extra = 1 } }, "denied"),
            (new { content = new { allow = true } }, "denied")
        })
        {
            await using var f = new Fixture();
            var c = f.Peer;
            await c.Initialize();
            await c.Call("windows");
            var call = await c.Start("authorize", Control);
            var prompt = await c.Prompt();
            await c.Answer("different-id", Client.Yes);
            await c.Ping();
            await c.Answer(prompt, answer);
            await c.Result(call, reason);
            await c.Answer(prompt, Client.Yes);
            await c.Call("observe", reason: "task_stopped");
            await c.Call("authorize", Control, reason: "task_stopped");
            Require(f.Indicator.Starts == 0 && f.Desktop.Inspections == 0, "A refusal issued a grant.");
        }

        await using var failed = new Fixture();
        var peer = failed.Peer;
        await peer.Initialize();
        await peer.Call("windows");
        var request = await peer.Start("authorize", Control);
        await peer.Write(new { jsonrpc = "2.0", id = await peer.Prompt(), error = new { code = -32601, message = "private-provider-error" } });
        await peer.Result(request, "form_required");
        Require(failed.Indicator.Starts == 0, "A client error was accepted.");

        await using var duplicate = new Fixture();
        var client = duplicate.Peer;
        await client.Initialize();
        await client.Call("windows");
        await client.Start("authorize", Control);
        var id = JsonSerializer.Serialize(await client.Prompt());
        await client.Raw("{\"jsonrpc\":\"2.0\",\"id\":" + id +
            ",\"result\":{\"action\":\"accept\",\"content\":{\"allow\":false,\"allow\":true}}}");
        Require((await client.Read()).GetProperty("error").GetProperty("code").GetInt32() == -32700 &&
            duplicate.Indicator.Starts == 0, "Ambiguous form result was accepted.");
    }

    private static async Task ReadOnly()
    {
        foreach (var version in new[] { Client.Legacy, Client.Current })
        {
            await using var f = new Fixture();
            var c = f.Peer;
            await c.Initialize(version, new { elicitation = new { } });
            await c.Authorize(control: false);
            var seen = await c.Call("observe", new { screenshot = true, ocr = true }, png: f.Desktop.Png);
            Require(seen.GetProperty("revision").ValueKind == JsonValueKind.Null &&
                seen.GetProperty("ocr").GetProperty("lines")[0].GetProperty("text").ValueEquals("测试") &&
                !Directory.EnumerateFiles(f.Root, "*.png", SearchOption.AllDirectories).Any(), "Read-only revision, OCR or frame leak.");
            await c.Call("focus", new { revision = 1, element = 2 }, reason: "control_required");
            await c.Call("authorize", Control, reason: "scope_mismatch");
            await c.Call("revoke", new { });
            await c.Call("observe", reason: "grant_unavailable");
            Require(f.Indicator.Starts == 0 && f.Desktop.Actions.Count == 0, "Read-only access controlled the desktop.");
        }
    }

    private static async Task ControlFlow()
    {
        await using var f = new Fixture();
        var c = f.Peer;
        f.Desktop.Window = f.Desktop.Window with { Minimized = true };
        f.Desktop.Input = new InputState(42, 0, false);
        await c.Initialize();
        var grant = await c.Authorize();
        Require(f.Indicator.Active && !grant.GetRawText().Contains(f.Indicator.Last!), "Missing or exposed control identity.");
        f.Clock.Advance(12);
        var first = (await c.Call("observe")).GetProperty("revision").GetInt32();
        var status = await c.Call("windows");
        var reused = await c.Call("authorize", Control);
        Require(status.GetProperty("authorized").GetBoolean() && reused.GetProperty("reused").GetBoolean() &&
            reused.GetProperty("expiresUtc").GetString() == grant.GetProperty("expiresUtc").GetString() &&
            f.Desktop.Lists == 1 && f.Indicator.Starts == 1, "Re-asked, extended or replaced a grant.");
        await c.Call("restore", new { revision = first });
        await c.Call("restore", new { revision = first }, reason: "observation_unavailable");
        var second = (await c.Call("observe")).GetProperty("revision");
        await c.Call("activate", new { revision = second });
        var third = (await c.Call("observe")).GetProperty("revision");
        await c.Call("type", new { revision = third, element = 2, text = "示例文本" });
        await c.Call("type", new { revision = third, element = 2, text = "示例文本" }, reason: "observation_unavailable");
        var latest = (await c.Call("observe")).GetProperty("revision");
        f.Clock.Advance(46);
        await c.Call("focus", new { revision = latest, element = 2 }, reason: "observation_unavailable");
        Require(f.Indicator.Active && f.Desktop.Actions.SequenceEqual(["restore", "activate", "type"]), "Repeated or lost an action.");
        await c.Call("revoke");
        Require(!f.Indicator.Active && f.Indicator.Stops == 1 && !Directory.EnumerateDirectories(f.Root).Any(), "Revoke failed.");
    }

    private static async Task UserInitiated()
    {
        await using var f = new Fixture();
        var c = f.Peer;
        await c.Initialize();
        await c.Call("windows");
        // Call reads the next message as the tool result, so an unexpected form fails here.
        var grant = await c.Call("authorize", new { window = 3104, access = "control", initiator = "user" });
        Require(grant.GetProperty("access").ValueEquals("control") && f.Indicator.Starts == 1, "User request got no grant.");
        await c.Call("revoke");
        await c.Call("apps");
        await c.Call("launch", new { app = TestDesktop.App, initiator = "user" });
        Require(f.Desktop.Launches == 1, "User launch did not run.");
        await c.Call("windows", task: "own");
        var call = await c.Start("authorize", new { window = 3104, access = "control", initiator = "agent" }, "own");
        await c.Answer(await c.Prompt(), new { action = "decline" });
        await c.Result(call, "denied");
    }

    private static async Task FastPath()
    {
        await using var f = new Fixture();
        var c = f.Peer;
        await c.Initialize();
        await c.Call("windows");
        var seen = (await c.Call("authorize", new { window = 3104, access = "control", initiator = "user" })).GetProperty("after");
        var edit = seen.GetProperty("elements")[0];
        Require(edit.GetProperty("bounds").EnumerateArray().Select(v => v.GetInt32()).SequenceEqual([150, 150, 80, 36]) &&
            edit.GetProperty("focused").GetBoolean() && new[] { "enabled", "offscreen", "click", "toggle", "selected" }.All(n => !edit.TryGetProperty(n, out _)) &&
            !seen.TryGetProperty("observation", out _), "The list was not shortened or leaked a credential.");
        var steps = new object[] { new Dictionary<string, object> { ["do"] = "set-value", ["element"] = 2, ["text"] = "一" },
            new Dictionary<string, object> { ["do"] = "type", ["name"] = "示例", ["text"] = "二" } };
        var id = await c.Start("steps", new { revision = seen.GetProperty("revision").GetInt32(), steps, then = "screenshot" });
        var rpc = await c.Response(id);
        var result = rpc.GetProperty("structuredContent");
        var after = result.GetProperty("after");
        Require(result.GetProperty("done").GetInt32() == 2 && f.Desktop.Actions.SequenceEqual(["set-value", "type"]) &&
            rpc.GetProperty("content")[1].GetProperty("data").GetBytesFromBase64().SequenceEqual(f.Desktop.Png) &&
            !after.GetProperty("screenshot").TryGetProperty("path", out _) && !rpc.GetRawText().Contains("\"observation\"") &&
            !Directory.EnumerateFiles(f.Root, "*.png", SearchOption.AllDirectories).Any(), "Steps, picture or cleanup failed.");
        await c.Call("steps", new { revision = 1, steps }, reason: "observation_unavailable");
        // What the last action opened is protected: the action is reported, and control ends at once.
        f.Desktop.Hidden = true;
        var plain = (await c.Call("observe")).GetProperty("offscreenOmitted").GetInt32();
        var all = await c.Call("observe", new { offscreen = true });
        Require(plain == 1 && all.GetProperty("elements").GetArrayLength() == 1, "Controls out of view were lost silently.");
        f.Desktop.Hidden = false;
        var revision = (await c.Call("observe")).GetProperty("revision").GetInt32();
        f.Desktop.AfterAction = () => f.Desktop.DuringInspection = () => throw Refusal.Protected(Protection.SensitiveLabel);
        var last = await c.Call("set-value", new { revision, element = 2, text = "三" });
        Require(last.GetProperty("after").GetProperty("reason").ValueEquals("sensitive_label") && !f.Indicator.Active, "Control went on beside a protected page.");
        await c.Call("windows", reason: "task_stopped");
        // A window that closed is no interruption: the same task may choose another one.
        f.Desktop.DuringInspection = f.Desktop.AfterAction = null;
        await c.Call("windows", task: "dialog");
        var dialog = (await c.Call("authorize", new { window = 3104, access = "control", initiator = "user" }, task: "dialog")).GetProperty("after");
        f.Desktop.AfterAction = () => { f.Indicator.Closed = true; f.Indicator.Escape(); };
        var done = await c.Call("set-value", new { revision = dialog.GetProperty("revision").GetInt32(), element = 2, text = "四" }, task: "dialog");
        Require(done.GetProperty("after").GetProperty("reason").ValueEquals("window_closed"), "The closed window was not reported.");
        Require(!(await c.Call("windows", task: "dialog")).GetProperty("authorized").GetBoolean(), "The task could not go on.");
    }

    private static async Task Isolation()
    {
        await using var first = new Fixture();
        var a = first.Peer;
        await a.Initialize();
        await a.Authorize();
        await a.Call("observe", task: "other", reason: "grant_unavailable");
        await a.Call("authorize", new { window = 42, access = "control" }, reason: "scope_mismatch");
        await using (var second = new Fixture(first.Root))
        {
            var b = second.Peer;
            await b.Initialize();
            await b.Call("observe", reason: "grant_unavailable");
            await b.Call("revoke", reason: "grant_unavailable");
            await b.Authorize(control: false);
            await b.Call("activate", new { revision = 1 }, reason: "control_required");
            Require(Directory.EnumerateDirectories(first.Root).Count() == 2, "Two connections shared a state directory.");
        }
        await a.Call("observe");
        first.Clock.Advance(300);
        await a.Call("observe", reason: "grant_unavailable");
        Require(first.Indicator.Stops > 0 && !Directory.EnumerateDirectories(first.Root).Any(), "Expired grant was retained.");
        await a.Call("windows");
        var pending = await a.Start("authorize", Control);
        var ask = await a.Prompt();
        first.Desktop.Window = first.Desktop.Window with { Pid = 205 };
        await a.Answer(ask, Client.Yes);
        await a.Result(pending, "changed");
        Require(first.Indicator.Starts == 1, "Replaced window accepted after consent.");
        first.Desktop.Window = first.Desktop.Window with { Pid = 5483 };
        await a.Authorize();
        first.Clock.Advance(301);
        first.Clock.Sweep();
        await Until(() => !Directory.EnumerateDirectories(first.Root).Any());
    }

    private static async Task Launch()
    {
        await using var f = new Fixture();
        var c = f.Peer;
        await c.Initialize();
        var launch = new { app = TestDesktop.App };
        await c.Call("launch", launch, reason: "selection_unavailable");
        await c.Call("apps");
        var call = await c.Start("launch", launch);
        await c.Answer(await c.Prompt(launch: true), Client.Yes);
        await c.Result(call);
        await c.Call("launch", launch, reason: "selection_unavailable");
        await c.Call("observe", reason: "grant_unavailable");
        await c.Call("apps");
        call = await c.Start("launch", launch);
        var ask = await c.Prompt(launch: true);
        f.Desktop.Package = "Changed";
        await c.Answer(ask, Client.Yes);
        await c.Result(call, "changed");
        await c.Call("apps");
        call = await c.Start("launch", launch);
        await c.Answer(await c.Prompt(launch: true), new { action = "decline" });
        await c.Result(call, "denied");
        Require(f.Desktop.Launches == 1 && f.Indicator.Starts == 0, "Launch revalidation or isolation failed.");
    }

    private static async Task CliIsolation()
    {
        await using var f = new Fixture();
        var cli = new TestDesktop();
        var store = new TicketStore(f.Root, f.Clock, f.Indicator);
        async Task Run(Command command)
        {
            using var relay = store.OpenRelay("demo", command.Name);
            await new Controller(store, cli, relay).Run(command, CancellationToken.None);
        }
        await Run(new Command("windows"));
        await Run(new Command("authorize", Window: cli.Window.Id));
        await f.Peer.Initialize();
        await f.Peer.Call("observe", reason: "grant_unavailable");
        await f.Peer.Call("revoke", reason: "grant_unavailable");
        await f.Peer.Authorize();
        await f.Peer.Call("revoke");
        await Run(new Command("observe"));
        Require(cli.NativePrompts == 1 && cli.Inspections == 1 && f.Desktop.Inspections == 0, "CLI authority was shared.");
        await Run(new Command("revoke"));
        foreach (var file in Directory.EnumerateFiles(f.Root, "*.bin"))
            File.Delete(file);
    }

    private static async Task Interruptions()
    {
        foreach (var reason in new[] { "control_stopped", "indicator_unavailable", "unavailable" })
        {
            await using var f = new Fixture();
            var c = f.Peer;
            await c.Initialize();
            if (reason == "indicator_unavailable")
            {
                f.Indicator.Fail = true;
                await c.Call("windows");
                var call = await c.Start("authorize", Control);
                await c.Answer(await c.Prompt(), Client.Yes);
                await c.Result(call, reason);
            }
            else
            {
                await c.Authorize();
                var revision = (await c.Call("observe")).GetProperty("revision");
                if (reason == "control_stopped")
                    f.Indicator.Escape();
                if (reason == "unavailable")
                    f.Desktop.DuringInspection = () => throw new IOException("private-provider-error");
                await c.Call("focus", new { element = 2, revision }, reason: reason);
            }
            await c.Call("windows", reason: "task_stopped");
            Require(!f.Indicator.Active && f.Desktop.Actions.Count == 0, "Control continued after interruption.");
        }

        // The user holding a key or switching windows refuses one action; the grant and border stay.
        await using var shared = new Fixture();
        var peer = shared.Peer;
        await peer.Initialize();
        await peer.Authorize();
        var held = (await peer.Call("observe")).GetProperty("revision");
        shared.Desktop.Input = shared.Desktop.Input with { Busy = true };
        await peer.Call("focus", new { element = 2, revision = held }, reason: "input_held");
        shared.Desktop.Input = shared.Desktop.Input with { Busy = false };
        var next = (await peer.Call("observe")).GetProperty("revision");
        shared.Desktop.Input = shared.Desktop.Input with { Foreground = 42, Focus = 0 };
        await peer.Call("focus", new { element = 2, revision = next }, reason: "changed");
        shared.Desktop.Input = shared.Desktop.Input with { Foreground = 3104, Focus = 39 };
        next = (await peer.Call("observe")).GetProperty("revision");
        await peer.Call("focus", new { element = 2, revision = next });
        Require(shared.Indicator.Active && shared.Indicator.Starts == 1 && shared.Desktop.Actions.SequenceEqual(["focus"]),
            "Working alongside the user ended control.");
    }

    private static async Task Cancellation()
    {
        await using var f = new Fixture();
        var c = f.Peer;
        await c.Initialize();
        await c.Call("windows");
        var pending = await c.Start("authorize", Control);
        var ask = await c.Prompt();
        var error = await c.Response(await c.Start("windows", task: "other"), error: true);
        Require(error.GetProperty("code").GetInt32() == -32000, "Queued a second call.");
        await c.Cancel(pending);
        await c.Answer(ask, Client.Yes);
        await c.Ping();
        await Until(() => !Directory.EnumerateDirectories(f.Root).Any());
        Require(f.Indicator.Starts == 0 && f.Desktop.Lists == 1, "Cancellation raced into control.");

        await using var timeout = new Fixture();
        var client = timeout.Peer;
        await client.Initialize();
        await client.Call("windows");
        pending = await client.Start("authorize", Control);
        ask = await client.Prompt();
        timeout.Clock.TimeoutPrompt();
        await client.Result(pending, "outcome_unknown");
        await client.Answer(ask, Client.Yes);
        await client.Call("observe", reason: "task_stopped");
        Require(timeout.Indicator.Starts == 0, "A late answer revived an expired request.");
    }

    private static async Task Shutdown()
    {
        await using (var f = new Fixture())
        {
            await f.Peer.Initialize();
            await f.Peer.Call("windows");
            await f.Peer.Start("authorize", Control);
            await f.Peer.Prompt();
        }
        await using (var f = new Fixture())
        {
            await f.Peer.Initialize();
            await f.Peer.Authorize();
        }
        await using (var f = new Fixture())
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Indicator.DuringStart = () => { started.TrySetResult(); return release.Task; };
            var c = f.Peer;
            await c.Initialize();
            await c.Call("windows");
            var pending = await c.Start("authorize", Control);
            await c.Answer(await c.Prompt(), Client.Yes);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            await c.Cancel(pending);
            await c.Ping();
            release.SetResult();
            await Until(() => !f.Indicator.Active && !Directory.EnumerateDirectories(f.Root).Any());
            Require(f.Indicator.Stops > 0 && f.Desktop.Inspections == 0, "Control survived startup cancellation.");
        }
        foreach (var disconnect in new[] { false, true })
        {
            await using var f = new Fixture();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Desktop.DuringCapture = token => { started.TrySetResult(); return Task.Delay(Timeout.Infinite, token); };
            var c = f.Peer;
            await c.Initialize();
            await c.Authorize();
            var pending = await c.Start("observe", new { screenshot = true });
            await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (disconnect)
                f.Interrupt();
            else
                await c.Cancel(pending);
            await Until(() => !f.Indicator.Active && !Directory.EnumerateDirectories(f.Root).Any());
            Require(f.Indicator.Stops > 0 && f.Desktop.Actions.Count == 0, "Cancellation did not revoke control.");
        }
        await using (var f = new Fixture())
        {
            await f.Peer.Initialize();
            await f.Peer.Authorize();
            var inspecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            f.Desktop.DuringInspection = () => { inspecting.TrySetResult(); release.Wait(TimeSpan.FromSeconds(6)); };
            var id = await f.Peer.Start("observe");
            try
            {
                await inspecting.Task.WaitAsync(TimeSpan.FromSeconds(4));
                await f.Peer.Cancel(id);
                await Until(() => !f.Indicator.Active);
                Require(!release.IsSet, "Waiting for a blocked provider before signalling control stop.");
            }
            finally
            {
                release.Set();
            }
            await Until(() => !Directory.EnumerateDirectories(f.Root).Any());
        }
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
