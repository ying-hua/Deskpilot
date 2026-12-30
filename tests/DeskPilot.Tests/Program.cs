using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeskPilot.Windowing;

namespace DeskPilot.Tests;

internal static partial class Checks
{
    internal static void Require(bool pass, string reason)
    {
        if (!pass)
            throw new InvalidOperationException(reason);
    }

    internal static void Reject(string code, Action action)
    {
        try
        {
            action();
        }
        catch (Refusal ex) when (ex.Code == code)
        {
            return;
        }
        throw new InvalidOperationException($"Expected a refusal: {code}.");
    }

    private static void PausedCommands()
    {
        using var f = new Fixture();
        LocalStart(f);
        var revision = f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
        Command.AllowPaused = false;
        try
        {
            foreach (var name in new[] { "click", "focus" })
                ExpectFailure("unsupported", "command_disabled", () => f.Run(name, new { revision, element = 2 }, LocalSlot));
            ExpectFailure("unsupported", "command_disabled", () => f.Run("set-value", new { revision, element = 3, text = "新" }, LocalSlot));
            // One disabled step refuses the whole list before anything is sent.
            ExpectFailure("unsupported", "command_disabled", () => Send(f, revision, Do("click-at", 3),
                new Dictionary<string, object> { ["do"] = "set-value", ["element"] = 3, ["text"] = "新" }));
            // The refused commands did not use up the observation.
            var after = f.Run("move", new { revision, element = 2 }, LocalSlot).GetProperty("after");
            Require(after.GetProperty("elements").EnumerateArray().All(e => !e.GetProperty("canSetValue").GetBoolean()), "set-value is still offered on a control.");
        }
        finally
        {
            Command.AllowPaused = true;
        }
        var commands = JsonSerializer.SerializeToElement(Command.Help, Program.Json).GetProperty("commands");
        Require(f.Desktop.Sent.Count == 0 && f.Desktop.Events.All(e => e.Kind != "left-down") &&
            new[] { "click", "focus", "set-value" }.All(name => !commands.TryGetProperty(name, out _)) &&
            commands.TryGetProperty("click-at", out _), "A disabled command ran or is still offered.");
        f.Run("revoke", slot: LocalSlot);
    }

