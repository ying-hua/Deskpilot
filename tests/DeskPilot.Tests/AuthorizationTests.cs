using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace DeskPilot.Tests;

internal static partial class Checks
{
    private const string LocalSlot = "fixture-auth";

    internal static Failure ExpectFailure(string error, string reason, Action action)
    {
        try
        {
            action();
        }
        catch (Refusal refusal)
        {
            var result = Program.Describe(refusal);
            Require(!result.Ok && result.Error == error && result.Reason == reason,
                $"Expected {error}/{reason}, got {result.Error}/{result.Reason}.");
            return result;
        }
        throw new InvalidOperationException($"Expected {error}/{reason}.");
    }

    private static JsonElement LocalAuthorize(Fixture fixture, string access = "control", long? window = null) =>
        fixture.Run("authorize", new { window = window ?? fixture.Desktop.Window.Id, access, then = "none" }, LocalSlot);

    private static JsonElement LocalStart(Fixture f, string access = "control")
    {
        Require(!f.Run("windows", slot: LocalSlot).GetProperty("authorized").GetBoolean(), "A new task acquired a grant.");
        return LocalAuthorize(f, access);
    }

    private static void ReuseAuthorization()
    {
        using var f = new Fixture();
        var initial = LocalStart(f);
        var until = initial.GetProperty("expiresUtc").GetDateTimeOffset();
        Require(!initial.GetProperty("reused").GetBoolean(), "First authorization skipped consent.");
        var revision = f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
        f.Time.Advance(15);
        var before = Directory.EnumerateFiles(f.Root).ToDictionary(p => p, p => Digest.Bytes(File.ReadAllBytes(p)));
        var list = f.Run("windows", slot: LocalSlot);
        var candidate = list.GetProperty("windows").EnumerateArray().Single();
        Require(list.GetProperty("authorized").GetBoolean() && Text(list, "next") == "observe" &&
            Text(list, "access") == "control" && list.GetProperty("expiresUtc").GetDateTimeOffset() == until &&
            candidate.GetProperty("id").GetInt64() == f.Desktop.Window.Id && !candidate.TryGetProperty("title", out _) &&
            f.Desktop.Listings == 1 && f.Desktop.Inspections == 1, "Status listed unrelated windows or inspected content.");
        var repeat = LocalAuthorize(f);
        Require(repeat.GetProperty("reused").GetBoolean() && Text(repeat, "access") == "control" &&
            repeat.GetProperty("expiresUtc").GetDateTimeOffset() == until, "Reauthorization replaced the grant.");
        ExpectFailure("invalid_ticket", "scope_mismatch", () => LocalAuthorize(f, "read"));
        ExpectFailure("invalid_ticket", "scope_mismatch", () => LocalAuthorize(f, window: 555));
        ExpectFailure("invalid_ticket", "grant_unavailable", () => f.Run("authorize",
            new { window = f.Desktop.Window.Id, access = "control" }, "another"));
        Require(Directory.EnumerateFiles(f.Root).Count() == before.Count &&
            before.All(p => Digest.Bytes(File.ReadAllBytes(p.Key)) == p.Value), "A status request changed stored credentials.");
        f.Run("click", new { revision, element = 2 }, LocalSlot);
        ExpectFailure("invalid_ticket", "observation_unavailable", () => f.Run("click", new { revision, element = 2 }, LocalSlot));
        var observed = f.Run("observe", slot: LocalSlot);
        revision = observed.GetProperty("revision").GetInt32();
        f.Time.Advance(46);
        ExpectFailure("invalid_ticket", "observation_unavailable", () => f.Run("focus", new { revision, element = 2 }, LocalSlot));
        Require(LocalAuthorize(f).GetProperty("expiresUtc").GetDateTimeOffset() == until, "A stale observation renewed consent.");
        var fresh = f.Run("observe", slot: LocalSlot);
        Require(fresh.GetProperty("revision").GetInt32() > revision, "A fresh observation was not possible on the original grant.");
        f.Time.Advance(240);
        ExpectFailure("invalid_ticket", "grant_unavailable", () => LocalAuthorize(f));
        ExpectFailure("invalid_ticket", "grant_unavailable", () => f.Run("observe", slot: LocalSlot));
        Require(f.Desktop.Prompts == 1 && f.Desktop.Sent.Count == 1, "Reused approval prompted or repeated an action.");
    }

