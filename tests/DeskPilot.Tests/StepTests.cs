using System.Text.Json;

namespace DeskPilot.Tests;

internal static partial class Checks
{
    private static Control Item(int id, string name, string role = "ListItem", string? click = "select", int y = 270, int parent = 1) =>
        new(new Node(id, parent, role, name, "", new Bounds(-1590, y, 160, 30), true, false, false, false, click, false, false, null, null),
            "item-" + id, "content-" + id, null);

    private static int Start(Fixture f)
    {
        LocalStart(f);
        return f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
    }

    private static JsonElement Send(Fixture f, int revision, params object[] steps) =>
        f.Run("steps", new { revision, steps }, LocalSlot);

    private static string Reason(JsonElement result) => Text(result.GetProperty("stopped"), "reason");

    private static void StepSequence()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        var revision = Start(f);
        var clicks = 0;
        d.AfterEvent = e =>
        {
            if (e.Kind != "left-up")
                return;
            // The first click opens a list whose entries hold a text of the same name, like a web page.
            if (++clicks == 1)
                d.Extra.AddRange([Item(4, "科技"), Item(5, "科技", "Text", null, parent: 4), Item(6, "生活", y: 310)]);
            else
                d.Extra.Clear();
        };
        var result = Send(f, revision,
            new Dictionary<string, object> { ["do"] = "set-value", ["element"] = 3, ["text"] = "标题" },
            new Dictionary<string, object> { ["do"] = "click-at", ["element"] = 2 },
            new Dictionary<string, object> { ["do"] = "wait", ["name"] = "科技" },
            new Dictionary<string, object> { ["do"] = "click-at", ["name"] = "科技" },
            new Dictionary<string, object> { ["do"] = "wait", ["name"] = "科技", ["gone"] = true },
            new Dictionary<string, object> { ["do"] = "key", ["element"] = 3, ["key"] = "Ctrl+A" });
        Require(result.GetProperty("done").GetInt32() == 6 && result.GetProperty("total").GetInt32() == 6 &&
            !result.TryGetProperty("stopped", out _) && clicks == 2, "The steps did not all run.");
        Require(d.Sent.Select(p => p.Command.Name).SequenceEqual(["set-value", "key"]) &&
            d.Events.Where(e => e.Kind == "left-down").Last().Position is var p && Item(4, "").View.Bounds!.Value.Contains(p),
            "A step used the wrong control or order.");
        var next = result.GetProperty("after").GetProperty("revision").GetInt32();
        Require(next == revision + 1 && result.GetProperty("settled").GetBoolean(), "No usable observation followed.");
        ExpectFailure("invalid_ticket", "observation_unavailable", () => Send(f, revision, Wait(5)));
        f.Run("move", new { revision = next, element = 2 }, LocalSlot);
    }

    private static Dictionary<string, object> Do(string verb, int element) => new() { ["do"] = verb, ["element"] = element };
    private static Dictionary<string, object> Wait(int ms) => new() { ["do"] = "wait", ["ms"] = ms };

    private static void StepsNeedOwnCall()
    {
        void Refused(Action<FakeDesktop> prepare, Dictionary<string, object> step, bool expected = true)
        {
            using var f = new Fixture();
            prepare(f.Desktop);
            var revision = Start(f);
            var result = Send(f, revision, Wait(5), step);
            Require(result.GetProperty("done").GetInt32() == (expected ? 1 : 2) && (!expected || Reason(result) == "needs_own_call" &&
                f.Desktop.Sent.Count == 0 && f.Desktop.Events.All(e => e.Kind != "left-down")),
                "A step with possible outside effects was handled wrongly.");
            if (!expected)
                return;
            // On its own, with the new revision, it goes through.
            Require(Send(f, result.GetProperty("after").GetProperty("revision").GetInt32(), step).GetProperty("done").GetInt32() == 1, "The single action was refused.");
        }

        static Action<FakeDesktop> Named(string name) => d => d.Button = d.Button with { View = d.Button.View with { Name = name, AutomationId = "" } };
        foreach (var name in new[] { "发布", "发送消息", "Delete all", "Submit", "确认订单", "" })
            Refused(Named(name), Do("click-at", 2));
        // An identifier tells the agent nothing about what the button does.
        Refused(d => d.Button = d.Button with { View = d.Button.View with { Name = "", AutomationId = "button42" } }, Do("click-at", 2));
        Refused(Named("下一步"), Do("click-at", 2), expected: false);
        // The words may be on the button around a text, or on a text inside an unnamed button.
        Refused(d => { Named("发布")(d); d.Extra.Add(Item(4, "立即", "Text", null, parent: 2)); }, new() { ["do"] = "click-at", ["name"] = "立即" });
        Refused(d => { Named("")(d); d.Extra.Add(Item(4, "发布", "Text", null, parent: 2)); }, Do("click-at", 2));
        Refused(d => { Named("")(d); d.Extra.Add(Item(4, "展开", "Text", null, parent: 2)); }, Do("click-at", 2), expected: false);
        // A page title is not a label.
        Refused(d => { d.Extra.Add(Item(4, "发布笔记", "Document", null)); d.Extra.Add(Item(5, "正文", "Text", null, parent: 4)); },
            new() { ["do"] = "click-at", ["name"] = "正文" }, expected: false);
        Refused(_ => { }, new() { ["do"] = "key", ["element"] = 3, ["key"] = "Enter" });
        Refused(d => d.Edit = d.Edit with { View = d.Edit.View with { Name = "搜索" } }, new() { ["do"] = "key", ["element"] = 3, ["key"] = "Enter" }, expected: false);
    }

    private static void StepsStop()
    {
        static Dictionary<string, object> Fill() => new() { ["do"] = "set-value", ["element"] = 3, ["text"] = "新" };
        using (var f = new Fixture())
        {
            // The user types into the field while the first step runs.
            var revision = Start(f);
            f.Desktop.AfterEvent = e => f.Desktop.Edit = e.Kind == "left-up" ? f.Desktop.Edit with { ContentHash = "typed by the user" } : f.Desktop.Edit;
            var result = Send(f, revision, Do("click-at", 2), Fill(), Do("click-at", 2));
            Require(result.GetProperty("done").GetInt32() == 1 && Reason(result) == "target_changed" && f.Desktop.Sent.Count == 0 &&
                result.GetProperty("after").GetProperty("ok").GetBoolean(), "The user's text was overwritten.");
        }
        using (var f = new Fixture())
        {
            // What an earlier step changed itself may be used again.
            var revision = Start(f);
            var result = Send(f, revision, Do("click-at", 3), Fill(), Fill());
            Require(result.GetProperty("done").GetInt32() == 3, "A field could not be filled twice.");
        }
        foreach (var next in new[] { Fill(), new() { ["do"] = "key", ["element"] = 3, ["key"] = "Ctrl+V" } })
        {
            // Clicking into a field does not make what the user types there next this tool's own.
            using var f = new Fixture();
            var revision = Start(f);
            f.Desktop.AfterEvent = e => f.Desktop.Edit = e.Kind == "left-up" ? f.Desktop.Edit with { ContentHash = "typed by the user" } : f.Desktop.Edit;
            var result = Send(f, revision, Do("click-at", 3), next);
            Require(result.GetProperty("done").GetInt32() == 1 && Reason(result) == "target_changed" && f.Desktop.Sent.Count == 0, "Text typed after the click was changed.");
        }
        using (var f = new Fixture())
        {
            // A delete button covers the entry, or appears on it once the cursor is there.
            var revision = Start(f);
            var delete = Item(5, "删除", "Button", "invoke", parent: 4);
            f.Desktop.Extra.AddRange([Item(4, "草稿"), delete]);
            var step = new Dictionary<string, object> { ["do"] = "click-at", ["name"] = "草稿" };
            Require(Reason(Send(f, revision, step)) == "covered_by_child", "An entry was clicked through its delete button.");
            f.Desktop.Extra.Remove(delete);
            f.Desktop.AfterEvent = e =>
            {
                if (e.Kind == "move" && f.Desktop.Extra.Count == 1 && f.Desktop.Extra[0].View.Bounds!.Value.Contains(e.Position))
                    f.Desktop.Extra.Add(delete);
            };
            revision = f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
            Require(Reason(Send(f, revision, step)) == "covered_by_child" && f.Desktop.Events.All(e => e.Kind != "left-down"), "A button that appeared under the cursor was pressed.");
        }
        using (var f = new Fixture())
        {
            // Two different things of one name, although only one says it can be used. A label beside its field is no second one.
            var revision = Start(f);
            f.Desktop.Extra.AddRange([Item(4, "打开"), Item(5, "打开", "Text", null, y: 320)]);
            Require(Reason(Send(f, revision, new Dictionary<string, object> { ["do"] = "click-at", ["name"] = "打开" })) == "ambiguous", "Chose between two different controls.");
            f.Desktop.Extra.Clear();
            f.Desktop.Extra.Add(Item(4, "输入", "Text", null, y: 320));
            revision = f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
            Require(Send(f, revision, new Dictionary<string, object> { ["do"] = "click-at", ["name"] = "输入" }).GetProperty("done").GetInt32() == 1, "A label hid its field.");
        }
        using (var f = new Fixture())
        {
            // A wait that fails has sent nothing, whatever the step before it did. A cut list proves nothing.
            var revision = Start(f);
            var result = Send(f, revision, Do("click-at", 2), new Dictionary<string, object> { ["do"] = "wait", ["name"] = "没有", ["ms"] = 5 });
            Require(result.GetProperty("done").GetInt32() == 1 && !result.GetProperty("stopped").GetProperty("partly").GetBoolean(), "The wait was said to have sent something.");
            revision = result.GetProperty("after").GetProperty("revision").GetInt32();
            f.Desktop.Truncated = true;
            Require(Reason(Send(f, revision, new Dictionary<string, object> { ["do"] = "wait", ["name"] = "没有", ["gone"] = true, ["ms"] = 5 })) == "still_there", "An incomplete list was taken as proof.");
        }
        using (var f = new Fixture())
        {
            var revision = Start(f);
            f.Desktop.Extra.AddRange([Item(4, "同名"), Item(5, "同名", y: 320)]);
            Require(Reason(Send(f, revision, new Dictionary<string, object> { ["do"] = "click-at", ["name"] = "同名" })) == "ambiguous", "Picked one of two.");
            revision = f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
            Require(Reason(Send(f, revision, new Dictionary<string, object> { ["do"] = "click-at", ["name"] = "没有" })) == "not_found", "Found nothing, but went on.");
            revision = f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
            f.Desktop.Button = f.Desktop.Button with { Runtime = "another button" };
            Require(Reason(Send(f, revision, Wait(5), Do("click-at", 2))) == "changed" && f.Desktop.Events.All(e => e.Kind != "left-down"), "A replaced control was clicked.");
        }
        using (var f = new Fixture())
        {
            var revision = Start(f);
            f.Desktop.AfterEvent = e =>
            {
                if (e.Kind == "left-up")
                    f.Desktop.Input = f.Desktop.Input with { Foreground = 456, Focus = 0 };
            };
            var result = Send(f, revision, Do("click-at", 2), Do("click-at", 2));
            Require(Reason(result) == "not_foreground" && f.Desktop.Events.Count(e => e.Kind == "left-down") == 1, "Clicked while the user was in another window.");
        }
        using (var f = new Fixture())
        {
            var revision = Start(f);
            f.Desktop.AfterEvent = e =>
            {
                if (e.Kind == "left-up")
                    f.Indicator.Escape();
            };
            try
            {
                Send(f, revision, Do("click-at", 2), Do("click-at", 2));
                throw new InvalidOperationException("Esc did not stop the steps.");
            }
            catch (Refusal refusal) when (refusal.Code == "interrupted")
            {
                Require(refusal.Done == 1 && f.Desktop.Events.Count(e => e.Kind == "left-down") == 1, "Esc stopped too late or lost the count.");
            }
            Reject("interrupted", () => f.Run("observe", slot: LocalSlot));
        }
    }

    private static void ClosedWindow()
    {
        // The first click makes the window go away: the indicator ends, and every call for the window fails.
        static void Leave(Fixture f, bool closed) => f.Desktop.AfterEvent = e =>
        {
            if (e.Kind != "left-up")
                return;
            f.Indicator.Closed = closed;
            f.Indicator.Escape();
            f.Desktop.BeforeState = () => throw new InvalidOperationException("gone");
        };
        using (var f = new Fixture())
        {
            var revision = Start(f);
            Leave(f, closed: true);
            var result = Send(f, revision, Do("click-at", 2));
            Require(result.GetProperty("ok").GetBoolean() && result.GetProperty("done").GetInt32() == 1 &&
                Text(result.GetProperty("after"), "reason") == "window_closed" && !result.TryGetProperty("observeAgain", out _), "A dialog that closed was not reported as closed.");
        }
        foreach (var closed in new[] { true, false })
        {
            using var f = new Fixture();
            var revision = Start(f);
            Leave(f, closed);
            var error = ExpectFailure(closed ? "closed" : "interrupted", closed ? "window_closed" : "control_stopped",
                () => Send(f, revision, Do("click-at", 2), Do("click-at", 2)));
            Require(error.Done == 1 && f.Desktop.Events.Count(e => e.Kind == "left-down") == 1, "Went on after the window was gone, or lost the count.");
            f.Desktop.BeforeState = null;
            Reject("interrupted", () => f.Run("observe", slot: LocalSlot));
        }
        using (var f = new Fixture())
        {
            // The window fails before anyone asks the indicator. Esc still counts as Esc.
            var revision = Start(f);
            f.Desktop.BeforeInspect = () =>
            {
                f.Indicator.Escape();
                throw new InvalidOperationException("gone");
            };
            ExpectFailure("interrupted", "control_stopped", () => f.Run("move", new { revision, element = 2 }, LocalSlot));
        }
    }

    private static void StepRequests()
    {
        foreach (var steps in new[]
        {
            "[]", "{}", "[1]", """[{"do":"click-at"}]""", """[{"do":"click-at","name":" "}]""", """[{"do":"run","element":2}]""", """[{"do":"click-at","element":2,"name":"a"}]""",
            """[{"do":"click-at","x":1,"y":2}]""", """[{"do":"click-at","element":2,"revision":4}]""", """[{"do":"click-at","element":2,"then":"none"}]""",
            """[{"do":"click-at","element":2,"role":"Button"}]""", """[{"do":"key","element":3,"key":"Win+R"}]""", """[{"do":"wait"}]""",
            """[{"do":"wait","ms":999999}]""", """[{"do":"wait","ms":5,"gone":true}]""", """[{"do":"click","element":2}]""",
            """[{"do":"type","element":3,"text":"a\u000db"}]""", """[{"do":"click-at","element":2,"element":3}]""", """[{"do":"activate","element":2}]""",
            "[" + string.Join(',', Enumerable.Repeat("""{"do":"wait","ms":5}""", 9)) + "]"
        })
            Reject("bad_request", () => Command.Parse("steps", System.Text.Encoding.UTF8.GetBytes($$"""{"revision":1,"steps":{{steps}}}"""), local: true));
        var parsed = Command.Parse("steps", """{"revision":1,"steps":[{"do":"click-at","name":"确定","role":"Button"},{"do":"scroll","element":3,"ticks":-2}]}"""u8.ToArray(), local: true);
        Require(parsed is { Then: "controls", Steps: [{ Name: "确定", Role: "Button", Command.Element: 0 }, { Command: { Element: 3, Ticks: -2 } }] } &&
            parsed.Limit > TimeSpan.FromSeconds(30), "The steps were not understood.");
    }

    private static void AfterAction()
    {
        using (var f = new Fixture())
        {
            // One call authorizes and shows the window.
            f.Run("windows", slot: LocalSlot);
            var granted = f.Run("authorize", new { window = f.Desktop.Window.Id, access = "control" }, LocalSlot);
            f.Run("move", new { revision = granted.GetProperty("after").GetProperty("revision").GetInt32(), element = 2 }, LocalSlot);
        }
        using (var f = new Fixture())
        {
            var revision = Start(f);
            var still = f.Run("move", new { revision, element = 2 }, LocalSlot);
            Require(!still.GetProperty("reacted").GetBoolean() && still.GetProperty("settled").GetBoolean() && !still.TryGetProperty("observeAgain", out _),
                "Nothing changed, but a reaction was reported.");
            f.Desktop.AfterEvent = e =>
            {
                if (e.Kind == "left-up")
                    f.Desktop.Extra.Add(Item(4, "新"));
            };
            var clicked = f.Run("click-at", new { revision = still.GetProperty("after").GetProperty("revision").GetInt32(), element = 2, then = "screenshot" }, LocalSlot);
            var after = clicked.GetProperty("after");
            Require(clicked.GetProperty("reacted").GetBoolean() && after.GetProperty("elements").GetArrayLength() == 4 &&
                after.GetProperty("screenshot").ValueKind == JsonValueKind.Object, "The new state was not returned.");
            var none = f.Run("move", new { revision = after.GetProperty("revision").GetInt32(), element = 2, then = "none" }, LocalSlot);
            Require(none.GetProperty("observeAgain").GetBoolean() && !none.TryGetProperty("after", out _), "An observation was made although none was wanted.");
        }
        using (var f = new Fixture())
        {
            var revision = Start(f);
            f.Desktop.AfterEvent = e =>
            {
                if (e.Kind == "left-up")
                    f.Desktop.BeforeInspect = () => throw Refusal.Protected(Protection.SensitiveLabel);
            };
            var result = f.Run("click-at", new { revision, element = 2 }, LocalSlot);
            Require(result.GetProperty("ok").GetBoolean() && Text(result.GetProperty("after"), "reason") == "sensitive_label" &&
                result.GetProperty("observeAgain").GetBoolean(), "The click that opened a protected page was reported wrongly.");
            f.Desktop.BeforeInspect = null;
            Reject("interrupted", () => f.Run("observe", slot: LocalSlot));
        }
    }

    private static void ByElement()
    {
        using var f = new Fixture();
        var revision = Start(f);
        int Next(JsonElement result) => result.GetProperty("after").GetProperty("revision").GetInt32();
        var down = f.Desktop.Events.Count;
        revision = Next(f.Run("click-at", new { revision, element = 3 }, LocalSlot));
        revision = Next(f.Run("scroll", new { revision, element = 3, ticks = -2 }, LocalSlot));
        Require(f.Desktop.Captures == 0 && f.Desktop.Events.Count(e => e.Kind == "left-down") == 1 && f.Desktop.Events.Single(e => e.Kind == "wheel").Wheel == -240 &&
            f.Desktop.Events.Where(e => e.Kind is "left-down" or "wheel").All(e => f.Desktop.Edit.View.Bounds!.Value.Contains(e.Position)), "Missed the control.");
        Reject("unsupported", () => f.Run("click-at", new { revision, element = 1 }, LocalSlot));
        Reject("bad_request", () => f.Run("click-at", new { revision, element = 2, x = 3, y = 4 }, LocalSlot));
    }
}