    private static void Main(string[] args)
    {
        Command.AllowPaused = true;
        if (args is ["--fixture-observe", var id] && Guid.TryParseExact(id, "N", out var fixtureId))
        {
            // The parent owns cleanup. This process receives only a fixture ID, never a credential.
            var fixture = new Fixture(fixtureId);
            var observed = fixture.Run("observe", slot: "notes");
            Console.WriteLine(observed.GetProperty("revision").GetInt32());
            return;
        }
        (string Name, Action Check)[] checks =
        [
            ("click, focus and set-value are turned off before anything is used", PausedCommands),
            ("strict UTF-8 requests and protected targets", Requests),
            ("consent, selection, scope, lifetime and revocation", Consent),
            ("latest observation only, isolated per grant", LatestOnly),
            ("DPAPI relay across processes, no tokens in JSON", Relay),
            ("read-only local grant status, exact reuse and independent observation lifetime", ReuseAuthorization),
            ("denial, wrong scope, identity, revoked grants and user takeover prevent reuse", ReuseRefusals),
            ("stable protected reasons and sanitized failure output", Reasons),
            ("trusted host consent, revalidation and no native fallback", AgentConsent),
            ("production CLI and private agent stores use Windows indicators, without launching one", ProductionIndicator),
            ("indicator readiness, grant lifetime, binding and revocation", ControlLifetime),
            ("Esc stops pending observations, input, restore and held drags", EmergencyStop),
            ("explicit restore vs foreground activation and minimized observation", Placement),
            ("activation denial, interrupted restoration and revalidation", PlacementSafety),
            ("activation for the user: waits for a pause, then insists; Esc and a busy user stop it", UserActivation),
            ("authorized one-frame OCR and PNG-independent output", Ocr),
            ("OCR rejection, protected text and post-recognition rechecks", OcrSafety),
            ("semantic controls and single-use authorization", Controls),
            ("stale identity, focus, interruption and occlusion", Changes),
            ("PNG binding, physical pixels and frame cleanup", Frames),
            ("Unicode and virtual desktop normalization", Inputs),
            ("random aim inside the control", Aiming),
            ("timed easing, curved approach, contact and single UIA dispatch", () => Trajectory(args is ["--trajectory"])),
            ("random speed without a fixed rise and fall; bounded duration and curvature", Variation),
            ("random wobble a low-order polynomial cannot follow, exact ends", Wobbles),
            ("move/move-at, short distances, edge routes and local revisions", Hover),
            ("single physical clicks, wheel and both curved drag legs", PhysicalActions),
            ("focus, cursor, clock, stale button and occlusion during motion", Interruptions),
            ("drag release on input, cancellation and loss of focus", DragRelease),
            ("steps: one call, own targets, appearing items, one new revision", StepSequence),
            ("steps: consequential, unlabelled and Enter steps need their own call", StepsNeedOwnCall),
            ("steps: user changes, missing or ambiguous names and Esc stop the rest", StepsStop),
            ("a window that closes is reported as closed, never in place of Esc", ClosedWindow),
            ("steps: strict fields", StepRequests),
            ("the observation after an action: revision, reaction, failure ends control", AfterAction),
            ("click-at and scroll by element, not on frames or the page", ByElement),
            ("only the target counts: the rest of the page may change", TargetOnly),
            ("a moving mouse is taken over for moves, presses and drags", Takeover),
            ("default move-random dispatch and movement-only trace", () => RandomTrajectory(args is ["--trajectory"])),
            ("random gesture fields, segment bounds and local authorization", RandomRequests),
            ("random directions, rates and coverage on different window shapes", RandomCoverage),
            ("random gesture preflight, user takeover, expiry and time cap", RandomStops),
            ("package-bound launch with no arbitrary arguments", Apps),
            ("user requests skip the prompt; agent or unspecified requests ask", Initiators),
            ("shared control: user input delays or refuses one action, never ends the grant", SharedControl),
            ("layout boxes omitted from output but kept in the hash", UsefulControls),
            ("open menus: items by element only, keys refused, grant kept", Menus),
            ("keys: closed list, scan codes, varied hold, release on focus loss and Esc", Combinations),
            ("nested focus reports resolve to the innermost control", FocusChain),
            ("only the open-file dialog among system dialogs", SystemDialogs),
            ("DPAPI persistence and exclusive consumption", AtomicConsumption),
            ("UIA on private, non-interactive fixture controls", PrivateControls.Check)
        ];
        foreach (var check in checks)
        {
            check.Check();
            Console.WriteLine($"PASS: {check.Name}");
        }
    }

    private static void Requests()
    {
        var token = new string('a', 64);
        var input = Encoding.UTF8.GetBytes($$"""{"observation":"{{token}}","element":3,"text":"你好 🖊"}""");
        Require(Command.Parse("type", input).Text == "你好 🖊", "Unicode input was changed.");
        Reject("bad_request", () => Command.NameFrom(["run", "untrusted"]));
        Reject("bad_request", () => Command.NameFrom(["windows", "--yes"]));
        Reject("bad_request", () => Command.NameFrom(["windows", "--local", @"..\bad"]));
        Reject("bad_request", () => Command.Parse("observe", JsonSerializer.SerializeToUtf8Bytes(new { grant = token }), local: true));
        Reject("bad_request", () => Command.Parse("click", JsonSerializer.SerializeToUtf8Bytes(new { element = 2 }), local: true));
        Reject("bad_request", () => Command.Parse("observe", Encoding.UTF8.GetBytes(
            $$"""{"grant":"{{token}}","screenshot":false,"screenshot":true}""")));
        Reject("bad_request", () => Command.Parse("authorize", JsonSerializer.SerializeToUtf8Bytes(
            new { ticket = token, window = 31, access = "control", yes = true })));
        Reject("bad_request", () => Command.Parse("launch", JsonSerializer.SerializeToUtf8Bytes(
            new { ticket = token, app = "fixture", arguments = "unexpected" })));
        foreach (var text in new[] { "\r", "\n", "a\0b", new string('x', 257) })
            Reject("bad_request", () => Command.Parse("type", JsonSerializer.SerializeToUtf8Bytes(
                new { observation = token, element = 3, text })));
        Reject("bad_request", () => Command.Parse("key", JsonSerializer.SerializeToUtf8Bytes(
            new { observation = token, element = 3, key = "Win+R" })));
        Reject("protected", () => Policy.CheckControl(true, false, ""));
        Reject("protected", () => Policy.CheckControl(null, true, ""));
        Reject("protected", () => Policy.CheckLabel("请先登录"));
        Reject("protected", () => Policy.CheckLabel("为了您的账户安全，请输入短信验证码完成支付", prose: true));
        Reject("protected", () => Policy.CheckLabel("Enter the verification code we sent to your phone number ending in 1234", prose: true));
        Reject("protected", () => Policy.CheckLabel(PrivateControls.Article));
        Policy.CheckLabel(PrivateControls.Article, prose: true);
        var window = FakeDesktop.DefaultWindow;
        foreach (var app in new[] { "CMD.exe", "powershell.exe", "WindowsTerminal.exe", "CredentialUIBroker.exe", "deskpilot.exe" })
            Require(!Policy.MayList(window with { App = app }), "Forbidden target was listed.");
        Require(!Policy.MayList(window with { Title = "Windows Security" }), "Sensitive window was listed.");
    }