    private static void Initiators()
    {
        foreach (var access in new[] { "read", "control" })
        {
            var form = new ConsentForm();
            foreach (var consent in new[] { null, form })
            {
                using var f = new Fixture { Consent = consent };
                f.Desktop.UserConsents = false;
                f.Run("windows", slot: LocalSlot);
                var grant = f.Run("authorize", new { window = f.Desktop.Window.Id, access, initiator = "user", then = "none" }, LocalSlot);
                Require(Text(grant, "access") == access && f.Desktop.Prompts == 0 && form.Windows == 0 &&
                    f.Indicator.Starts == (access == "control" ? 1 : 0), "A user request prompted, or lost its border.");
                f.Run("revoke", slot: LocalSlot);
                f.Run("apps", slot: LocalSlot);
                f.Run("launch", new { app = f.Desktop.App.Id, initiator = "user" }, LocalSlot);
                Require(f.Desktop.Launches == 1 && f.Desktop.Prompts == 0 && form.Launches == 0, "A user launch prompted.");
            }
        }
        foreach (var agent in new[] { true, false })
        {
            using var f = new Fixture();
            f.Desktop.UserConsents = false;
            var window = f.Desktop.Window.Id;
            f.Run("windows", slot: LocalSlot);
            Reject("denied", () => f.Run("authorize", agent ? new { window, access = "read", initiator = "agent" }
                : (object)new { window, access = "read" }, LocalSlot));
            var app = f.Desktop.App.Id;
            f.Run("apps", slot: LocalSlot);
            Reject("denied", () => f.Run("launch", agent ? new { app, initiator = "agent" } : (object)new { app }, LocalSlot));
            Require(f.Desktop.Prompts == 2 && f.Desktop.Launches == 0, "An agent request skipped the prompt.");
        }
        foreach (var value in new object[] { "User", "", "me", true, 1 })
            Reject("bad_request", () => Command.Parse("authorize",
                JsonSerializer.SerializeToUtf8Bytes(new { window = 31, access = "read", initiator = value }), local: true));
        Reject("bad_request", () => Command.Parse("observe",
            JsonSerializer.SerializeToUtf8Bytes(new { initiator = "user" }), local: true));

        // Skipping the prompt must not skip target checks.
        using var guarded = new Fixture();
        guarded.Run("windows", slot: LocalSlot);
        guarded.Desktop.Window = guarded.Desktop.Window with { Title = "身份验证" };
        Reject("protected", () => guarded.Run("authorize",
            new { window = guarded.Desktop.Window.Id, access = "control", initiator = "user" }, LocalSlot));
        Require(guarded.Indicator.Starts == 0, "A protected window was authorized.");
    }

