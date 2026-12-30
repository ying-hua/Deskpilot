global using System.IO;
global using DeskPilot.Windowing;

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Automation;

namespace DeskPilot;

internal enum Protection
{
    DesktopAccess, ProcessAccess, WindowPolicy, WindowUnverified, DisplayProtected, FocusOwnerUnverified,
    UiaOwnerUnverified, UiaIdentityUnverified, SensitiveControl, EditProtectionUnknown, SensitiveLabel,
    IncompleteTree, ControlRequired, LocalState, SystemPermission, SensitiveOcr, IncompleteOcr
}

internal sealed class Refusal(string code, string message, string? reason = null) : Exception(message)
{
    internal string Code { get; } = code;
    internal string Reason { get; } = reason ?? code;
    internal bool? Restored { get; init; }
    internal bool? Foreground { get; init; }
    // How many actions had already been carried out.
    internal int? Done { get; init; }

    internal static Refusal Changed() => new("changed", "The target, controls or focus changed. Observe again and verify the target before continuing.");
    // Shared control: the user may work at the same time. This refuses one action and never ends the grant.
    internal static Refusal Busy(string reason) => new("busy",
        "The user was holding a key or button, or the cursor could not be placed. Control is still active. Observe again, check the result, then continue.", reason);
    internal static Refusal DialogOpen() => new("busy",
        "The app has opened a dialog, so this window accepts no input. Control is still active. Finish or close the dialog first.", "dialog_open");
    internal static Refusal MenuOpen() => new("busy",
        "A menu is open. Control is still active. Observe again, then click-at one of its items by element, or click-at x, y elsewhere in the window to close it.", "menu_open");
    internal static Refusal CommandPaused() => new("unsupported",
        "click, focus and set-value are turned off for now. Nothing was sent and the observation was not used. Use click-at with element to click or focus a control, and type, or key Ctrl+V for long text, to enter text.", "command_disabled");
    internal static Refusal ControlStopped() => new("interrupted",
        "Esc was pressed or the control indicator is no longer active. Control ended. Do not resume or reauthorize.", "control_stopped");
    internal static Refusal WindowClosed() => new("closed",
        "The window was closed or hidden, for example because the last action finished with it. Nobody pressed Esc. Only this window's authorization is over; other work may go on.", "window_closed");
    internal static Refusal IndicatorUnavailable() => new("interrupted",
        "The control indicator and Esc stop could not be verified. Control is unavailable. Stop.", "indicator_unavailable");
    internal static Refusal TaskStopped() => new("interrupted",
        "This task was stopped and cannot be reused. Do not retry unless the user asks again. Only the standalone CLI needs revoke to clear it.", "task_stopped");
    internal static Refusal TargetChanged() => new("changed",
        "The user or the page has changed this control since the observation. It was not touched. Look at after before deciding.", "target_changed");
    internal static Refusal NeedsOwnCall() => new("stopped",
        "This step may have an effect outside the window, or its control has no label. It was not sent. Check the result so far, get the user's confirmation where required, then send it as an action of its own.", "needs_own_call");
    internal static Refusal NotFound() => new("not_found", "No visible control has exactly this name and role.");
    internal static Refusal StillThere() => new("not_found", "The control did not go away in time.", "still_there");
    internal static Refusal Ambiguous() => new("not_found", "Several visible controls have this name. Add the role, or use the element number.", "ambiguous");
    internal static Refusal IdentityChanged() => new("changed",
        "The approved window identity changed. Stop.", "window_identity_changed");
    internal static Refusal Covered() => new("obscured", "Another control inside this one covers it. Use the element number of that control if it is the right one.", "covered_by_child");
    internal static Refusal Obscured() => new("obscured", "The hit target is obscured, outside the app or unverifiable.");
    internal static Refusal Protected(Protection reason)
    {
        var message = reason switch
        {
            Protection.DesktopAccess => "The interactive desktop or caller privileges could not be verified.",
            Protection.ProcessAccess => "The target process, owner or privilege level could not be verified.",
            Protection.WindowPolicy => "The window is excluded by the safety policy.",
            Protection.WindowUnverified => "Window ownership or availability could not be verified.",
            Protection.DisplayProtected => "The target has enabled display protection.",
            Protection.FocusOwnerUnverified => "Keyboard focus could not be attributed to the target.",
            Protection.UiaOwnerUnverified => "A UI Automation control could not be attributed to the authorized process.",
            Protection.UiaIdentityUnverified => "A UI Automation control has no verifiable identity.",
            Protection.SensitiveControl => "A control is marked or recognized as sensitive.",
            Protection.EditProtectionUnknown => "An editable control's protection status is unknown.",
            Protection.SensitiveLabel => "A control label triggered the safety policy.",
            Protection.SensitiveOcr => "Recognized text triggered the safety policy. No text or image was returned.",
            Protection.IncompleteOcr => "The recognized page could not be checked in full.",
            Protection.IncompleteTree => "The control tree could not be verified in full.",
            Protection.ControlRequired => "This task has no control permission.",
            Protection.LocalState => "Private local state could not be verified.",
            _ => "Windows denied access."
        };
        return new("protected", message + " Stop; do not reauthorize or retry.", JsonNamingPolicy.SnakeCaseLower.ConvertName(reason.ToString()));
    }

