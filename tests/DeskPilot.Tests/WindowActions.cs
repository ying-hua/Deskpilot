using System.IO;
using System.Text.Json;
using DeskPilot.Windowing;

namespace DeskPilot.Tests;

internal static partial class Checks
{
    private static void Minimize(FakeDesktop desktop)
    {
        desktop.Window = desktop.Window with { Minimized = true, X = -32000, Y = -32000, Width = 160, Height = 28 };
        desktop.Input = desktop.Input with { Foreground = 567, Focus = 0 };
    }

    private static void Placement()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        Minimize(d);
        LocalStart(f);
        foreach (var fields in new object[] { new { screenshot = true }, new { ocr = true }, new { ocr = true, screenshot = true } })
            ExpectFailure("no_frame", "window_minimized", () => f.Run("observe", fields, LocalSlot));
        var observed = f.Run("observe", slot: LocalSlot);
        var revision = observed.GetProperty("revision").GetInt32();
        Require(Text(observed, "next") == "restore" && observed.GetProperty("window").GetProperty("minimized").GetBoolean() &&
            observed.GetProperty("elements").GetArrayLength() == 0 && d.Operations.Count == 0 && d.Inspections == 0,
            "Minimized observation read content, restored, or omitted the explicit restore step.");
        var restored = f.Run("restore", new { revision }, LocalSlot);
        Require(restored.GetProperty("restored").GetBoolean() && !restored.GetProperty("foreground").GetBoolean() &&
            restored.GetProperty("after").GetProperty("elements").GetArrayLength() == 3 && d.Operations.SequenceEqual(["restore"]),
            "Restore attempted activation or reported the wrong state.");
        ExpectFailure("invalid_ticket", "observation_unavailable", () => f.Run("activate", new { revision }, LocalSlot));
        int Observe() => f.Run("observe", slot: LocalSlot).GetProperty("revision").GetInt32();
        Reject("not_minimized", () => f.Run("restore", new { revision = Observe() }, LocalSlot));
        Reject("not_foreground", () => f.Run("type", new { revision = Observe(), element = 3, text = "不发送" }, LocalSlot));
        var activated = f.Run("activate", new { revision = Observe() }, LocalSlot);
        Require(!activated.GetProperty("restored").GetBoolean() && activated.GetProperty("foreground").GetBoolean() &&
            activated.GetProperty("after").GetProperty("foreground").GetBoolean() && d.Operations.SequenceEqual(["restore", "foreground"]),
            "Activation restored twice or did not report foreground.");
        Reject("already_active", () => f.Run("activate", new { revision = Observe() }, LocalSlot));
        Require(d.Sent.Count == 0 && d.Events.Count == 0 && d.Prompts == 1, "Placement emitted input or reauthorized.");

        using var read = new Fixture();
        Minimize(read.Desktop);
        LocalStart(read, "read");
        var status = read.Run("observe", slot: LocalSlot);
        Require(Text(status, "next") == "user_restore" && status.GetProperty("revision").ValueKind == JsonValueKind.Null,
            "Read-only observation advertised automatic restoration.");
        ExpectFailure("invalid_ticket", "control_required", () => read.Run("restore", new { revision = 1 }, LocalSlot));
        Require(read.Desktop.Operations.Count == 0, "Read-only grant restored a window.");