    private static void ReuseRefusals()
    {
        using (var read = new Fixture())
        {
            LocalStart(read, "read");
            ExpectFailure("invalid_ticket", "scope_mismatch", () => LocalAuthorize(read));
            Require(LocalAuthorize(read, "read").GetProperty("reused").GetBoolean(), "A read grant was not reusable.");
            read.Run("revoke", slot: LocalSlot);
            ExpectFailure("invalid_ticket", "grant_unavailable", () => LocalAuthorize(read, "read"));
            Require(read.Desktop.Prompts == 1, "A revoked grant caused an automatic prompt.");
        }
        using (var denied = new Fixture())
        {
            denied.Desktop.UserConsents = false;
            Reject("denied", () => LocalStart(denied));
            ExpectFailure("invalid_ticket", "grant_unavailable", () => LocalAuthorize(denied));
            Require(denied.Desktop.Prompts == 1, "User denial was retried.");
        }
        using (var missing = new Fixture())
        {
            LocalStart(missing);
            using (var relay = missing.Store().OpenRelay(LocalSlot, "windows"))
            {
                var key = relay.Bind(new Command("windows")).Token;
                missing.Store().Revoke(key);
            }
            ExpectFailure("invalid_ticket", "grant_unavailable", () => missing.Run("windows", slot: LocalSlot));
            ExpectFailure("invalid_ticket", "grant_unavailable", () => LocalAuthorize(missing));
            Require(missing.Desktop.Listings == 1 && missing.Desktop.Prompts == 1, "Relay entry was trusted without its grant.");
        }

        static void Invalid(Action<FakeDesktop> change, string error, string reason)
        {
            using var f = new Fixture();
            LocalStart(f);
            change(f.Desktop);
            ExpectFailure(error, reason, () => LocalAuthorize(f));
            ExpectFailure("interrupted", "task_stopped", () => f.Run("windows", slot: LocalSlot));
            f.Run("revoke", slot: LocalSlot);
            Require(f.Desktop.Prompts == 1 && f.Desktop.Listings == 1 && f.Desktop.Inspections == 0,
                "An invalid task prompted again or read content.");
        }
        Invalid(d => d.Window = d.Window with { StartedUtcTicks = d.Window.StartedUtcTicks + 1 }, "changed", "window_identity_changed");
        Invalid(d => d.ThreadId++, "changed", "window_identity_changed");
        Invalid(d => d.ClassName = "OtherWindow", "changed", "window_identity_changed");
        Invalid(d => d.Window = d.Window with { Title = "身份验证" }, "protected", "window_policy");
    }

    private static void SystemDialogs()
    {
        var info = FakeDesktop.DefaultWindow;
        LiveWindow Dialog(bool opens, string type = "#32770") => new(info, new Target(Identity.Of(info), 34, type,
            Path.Combine(AppContext.BaseDirectory, info.App), opens));
        Policy.CheckWindow(Dialog(true));
        ExpectFailure("protected", "window_policy", () => Policy.CheckWindow(Dialog(false)));
        ExpectFailure("protected", "window_policy", () => Policy.CheckWindow(Dialog(true, "ConsoleWindowClass")));
        ExpectFailure("protected", "window_policy", () =>
            Policy.CheckWindow(Dialog(true) with { Info = info with { Title = "Windows 安全中心" } }));
    }