    internal static Refusal Ticket() => new("invalid_ticket", "The credential cannot be verified. Stop.", "credential_unavailable");
    internal static Refusal GrantUnavailable() => new("invalid_ticket",
        "No valid authorization for this task. Stop, unless a task the user asked for simply ran past its expiry: then revoke, select and authorize again.", "grant_unavailable");
    internal static Refusal ObservationUnavailable() => new("invalid_ticket",
        "The observation is missing, expired, superseded or used. Verify any previous outcome; observe again only if safe. Do not repeat the action.",
        "observation_unavailable");
    internal static Refusal SelectionUnavailable() => new("invalid_ticket",
        "No valid one-time selection for this request. Stop.", "selection_unavailable");
    internal static Refusal Request() => new("bad_request", "Invalid command or fields. Use help for the exact JSON format.");
}

internal sealed record Failure(bool Ok, string Error, string Reason, string Message,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Restored,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Foreground,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Done);

internal static class Program
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            var name = Command.NameFrom(args);
            if (name == "help")
                return Write(Command.Help);

            var slot = args.Length == 3 ? args[2] : null;
            var command = Command.NoInput(name)
                ? new Command(name)
                : Command.Parse(name, await ReadInput(stop.Token), local: slot != null);
            stop.CancelAfter(command.Limit);
            using var pointer = new NativeInput();
            var tickets = TicketStore.ForCurrentUser();
            object result;
            try
            {
                result = await Task.Run(async () =>
                {
                    using var relay = slot == null ? null : tickets.OpenRelay(slot, name);
                    if (name != "revoke")
                        Desktop.EnableDpiAwareness();
                    return await new Controller(tickets, new WindowsDesktop(pointer), relay).Run(command, stop.Token);
                }, stop.Token).WaitAsync(stop.Token);
            }
            catch (OperationCanceledException)
            {
                tickets.StopCurrentIndicator();
                throw;
            }
            return Write(result);
        }
        catch (Exception ex)
        {
            var failure = Describe(ex);
            return Write(failure, failure.Error == "bad_request" ? 2 : 1);
        }
    }

    // Provider exceptions can include captions, file names and typed text.
    internal static Failure Describe(Exception ex)
    {
        var failure = ToRefusal(ex);
        return new(false, failure.Code, failure.Reason, failure.Message, failure.Restored, failure.Foreground, failure.Done);
    }

    internal static Refusal ToRefusal(Exception ex) => ex switch
    {
        Refusal refusal => refusal,
        OperationCanceledException or TimeoutException =>
            new Refusal("interrupted", "Cancelled or timed out. The outcome may be unknown. Do not retry.", "outcome_unknown"),
        UnauthorizedAccessException => Refusal.Protected(Protection.SystemPermission),
        CryptographicException => Refusal.Protected(Protection.LocalState),
        ElementNotAvailableException or ElementNotEnabledException => Refusal.Changed(),
        Win32Exception { NativeErrorCode: 5 } or COMException { HResult: unchecked((int)0x80070005) } =>
            new Refusal("unavailable", "Windows denied access. Stop; do not reauthorize or retry.", "system_permission"),
        Win32Exception or COMException or InvalidOperationException or IOException or NotSupportedException =>
            new Refusal("unavailable", "Windows, UI Automation, capture or local state unavailable. Do not retry blindly."),
        _ => new Refusal("internal_error", "Unexpected failure. Stop and verify the outcome.")
    };

    private static int Write(object result, int code = 0)
    {
        Console.WriteLine(JsonSerializer.Serialize(result, Json));
        return code;
    }

    private static async Task<ReadOnlyMemory<byte>> ReadInput(CancellationToken token)
    {
        if (!Console.IsInputRedirected)
            throw Refusal.Request();
        var buffer = new byte[16 * 1024 + 1];
        using var input = Console.OpenStandardInput();
        var count = await input.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        if (count == 0 || count == buffer.Length)
            throw Refusal.Request();
        var offset = buffer.AsSpan(0, count).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        return buffer.AsMemory(offset, count - offset);
    }
}