        using var automaticFocus = new Fixture();
        Minimize(automaticFocus.Desktop);
        automaticFocus.Desktop.DuringRestore = () => automaticFocus.Desktop.Input = new InputState(31, 39, false);
        var result = automaticFocus.Run("activate", new { observation = automaticFocus.Observe(automaticFocus.Authorize()) });
        Require(result.GetProperty("restored").GetBoolean() && result.GetProperty("foreground").GetBoolean() &&
            automaticFocus.Desktop.Operations.SequenceEqual(["restore"]), "Already foreground after restore; unnecessary request.");
    }

    private static void PlacementSafety()
    {
        foreach (var minimized in new[] { true, false })
        {
            using var f = new Fixture();
            var d = f.Desktop;
            if (minimized)
                Minimize(d);
            else
                d.Input = d.Input with { Foreground = 567, Focus = 0 };
            d.AcceptActivation = !minimized;
            d.GainForeground = false;
            var grant = f.Authorize();
            var observation = f.Observe(grant);
            var error = ExpectFailure("activation_denied", "foreground_denied", () => f.Run("activate", new { observation }));
            var json = JsonSerializer.SerializeToElement(error, Program.Json);
            Require(json.GetProperty("restored").GetBoolean() == minimized && !json.GetProperty("foreground").GetBoolean() &&
                d.Operations.Count(op => op == "foreground") == 1, "Foreground denial lost restore status or retried.");
            Reject("invalid_ticket", () => f.Run("activate", new { observation }));
            f.Observe(grant);
            Require(d.Sent.Count == 0 && d.Events.Count == 0, "Input was sent after a foreground denial.");
        }

        using (var stale = new Fixture())
        {
            var observation = stale.Observe(stale.Authorize());
            Minimize(stale.Desktop);
            Reject("changed", () => stale.Run("activate", new { observation }));
            Require(stale.Desktop.Operations.Count == 0, "A new minimization triggered automatic restoration.");
        }
        foreach (var reason in new[] { "identity", "minimized", "expiry", "revoked", "sensitive", "foreground" })
        {
            using var f = new Fixture();
            var d = f.Desktop;
            Minimize(d);
            var grant = f.Authorize();
            var observation = f.Observe(grant);
            d.DuringRestore = () =>
            {
                switch (reason)
                {
                    case "identity": d.ThreadId++; break;
                    case "minimized": Minimize(d); break;
                    case "expiry": f.Time.Advance(46); break;
                    case "revoked": f.Run("revoke", new { grant }); break;
                    case "sensitive": d.BeforeInspect = () => Policy.CheckControl(true, true, ""); break;
                    case "foreground": d.Input = d.Input with { Foreground = 888 }; break;
                }
            };
            var code = reason switch
            {
                "expiry" or "revoked" => "invalid_ticket",
                "sensitive" => "protected",
                _ => "changed"
            };
            Reject(code, () => f.Run("activate", new { observation }));
            Require(d.Operations.SequenceEqual(["restore"]) && d.Sent.Count == 0 && d.Events.Count == 0,
                "A restored window changed before activation but the request continued.");
        }
        using var shared = new Fixture();
        Minimize(shared.Desktop);
        shared.Desktop.DuringRestore = shared.Desktop.DuringActivation = () => shared.Desktop.Input = shared.Desktop.Input with { Busy = true };
        shared.Run("activate", new { observation = shared.Observe(shared.Authorize()) });
        Require(shared.Desktop.Operations.SequenceEqual(["restore", "foreground"]), "User input blocked activation or repeated it.");
    }

    private static void UserActivation()
    {
        (int Revision, FakeDesktop Desktop) Behind(Fixture f, bool minimized = false)
        {
            f.Run("windows", slot: LocalSlot);
            if (minimized)
                Minimize(f.Desktop);
            else
                f.Desktop.Input = f.Desktop.Input with { Foreground = 567, Focus = 0 };
            var granted = f.Run("authorize", new { window = f.Desktop.Window.Id, access = "control", initiator = "user" }, LocalSlot);
            return (granted.GetProperty("after").GetProperty("revision").GetInt32(), f.Desktop);
        }
        foreach (var minimized in new[] { false, true })
        {
            // The user is still typing, and changes windows, while the tool waits.
            using var f = new Fixture();
            var (revision, d) = Behind(f, minimized);
            var looks = 0;
            d.Idle = () =>
            {
                if (++looks == 3)
                    d.Input = d.Input with { Foreground = 888 };
                Require(!d.Operations.Contains("insist"), "Took the foreground while the user was typing.");
                return looks < 6 ? 200 : 1200;
            };
            var result = f.Run("activate", new { revision }, LocalSlot);
            Require(looks == 6 && d.Operations.SequenceEqual(minimized ? ["restore", "insist"] : ["insist"]) &&
                result.GetProperty("foreground").GetBoolean() && result.GetProperty("after").GetProperty("foreground").GetBoolean(), "Did not wait or did not activate.");
        }
        using (var f = new Fixture())
        {
            var (revision, d) = Behind(f);
            d.Idle = () => 0;
            ExpectFailure("activation_denied", "user_active", () => f.Run("activate", new { revision }, LocalSlot));
            Require(d.Operations.Count == 0, "Interrupted a user who never paused.");
            f.Run("observe", slot: LocalSlot);
        }
        using (var f = new Fixture())
        {
            var (revision, d) = Behind(f);
            d.Idle = () =>
            {
                d.Input = d.Input with { Foreground = d.Window.Id, Focus = 39 };
                return 1200;
            };
            Require(f.Run("activate", new { revision }, LocalSlot).GetProperty("foreground").GetBoolean() && d.Operations.Count == 0, "The user had already brought it forward.");
        }
        using (var f = new Fixture())
        {
            var (revision, d) = Behind(f);
            d.Idle = () =>
            {
                f.Indicator.Escape();
                return 0;
            };
            ExpectFailure("interrupted", "control_stopped", () => f.Run("activate", new { revision }, LocalSlot));
            Require(d.Operations.Count == 0, "Activated after Esc.");
        }
    }

    private static void Ocr()
    {
        using var f = new Fixture();
        var d = f.Desktop;
        LocalStart(f);
        var observed = f.Run("observe", new { ocr = true }, LocalSlot);
        var ocr = observed.GetProperty("ocr");
        var line = ocr.GetProperty("lines")[0];
        var frame = ocr.GetProperty("frame");
        Require(Text(ocr, "language") == "zh-Hans-CN" && Text(ocr, "coordinates") == "png-relative-physical-pixels" &&
            Text(line, "text") == "示例 Example" && line.GetProperty("x").GetInt32() == 12 && line.GetProperty("y").GetInt32() == 23 &&
            line.GetProperty("width").GetInt32() == 120 && line.GetProperty("height").GetInt32() == 29 &&
            frame.GetProperty("x").GetInt32() == d.Frame.X && frame.GetProperty("y").GetInt32() == d.Frame.Y &&
            observed.GetProperty("screenshot").ValueKind == JsonValueKind.Null &&
            d.Operations.SequenceEqual(["capture", "ocr"]) && !Directory.EnumerateFiles(f.Root, "*.png").Any(),
            "OCR-only output lost frame-relative geometry or persisted a PNG.");
        var revision = observed.GetProperty("revision").GetInt32();
        Reject("frame_required", () => f.Run("click-at", new { revision, x = 12, y = 23 }, LocalSlot));
        var next = f.Run("observe", new { ocr = true }, LocalSlot);
        revision = next.GetProperty("revision").GetInt32();
        d.Frame = d.Frame with { Png = [3, 2, 1] };
        // An action on a named control does not depend on the picture.
        f.Run("click", new { revision, element = 2 }, LocalSlot);
        Require(d.Sent.Count == 1, "A change elsewhere in the picture stopped an action on a control.");
        var both = f.Run("observe", new { ocr = true, screenshot = true }, LocalSlot);
        var path = Text(both.GetProperty("screenshot"), "path");
        Require(d.Captures == 3 && d.Operations.Count(x => x == "ocr") == 3 &&
            File.ReadAllBytes(path).SequenceEqual(d.Frame.Png) && Directory.EnumerateFiles(f.Root, "*.png").Count() == 1,
            "Screenshot and text did not share one captured frame.");
        f.Run("move-at", new { revision = both.GetProperty("revision").GetInt32(), x = 12, y = 23 }, LocalSlot);
        Require(d.Position == new Pixel(-1706, 95), "Combined observation did not preserve frame mapping.");
        f.Run("revoke", slot: LocalSlot);
        Require(!File.Exists(path), "Combined image remained after revocation.");

        using var raw = new Fixture();
        var grant = raw.Authorize("read");
        var page = raw.Run("observe", new { grant, ocr = true });
        Require(page.GetProperty("observation").ValueKind == JsonValueKind.Null &&
            Text(page.GetProperty("ocr").GetProperty("lines")[0], "text") == "示例 Example",
            "Raw read-only OCR granted input or lost the text.");
        Reject("bad_request", () => raw.Run("observe", new { grant, ocr = "true" }));
        Reject("bad_request", () => raw.Run("observe", new { grant, ocr = true, path = "file.png" }));
    }

    private static void OcrSafety()
    {
        foreach (var reason in new[] { "text", "truncate", "bounds", "owner", "tree", "window", "revoked", "expiry", "provider" })
        {
            using var f = new Fixture();
            var d = f.Desktop;
            var grant = f.Authorize();
            var prior = f.Observe(grant);
            const string secret = "DoNotEcho";
            d.DuringOcr = () =>
            {
                switch (reason)
                {
                    case "text":
                        d.Page = new("zh-Hans-CN", [new OcrLine("验 证", 2, 4, 10, 6), new OcrLine("码 " + secret, 2, 18, 50, 6)], false);
                        break;
                    case "truncate": d.Page = d.Page with { Truncated = true }; break;
                    case "bounds": d.Page = new("en-US", [new OcrLine(secret, 0, 2, 700, 30)], false); break;
                    case "owner": d.BeforeInspect = () => throw Refusal.Protected(Protection.UiaOwnerUnverified); break;
                    case "tree": d.Truncated = true; break;
                    case "window": d.Window = d.Window with { X = d.Window.X + 1 }; break;
                    case "revoked": f.Run("revoke", new { grant }); break;
                    case "expiry": f.Time.Advance(301); break;
                    case "provider": throw new InvalidOperationException(secret);
                }
            };
            var expected = reason switch
            {
                "text" => ("protected", "sensitive_ocr"),
                "truncate" or "bounds" => ("protected", "incomplete_ocr"),
                "owner" => ("protected", "uia_owner_unverified"),
                "revoked" or "expiry" => ("invalid_ticket", "grant_unavailable"),
                "provider" => ("unavailable", "ocr_unavailable"),
                _ => ("changed", "changed")
            };
            var files = Directory.EnumerateFiles(f.Root).Count();
            var failure = ExpectFailure(expected.Item1, expected.Item2, () =>
                f.Run("observe", new { grant, ocr = true, screenshot = true }));
            var json = JsonSerializer.Serialize(failure, Program.Json);
            Require(!json.Contains(secret) && !json.Contains(grant) && !json.Contains("\"observation\"") &&
                !Directory.EnumerateFiles(f.Root, "*.png").Any() && Directory.EnumerateFiles(f.Root).Count() <= files,
                "Failed OCR leaked text, an image or an observation.");
            Reject(expected.Item1 is "protected" or "interrupted" or "unavailable" ? "interrupted" : "invalid_ticket",
                () => f.Click(prior));
        }
        using var blocked = new Fixture();
        blocked.Desktop.Truncated = true;
        ExpectFailure("no_frame", "incomplete_tree", () => blocked.Observe(blocked.Authorize(), true));
        ExpectFailure("no_frame", "incomplete_tree", () => blocked.Run("observe", new { grant = blocked.Authorize(), ocr = true }));
        Require(blocked.Desktop.Operations.Count == 0, "OCR or capture ran on an incomplete tree.");
    }
}