    private static void Menus()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        LocalStart(f);
        int Revision(bool screenshot = false) => f.Run("observe", new { screenshot }, LocalSlot).GetProperty("revision").GetInt32();
        // The menu hangs over the window's right edge (-1210).
        d.MenuItem = new Control(new Node(4, 1, "MenuItem", "粘贴(P)", "", new Bounds(-1230, 300, 120, 30),
            true, false, false, false, "invoke", false, false, null, null), "paste", "", null, InMenu: true);
        d.Input = d.Input with { Menu = true };
        d.Position = new Pixel(-1300, 430);
        ExpectFailure("busy", "menu_open", () => f.Run("key", new { revision = Revision(), element = 3, key = "Ctrl+V" }, LocalSlot));
        ExpectFailure("busy", "menu_open", () => f.Run("type", new { revision = Revision(), element = 3, text = "x" }, LocalSlot));
        ExpectFailure("busy", "menu_open", () => f.Run("click", new { revision = Revision(), element = 2 }, LocalSlot));
        ExpectFailure("busy", "menu_open", () => f.Run("secondary", new { revision = Revision(), element = 4 }, LocalSlot));
        Require(d.Sent.Count == 0 && d.Events.All(e => e.Kind is not ("move" or "right-down")), "Input was sent past an open menu.");
        // A coordinate cannot see the menu, which is not in the picture, so it must not hit it.
        Reject("obscured", () => f.Run("click-at", new { revision = Revision(true), x = -1220 - d.Frame.X, y = 315 - d.Frame.Y }, LocalSlot));
        var paste = d.MenuItem;
        d.MenuItem = paste with { View = paste.View with { Role = "ListItem", Name = "Visa 1234" } };
        Reject("obscured", () => f.Run("click", new { revision = Revision(), element = 4 }, LocalSlot));
        d.MenuItem = paste;
        f.Run("click", new { revision = Revision(), element = 4 }, LocalSlot);
        Require(d.Sent.Single().Element?.Runtime == "paste" && Inner(paste.View.Bounds!.Value).Contains(d.Position), "The menu item was not clicked once.");
        // The same item with a real press at a random point, while ordinary controls behind it and mixed fields are refused.
        foreach (var bad in new object[] { new { revision = 1, element = 4, x = 1, y = 1 }, new { revision = 1, element = 0 }, new { revision = 1 } })
            Reject("bad_request", () => f.Run("click-at", bad, LocalSlot));
        Reject("busy", () => f.Run("click-at", new { revision = Revision(), element = 2 }, LocalSlot));
        d.MenuItem = paste with { View = paste.View with { Role = "ListItem", Name = "Visa 1234" } };
        Reject("obscured", () => f.Run("click-at", new { revision = Revision(), element = 4 }, LocalSlot));
        d.MenuItem = paste;
        Require(!d.Events.Any(e => e.Kind == "left-down"), "A refused menu click pressed the button.");
        d.Position = new Pixel(-1300, 430);
        d.Events.Clear();
        f.Run("click-at", new { revision = Revision(), element = 4 }, LocalSlot);
        var press = d.Events.Where(e => e.Kind is not ("move" or "hit-test")).ToArray();
        Require(press is [{ Kind: "left-down" }, { Kind: "left-up" }] && press[1].AtMs - press[0].AtMs is >= 66 and <= 134 &&
            Inner(paste.View.Bounds!.Value).Contains(press[0].Position) && press[0].Position == press[1].Position && d.Sent.Count == 1,
            "The menu item did not get exactly one real click.");
        // The menu closes, and the keyboard works again under the same grant.
        d.MenuItem = null;
        d.Input = d.Input with { Menu = false };
        f.Run("click-at", new { revision = Revision(), element = 2 }, LocalSlot);
        f.Run("key", new { revision = Revision(), element = 3, key = "Ctrl+V" }, LocalSlot);
        Require(d.Sent.Count == 2 && d.Prompts == 1 && f.Indicator.Starts == 1, "An open menu ended or replaced the grant.");
        Require(Policy.HideMenuItem("导入密码") && !Policy.HideMenuItem("粘贴(P) Ctrl+V"), "The wrong menu entry was hidden.");
        f.Run("revoke", slot: LocalSlot);
    }

    private static void Combinations()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        LocalStart(f);
        int Revision() => f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
        (long AtMs, NativeInput.Keyboard Key)[] Send(string name, string value)
        {
            d.KeyEvents.Clear();
            f.Run(name, name == "key" ? new { revision = Revision(), element = 3, key = value } : new { revision = Revision(), element = 3, text = value }, LocalSlot);
            return d.KeyEvents.ToArray();
        }
        static string Trace(IEnumerable<(long, NativeInput.Keyboard Key)> events) => string.Join(' ', events
            .Select(e => $"{((e.Key.Flags & 2) != 0 ? "-" : "+")}{e.Key.Vk:X}{((e.Key.Flags & 1) != 0 ? "e" : "")}"));
        Require(Trace(Send("key", "Ctrl+C")) == "+11 +43 -43 -11" && Trace(Send("key", "Ctrl+V")) == "+11 +56 -56 -11", "Wrong copy or paste keys.");
        Require(Trace(Send("key", "Ctrl+Shift+Left")) == "+11 +10 +25e -25e -10 -11" && Trace(Send("key", "Enter")) == "+D -D", "Wrong key order or flags.");
        // Set 1 scan codes: Ctrl 1D, C 2E, Enter 1C, Left 4B with the extended flag.
        Require(Send("key", "Ctrl+C").Select(e => (int)e.Key.Scan).SequenceEqual([0x1D, 0x2E, 0x2E, 0x1D]) &&
            Send("key", "Enter")[0].Key.Scan == 0x1C && Send("key", "Left")[0].Key is { Scan: 0x4B, Flags: 1 }, "Wrong scan codes.");
        var holds = new List<long>();
        foreach (var key in NativeInput.Keys.Keys)
        {
            var events = Send("key", key);
            Require(events.Length % 2 == 0 && events.GroupBy(e => e.Key.Vk).All(g => g.Count() == 2 && (g.Last().Key.Flags & 2) != 0) &&
                events.All(e => e.Key.Scan != 0), $"{key} was left held or has no scan code.");
            holds.Add(events[events.Length / 2].AtMs - events[events.Length / 2 - 1].AtMs);
        }
        for (var i = 0; i < 3; i++)
            holds.AddRange(Send("type", "abc123中文xyz").Chunk(2).Select(pair => pair[1].AtMs - pair[0].AtMs));
        Require(holds.Min() >= 100 && holds.Max() <= 200 && holds.Average() is > 140 and < 160 && holds.Distinct().Count() > 20,
            "Keys were not held for about 150 ms.");
        Console.WriteLine($"  {holds.Count} keys held {holds.Min()}–{holds.Max()} ms, mean {holds.Average():F0} ms.");

        // The focus moves away after two characters: stop there, release everything, keep the grant.
        var revision = Revision();
        d.KeyEvents.Clear();
        d.AfterKey = () => d.Focused = d.KeyEvents.Count < 4;
        ExpectFailure("changed", "partly_typed", () => f.Run("type", new { revision, element = 3, text = "abcd" }, LocalSlot));
        d.AfterKey = null;
        d.Focused = true;
        Require(Trace(d.KeyEvents) == "+41 -41 +42 -42" && f.Indicator.Running, "Typing went on after the focus moved, or ended the grant.");
        // Esc while Ctrl is held does not reach the hotkey. It must still release the keys and end control.
        revision = Revision();
        d.KeyEvents.Clear();
        d.AfterKey = () => d.EscapeDown = d.KeyEvents.Count >= 2;
        ExpectFailure("interrupted", "control_stopped", () => f.Run("key", new { revision, element = 3, key = "Ctrl+V" }, LocalSlot));
        Require(Trace(d.KeyEvents) == "+11 +56 -56 -11" && !f.Indicator.Running, "Esc during a combination left a key held or control active.");
        f.Run("revoke", slot: LocalSlot);
        var clicks = Enumerable.Range(0, 200).Select(seed => KeyGesture.Around(new Random(seed), KeyGesture.MouseHoldMs)).ToArray();
        Require(clicks.Min() >= 66 && clicks.Max() <= 134 && clicks.Average() is > 97 and < 103 && clicks.Distinct().Count() > 8, "Wrong mouse hold spread.");
        foreach (var key in new[] { "Ctrl+W", "Ctrl+Shift+I", "Ctrl+Esc", "Alt+F4", "Alt+Tab", "Win+V", "ctrl+c", "Ctrl+", "V+Ctrl" })
            Reject("bad_request", () => Command.Parse("key", JsonSerializer.SerializeToUtf8Bytes(
                new { revision = 1, element = 3, key }), local: true));
    }

    private static void FocusChain()
    {
        static Control Item(int id, int parent, bool focused) => new(new Node(id, parent, "Pane", "", "",
            null, true, false, false, focused, null, false, false, null, null), id.ToString(), "", null);
        List<Control> nodes = [Item(1, 0, true), Item(2, 1, true), Item(3, 2, false), Item(4, 3, true), Item(5, 2, false)];
        UiaTree.InnerFocus(nodes);
        Require(nodes.Where(c => c.View.Focused).Select(c => c.View.Id).SequenceEqual([4]), "Focus was not kept on the innermost control.");
        nodes = [Item(1, 0, true), Item(2, 1, true), Item(3, 1, true)];
        UiaTree.InnerFocus(nodes);
        Require(nodes.Count(c => c.View.Focused) == 2, "Contradictory focus in separate branches was hidden.");
    }

    private static void UsefulControls()
    {
        static Control Item(int id, int parent, string name, string? click = null) => new(new Node(id, parent, "Pane", name, "",
            null, true, false, false, false, click, false, false, null, null), id.ToString(), "", null);
        var tree = new Tree([Item(1, 0, ""), Item(2, 1, ""), Item(3, 2, ""), Item(4, 3, "标题"), Item(5, 2, "", "invoke")], false);
        Require(tree.Useful().Select(n => (n.Id, n.Parent)).SequenceEqual([(1, 0), (4, 1), (5, 1)]),
            "Layout boxes were listed, or a control lost its ancestor.");
    }

    private static void SharedControl()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        var until = Text(LocalStart(f), "expiresUtc");
        int Revision() => f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
        void Click(int revision) => f.Run("click", new { revision, element = 2 }, LocalSlot);

        // Reading and status work while the user holds a button.
        d.Input = d.Input with { Busy = true };
        var revision = Revision();
        Require(LocalAuthorize(f).GetProperty("reused").GetBoolean(), "User input ended the grant.");
        ExpectFailure("busy", "input_held", () => Click(revision));
        Require(d.Sent.Count == 0 && f.Indicator.Running, "Sent input with a held key, or ended control.");
        d.Input = d.Input with { Busy = false };

        // A brief hold only delays the action.
        revision = Revision();
        d.Input = d.Input with { Busy = true };
        var polls = 0;
        d.BeforeState = () =>
        {
            if (++polls == 3)
                d.Input = d.Input with { Busy = false };
        };
        Click(revision);
        d.BeforeState = null;
        Require(d.Sent.Count == 1, "A released key still blocked the action.");

        // The user nudges the cursor on the way: carry on and click once.
        d.Position = new Pixel(-1300, 430);
        var nudged = false;
        d.AfterEvent = e =>
        {
            if (e.Kind == "move" && !nudged)
            {
                nudged = true;
                d.Position = new Pixel(-1350, 300);
            }
        };
        Click(Revision());
        Require(nudged && d.Sent.Count == 2, "A cursor nudge stopped the action or repeated it.");

        // The user drags the window during a screenshot, or changes the target while the action is on its way.
        d.DuringCapture = () =>
        {
            d.Window = d.Window with { X = d.Window.X + 1 };
            throw new InvalidOperationException("moved");
        };
        Reject("changed", () => f.Run("observe", new { screenshot = true }, LocalSlot));
        d.DuringCapture = null;
        d.Window = d.Window with { X = d.Window.X - 1 };
        d.Position = new Pixel(-1300, 430);
        var moved = false;
        d.AfterEvent = e =>
        {
            if (e.Kind == "move" && !moved)
            {
                moved = true;
                d.Position = new Pixel(-1350, 300);
                d.Button = d.Button with { ContentHash = "changed by the user" };
            }
        };
        revision = Revision();
        Reject("changed", () => Click(revision));
        Require(d.Sent.Count == 2, "Clicked on a page the user had changed.");

        // The user never stops moving: the action does not wait for that.
        d.Position = new Pixel(-1300, 430);
        d.AfterEvent = null;
        d.BeforeState = () => d.Position = d.Position with { X = d.Position.X == -1300 ? -1301 : -1300 };
        revision = Revision();
        Click(revision);
        d.BeforeState = null;
        // A cursor that cannot be placed at all, for example because another program confines it, refuses this action only.
        d.AfterEvent = e =>
        {
            if (e.Kind == "move")
                d.Position = new Pixel(-1300, 430);
        };
        revision = Revision();
        ExpectFailure("busy", "pointer_moved", () => Click(revision));
        d.AfterEvent = null;

        // Working in another window refuses the action without ending control.
        revision = Revision();
        d.Input = d.Input with { Foreground = 900, Focus = 0 };
        Reject("changed", () => Click(revision));
        d.Input = d.Input with { Foreground = d.Window.Id, Focus = 39 };
        d.Position = new Pixel(-1300, 430);
        Click(Revision());
        Require(d.Sent.Count == 4 && d.Prompts == 1 && f.Indicator.Starts == 1 && f.Indicator.Running &&
            Text(LocalAuthorize(f), "expiresUtc") == until, "Shared control lost or replaced the grant.");

        // Esc while an action waits for the user stops control instead of reporting busy.
        revision = Revision();
        d.Input = d.Input with { Busy = true };
        d.BeforeState = () => f.Indicator.Stop(f.Indicator.LastId!);
        ExpectFailure("interrupted", "control_stopped", () => Click(revision));
        d.BeforeState = null;
        f.Run("revoke", slot: LocalSlot);

        // An expired grant is cleared by revoke; the same task can then be selected again.
        using var late = new Fixture();
        LocalStart(late);
        // Later commands refresh the state files, so cleanup has not removed them when the grant expires.
        foreach (var file in Directory.EnumerateFiles(late.Root))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(120));
        late.Time.Advance(301);
        ExpectFailure("invalid_ticket", "grant_unavailable", () => late.Run("windows", slot: LocalSlot));
        late.Run("revoke", slot: LocalSlot);
        Require(!late.Run("windows", slot: LocalSlot).GetProperty("authorized").GetBoolean(), "An expired task could not be selected again.");
    }

    private static void Reasons()
    {
        const string sensitive = @"C:\private\DoNotEcho 登录 password 1234";
        static void Safe(Failure failure)
        {
            var response = JsonSerializer.Serialize(failure, Program.Json);
            Require(!response.Contains("DoNotEcho") && !response.Contains("登录") && !response.Contains("password") &&
                !response.Contains("1234") && !response.Contains(@"C:") && response.Contains("\"reason\""),
                "Diagnostics leaked provider data or omitted the reason.");
        }
        Safe(ExpectFailure("protected", "sensitive_control", () => Policy.CheckControl(true, true, sensitive)));
        Safe(ExpectFailure("protected", "edit_protection_unknown", () => Policy.CheckControl(null, true, "")));
        Safe(ExpectFailure("protected", "sensitive_label", () => Policy.CheckLabel(sensitive)));
        var denied = Program.Describe(new UnauthorizedAccessException(sensitive));
        Require(denied is { Error: "protected", Reason: "system_permission" }, "System access error misclassified.");
        Safe(denied);
        foreach (var ex in new Exception[] { new UnauthorizedAccessException(sensitive), new COMException(sensitive),
            new InvalidOperationException(sensitive), new TimeoutException(sensitive), new Exception(sensitive) })
            Safe(Program.Describe(ex));
        using var f = new Fixture();
        LocalStart(f);
        f.Desktop.BeforeInspect = () => Policy.CheckLabel(sensitive);
        Safe(ExpectFailure("protected", "sensitive_label", () => f.Run("observe", new { screenshot = true }, LocalSlot)));
        ExpectFailure("interrupted", "task_stopped", () => LocalAuthorize(f));
        Require(f.Desktop.Inspections == 1 && f.Desktop.Prompts == 1 && f.Desktop.Captures == 0, "Retried a protected task.");
        f.Run("revoke", slot: LocalSlot);
    }
}