    private static void LatestOnly()
    {
        using var f = new Fixture();
        f.Desktop.Position = f.Desktop.Button.View.Bounds!.Value.Center;
        var first = f.Authorize();
        var other = f.Authorize();
        var a = f.Observe(first, true);
        var independent = f.Observe(other);
        var b = f.Observe(first, true);
        var captures = f.Desktop.Captures;
        Reject("invalid_ticket", () => f.Click(a));
        Require(f.Desktop.Captures == captures && f.Desktop.Sent.Count == 0, "Stale token reached the target.");
        f.Click(b);
        Reject("invalid_ticket", () => f.Click(b));
        f.Click(independent);
        Require(f.Desktop.Sent.Count == 2, "Grants interfered or an action was repeated.");

        var pending = f.Observe(first);
        f.Desktop.BeforeFinal = () => f.Observe(first);
        Reject("invalid_ticket", () => f.Click(pending));
        Require(f.Desktop.Sent.Count == 2, "An in-flight stale action was dispatched.");
    }

    private static void Relay()
    {
        using var f = new Fixture();
        const string slot = "notes";
        f.Run("windows", slot: slot);
        f.Run("authorize", new { window = f.Desktop.Window.Id, access = "control", then = "none" }, slot);
        Require(f.Run("windows", slot: slot).GetProperty("authorized").GetBoolean(), "The active task lost its window.");
        Reject("local_in_use", () => f.Run("apps", slot: slot));
        Reject("invalid_ticket", () => f.Run("observe", slot: "different"));
        var first = f.Run("observe", slot: slot).GetProperty("revision").GetInt32();
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Checks).Assembly.Location);
        start.ArgumentList.Add("--fixture-observe");
        start.ArgumentList.Add(f.Id.ToString("N"));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start relay fixture.");
        Require(child.WaitForExit(15000) && child.ExitCode == 0, "Second process could not open the grant.");
        var second = int.Parse(child.StandardOutput.ReadToEnd());
        Require(second > first, "Re-observation in the other process did not advance the revision.");
        Reject("invalid_ticket", () => f.Run("click", new { element = 2, revision = first }, slot));
        f.Run("click", new { element = 2, revision = second }, slot);
        Reject("invalid_ticket", () => f.Run("click", new { element = 2, revision = second }, slot));
        f.Run("revoke", slot: slot);
        Reject("invalid_ticket", () => f.Run("observe", slot: slot));
        f.Run("apps", slot: slot);
        f.Run("launch", new { app = f.Desktop.App.Id }, slot);
        Require(f.Desktop.Sent.Count == 1 && f.Desktop.Launches == 1, "Local relay bypassed action limits.");
    }

    private static void Consent()
    {
        using var f = new Fixture();
        var list = f.Run("windows");
        Require(list.GetProperty("windows").GetArrayLength() == 1 && !list.GetProperty("windows")[0].TryGetProperty("title", out _),
            "Window list leaked content or a blocked app.");
        var ticket = Text(list, "ticket");
        Reject("invalid_ticket", () => f.Run("authorize", new { ticket, window = 1234, access = "control" }));
        Require(f.Desktop.Prompts == 0, "Prompted for an unlisted window.");
        f.Desktop.UserConsents = false;
        var ask = new { ticket = f.Choices(), window = f.Desktop.Window.Id, access = "control" };
        Reject("denied", () => f.Run("authorize", ask));
        Reject("invalid_ticket", () => f.Run("authorize", ask));
        Require(f.Desktop.Prompts == 1 && f.Desktop.Inspections == 0, "Consent was retried or read content.");
        f.Desktop.UserConsents = true;
        var grant = f.Authorize("read");
        var observation = f.Run("observe", new { grant });
        Require(observation.GetProperty("observation").ValueKind == JsonValueKind.Null, "Read-only grant issued an action.");
        Reject("invalid_ticket", () => f.Run("activate", new { observation = grant }));
        f.Run("revoke", new { grant });
        Reject("invalid_ticket", () => f.Run("observe", new { grant }));
        grant = f.Authorize();
        var once = f.Observe(grant);
        f.Time.Advance(46);
        Reject("invalid_ticket", () => f.Click(once));
        f.Time.Advance(255);
        Reject("invalid_ticket", () => f.Run("observe", new { grant }));
    }

    private static void Controls()
    {
        using var f = new Fixture();
        var grant = f.Authorize();
        var state = f.Run("observe", new { grant });
        Require(state.GetProperty("focused").GetInt32() == 3 && state.GetProperty("elements")[1].GetProperty("name").GetString() == "确定",
            "The focused element or Chinese label was lost.");
        var once = Text(state, "observation");
        f.Click(once);
        Reject("invalid_ticket", () => f.Click(once));
        f.Run("focus", new { observation = f.Observe(grant), element = 2 });
        f.Run("secondary", new { observation = f.Observe(grant), element = 2 });
        f.Run("set-value", new { observation = f.Observe(grant), element = 3, text = "新值" });
        f.Run("type", new { observation = f.Observe(grant), element = 3, text = "您好" });
        f.Run("key", new { observation = f.Observe(grant), element = 3, key = "Left" });
        Reject("not_focused", () => f.Run("type", new { observation = f.Observe(grant), element = 2, text = "错" }));
        Reject("unsupported", () => f.Run("set-value", new { observation = f.Observe(grant), element = 2, text = "" }));
        Reject("not_visible", () =>
        {
            f.Desktop.Button = f.Desktop.Button with { View = f.Desktop.Button.View with { Enabled = false } };
            f.Click(f.Observe(grant));
        });
        Require(f.Desktop.Sent.Select(p => p.Command.Name).SequenceEqual(["click", "focus", "set-value", "type", "key"]) &&
            f.Desktop.Events.Count(e => e.Kind == "right-down") == 1,
            "Unexpected dispatch or fallback.");
        f.Desktop.Window = f.Desktop.Window with { Minimized = true };
        f.Desktop.Input = new(567, 0, false);
        Reject("not_foreground", () => f.Click(f.Observe(grant)));
        var activated = f.Run("activate", new { observation = f.Observe(grant) });
        Require(activated.GetProperty("restored").GetBoolean() && activated.GetProperty("foreground").GetBoolean() &&
            f.Desktop.Operations.SequenceEqual(["restore", "foreground"]), "Explicit activation did not reach the adapter.");
    }

    private static void Changes()
    {
        static void Changed(Action<FakeDesktop> change, string expected = "changed")
        {
            using var f = new Fixture();
            var grant = f.Authorize();
            var once = f.Observe(grant);
            change(f.Desktop);
            Reject(expected, () => f.Click(once));
            Reject("invalid_ticket", () => f.Click(once));
            Require(f.Desktop.Sent.Count == 0, "Rejected action was dispatched.");
        }

        Changed(d => d.Window = d.Window with { StartedUtcTicks = d.Window.StartedUtcTicks + 1 });
        Changed(d => d.Window = d.Window with { Pid = d.Window.Pid + 1 });
        Changed(d => d.Window = d.Window with { Width = d.Window.Width + 1 });
        Changed(d => d.Window = d.Window with { Title = "验证码" }, "protected");
        Changed(d => d.Input = d.Input with { Foreground = 456 });
        Changed(d => d.Input = d.Input with { Focus = 777 });
        Changed(d => d.Button = d.Button with { Runtime = "replaced" });
        Changed(d => d.Input = d.Input with { Busy = true }, "busy");
        Changed(d => d.Hit = false, "obscured");
        using var f = new Fixture();
        var grant = f.Authorize();
        f.Desktop.Truncated = true;
        Require(f.Run("observe", new { grant }).GetProperty("observation").ValueKind == JsonValueKind.Null,
            "Truncated control tree allowed an action.");
        Reject("no_frame", () => f.Observe(grant, true));
        Require(f.Desktop.Captures == 0, "Captured an incomplete tree.");
        f.Desktop.Truncated = false;
        var once = f.Observe(grant);
        f.Desktop.BeforeFinal = () => f.Run("revoke", new { grant });
        Reject("invalid_ticket", () => f.Click(once));
        Require(f.Desktop.Sent.Count == 0, "Revoked action was dispatched.");
    }

    private static void Frames()
    {
        using var f = new Fixture();
        var grant = f.Authorize();
        void ClickAt(string observation, int x = 20) => f.Run("click-at", new { observation, x, y = 15 });
        Reject("frame_required", () => ClickAt(f.Observe(grant)));
        var state = f.Run("observe", new { grant, screenshot = true });
        var path = Text(state.GetProperty("screenshot"), "path");
        Require(File.ReadAllBytes(path).SequenceEqual(f.Desktop.Frame.Png), "Frame file and observation differ.");
        ClickAt(Text(state, "observation"));
        Require(f.Desktop.Events.Single(e => e.Kind == "left-down").Position == new Pixel(-1698, 87),
            "Pointer did not use the actual frame origin.");
        Reject("bad_request", () => ClickAt(f.Observe(grant, true), 1));
        Reject("bad_request", () => ClickAt(f.Observe(grant, true), 516));
        var once = f.Observe(grant, true);
        f.Desktop.Frame = f.Desktop.Frame with { Png = [8, 7, 6] };
        Reject("changed", () => ClickAt(once));
        once = f.Observe(grant, true);
        f.Desktop.Frame = f.Desktop.Frame with { X = -1717 };
        Reject("changed", () => ClickAt(once));
        f.Run("drag", new { observation = f.Observe(grant, true), x = 40, y = 20, toX = 90, toY = 26 });
        Require(f.Desktop.Events.Last(e => e.Kind == "left-up").Position == new Pixel(-1627, 98),
            "Drag destination was not frame-relative.");
        var pending = f.Observe(grant, true);
        f.Run("revoke", new { grant });
        Require(!File.Exists(path) && !Directory.EnumerateFiles(f.Root, "*.png").Any(), "Revocation did not remove frames.");
        Reject("invalid_ticket", () => ClickAt(pending));
    }

    private static void Inputs()
    {
        const string text = "aB中🌸";
        var strokes = NativeInput.Strokes(new Command("type", Text: text), FakeDesktop.KeyFor);
        static string Trace(IEnumerable<NativeInput.Input> inputs) => string.Join(' ', inputs.Select(i => i.Events.Keyboard)
            .Select(k => $"{((k.Flags & 2) != 0 ? "-" : "+")}{k.Vk:X}/{k.Scan:X}/{k.Flags & ~2u}"));
        Require(Marshal.SizeOf<NativeInput.Input>() == 40 && strokes.Count == 4, "Invalid x64 INPUT or character split.");
        // Letters are real keys with scan codes; the rest is Unicode with no virtual key.
        Require(Trace(strokes[0].Press) == "+41/1E/0" && Trace(strokes[0].Release) == "-41/1E/0" &&
            Trace(strokes[1].Modifiers) == "+10/2A/0" && Trace(strokes[1].Press) == "+42/30/0", "A letter lost its key or scan code.");
        Require(Trace(strokes[2].Press) == "+0/4E2D/4" && Trace(strokes[3].Press) == $"+0/{(int)text[3]:X}/4 -0/{(int)text[3]:X}/4 +0/{(int)text[4]:X}/4" &&
            Trace(strokes[3].Release) == $"-0/{(int)text[4]:X}/4", "Lost a UTF-16 code unit.");
        foreach (var size in new[] { 1920, 3840, 4480, 65535, 65536 })
        {
            for (var x = 0; x < size; x++)
            {
                var value = NativeInput.Normalize(x - 1920, -1920, size);
                Require(value is >= 0 and <= 65535 && ((long)value * size >> 16) == x, "Absolute input missed a physical pixel.");
            }
        }
        Require(UiaTree.PhysicalBounds(new System.Windows.Rect(-12.5, 14.4, 16.5, 20.1)) == new Bounds(-13, 14, 17, 21),
            "Fractional UIA bounds were not rounded outwards.");
    }

    private static void Apps()
    {
        using var f = new Fixture();
        string List() => Text(f.Run("apps"), "ticket");
        var app = f.Desktop.App.Id;
        Reject("invalid_ticket", () => f.Run("launch", new { ticket = List(), app = "not-listed" }));
        var stale = List();
        f.Desktop.App = f.Desktop.App with { Package = "different-package" };
        Reject("changed", () => f.Run("launch", new { ticket = stale, app }));
        f.Desktop.UserConsents = false;
        Reject("denied", () => f.Run("launch", new { ticket = List(), app }));
        f.Desktop.UserConsents = true;
        var ticket = List();
        var result = f.Run("launch", new { ticket, app });
        Reject("invalid_ticket", () => f.Run("launch", new { ticket, app }));
        Require(!result.TryGetProperty("grant", out _) && f.Desktop.Launches == 1, "Launch also granted control or was repeated.");
    }

    private static void AtomicConsumption()
    {
        using var f = new Fixture();
        var tickets = f.Store();
        var issued = tickets.Issue(new WindowChoices([Identity.Of(f.Desktop.Window)]), 10);
        var accepted = 0;
        Parallel.For(0, 8, i =>
        {
            try
            {
                tickets.Read<WindowChoices>(issued.Token, consume: true);
                Interlocked.Increment(ref accepted);
            }
            catch (Exception ex) when (ex is Refusal { Code: "invalid_ticket" } or IOException or UnauthorizedAccessException)
            {
                // A losing reader sees a sharing violation or the already-consumed file.
            }
        });
        Require(accepted == 1, "A ticket was consumed more than once.");
    }

    private static string Text(JsonElement element, string name) =>
        element.GetProperty(name).GetString() ?? throw new InvalidOperationException($"Missing {name}.");

    private sealed class Clock : TimeProvider
    {
        private int offset;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddSeconds(offset);
        internal void Advance(int seconds) => offset += seconds;
    }

    private sealed class Fixture(Guid? id = null) : IDisposable
    {
        internal Guid Id { get; } = id ?? Guid.NewGuid();
        internal string Root => Path.Combine(AppContext.BaseDirectory, $"test-state-{Id:N}");
        internal Clock Time { get; } = new();
        internal FakeDesktop Desktop { get; } = new();
        internal IAgentConsent? Consent { get; set; }
        internal FakeIndicator Indicator => field ??= new FakeIndicator(Root, Time);
        internal TicketStore Store() => new(Root, Time, Indicator);
        private readonly Random motionRandom = new(TrajectorySeed);

        internal JsonElement Run(string name, object? fields = null, string? slot = null, CancellationToken token = default)
        {
            Command.NameFrom(slot == null ? [name] : [name, "--local", slot]);
            var command = Command.NoInput(name) ? new Command(name) :
                Command.Parse(name, JsonSerializer.SerializeToUtf8Bytes(fields ?? new { }), local: slot != null);
            var store = Store();
            using var relay = slot == null ? null : store.OpenRelay(slot, name);
            var controller = new Controller(store, Desktop, relay, motionRandom, Consent);
            var result = controller.Run(command, token).GetAwaiter().GetResult();
            var response = JsonSerializer.SerializeToElement(result, Program.Json);
            if (slot != null)
                foreach (var field in new[] { "ticket", "grant", "observation" })
                    Require(!response.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null,
                        "Local relay exposed a bearer token in the response.");
            return response;
        }

        internal string Choices() => Text(Run("windows"), "ticket");
        internal string Authorize(string access = "control") =>
            Text(Run("authorize", new { ticket = Choices(), window = Desktop.Window.Id, access }), "grant");
        internal string Observe(string grant, bool screenshot = false) =>
            Text(Run("observe", new { grant, screenshot }), "observation");
        internal void Click(string observation) => Run("click", new { observation, element = 2 });

        public void Dispose()
        {
            if (!Directory.Exists(Root))
                return;
            foreach (var file in Directory.EnumerateFiles(Root))
                File.Delete(file);
            Directory.Delete(Root);
        }
    }
}
