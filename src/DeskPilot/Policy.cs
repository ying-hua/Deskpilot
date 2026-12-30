using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DeskPilot;

internal static partial class Policy
{
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        "deskpilot", "copilot", "codex", "chatgpt", "claude", "consent", "logonui", "lockapp", "winlogon",
        "credentialuibroker", "useraccountbroker", "authhost", "securityhealthsystray", "sechealthui",
        "windowsdefender", "systemsettings", "taskmgr", "mmc", "regedit", "msiexec", "rundll32", "control",
        "explorer", "shellexperiencehost", "startmenuexperiencehost", "searchhost", "searchapp", "dwm",
        "cmd", "conhost", "openconsole", "powershell", "powershell_ise", "pwsh", "wt", "windowsterminal",
        "windowsterminalpreview", "terminal", "wezterm-gui", "alacritty", "tabby", "putty", "ssh", "mintty",
        "cmder", "bash", "wsl", "git-bash", "mshta", "wscript", "cscript", "python", "pythonw", "node",
        "code", "code - insiders", "devenv", "cursor", "windsurf", "idea64", "pycharm64", "rider64",
        "1password", "bitwarden", "keepass", "keepassxc", "lastpass", "dashlane", "authenticator",
        "mstsc", "msrdc", "anydesk", "teamviewer", "rustdesk", "quickassist"
    };

    [GeneratedRegex(@"password|passcode|passkey|credential|authenticat|verification code|one.time (code|password)|(?:sign|log)[ -]?(?:in|on)|devtools|developer tools|credit card|\b(pin|otp|2fa|mfa|uac|sudo|terminal|powershell|command prompt|windows security|payment)\b|密码|口令|密钥|验证码|身份验证|身份认证|登录|登入|用户帐户控制|用户账户控制|终端|命令提示符|安全中心|开发者工具|开发人员工具|支付|转账|银行卡",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Sensitive();

    internal static bool MayList(WindowInfo window) =>
        window.Id > 0 && window.Pid > 0 && window.StartedUtcTicks > 0 &&
        window.App.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
        Path.GetFileName(window.App) == window.App &&
        !Blocked.Contains(Path.GetFileNameWithoutExtension(window.App)) &&
        !Sensitive().IsMatch(window.App) && !Sensitive().IsMatch(window.Title);

    internal static void CheckWindow(LiveWindow window)
    {
        var target = window.Target;
        if (!MayList(window.Info) || Identity.Of(window.Info) != target.Owner || target.Thread == 0 ||
            target.ClassName.Length == 0 || target.ClassName is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS"
                or "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" ||
            // The user allowed choosing files. Every other system dialog stays closed to the tool.
            (target.ClassName == "#32770" && !target.OpenFileDialog) ||
            Label(target.ImagePath, 512) != target.ImagePath ||
            !Path.GetFileName(target.ImagePath).Equals(window.Info.App, StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(target.ImagePath) || target.ImagePath.StartsWith(@"\\", StringComparison.Ordinal))
            throw Refusal.Protected(Protection.WindowPolicy);
    }

    internal static void CheckControl(bool? password, bool editable, string automationId)
    {
        if (password == true || Sensitive().IsMatch(automationId))
            throw Refusal.Protected(Protection.SensitiveControl);
        if (editable && password is null)
            throw Refusal.Protected(Protection.EditProtectionUnknown);
    }

    // Prose may mention payments or logins; prompts and labels are short. A Chinese character carries about three letters.
    internal static bool LongText(string text) => text.Sum(c => c >= 0x2E80 ? 3 : 1) >= 180;

    internal static void CheckLabel(string text, bool prose = false)
    {
        if (!(prose && LongText(text)) && Sensitive().IsMatch(text))
            throw Refusal.Protected(Protection.SensitiveLabel);
    }

    // Browsers list entries such as "Import passwords" next to Paste. Hide the entry instead of refusing the whole menu.
    internal static bool HideMenuItem(string name) => Sensitive().IsMatch(name);

    [GeneratedRegex(@"\b(send|post|publish|submit|delete|remove|discard|erase|buy|purchase|pay|order|checkout|share|reply|forward|overwrite|replace|unsubscribe|uninstall|reset)\b|发布|发表|发送|提交|删除|移除|清空|丢弃|付款|购买|下单|结算|订单|转发|分享|共享|回复|覆盖|替换|注销|退订|卸载|重置",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Consequential();
    [GeneratedRegex(@"search|find|搜索|查找", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Search();

    // Every step but the first acts on something the agent has not seen since. It has to be what it was, unless an
    // earlier step of the same call changed it: never overwrite what the user has just typed, or flip a switch back.
    internal static void CheckStep(Command command, Control target, Seen known)
    {
        if (known.Toggle != target.View.Toggle || Edits(command) && known.Content != target.ContentHash)
            throw Refusal.TargetChanged();
    }

    internal static bool Edits(Command command) => command.Name is "set-value" or "type" ||
        command.Name == "key" && command.Text.Split('+')[^1] is "Backspace" or "Delete" or "Enter" or "Space" or "V" or "X" or "Z" or "Y";

    // Steps sent together run without anyone looking in between. What may have an effect outside the window, or cannot
    // be told from its label, has to be an action of its own, after its result so far has been seen.
    internal static bool NeedsOwnCall(string name, string key, Control target, Tree tree)
    {
        if (name is not ("click-at" or "key"))
            return false;
        if (name == "key" && (key is "Ctrl+S" || key is "Enter" or "Ctrl+Enter" &&
            !Search().IsMatch(target.View.Name) && !Search().IsMatch(target.View.AutomationId)))
            return true;
        if (target.Writable)
            return false;
        var labels = new List<string> { target.View.Name };
        // The text of a button is a control of its own: look at the button around it, and into a button without a name.
        var around = target;
        while (!around.Usable && tree.Controls.FirstOrDefault(c => c.View.Id == around.View.Parent) is { } parent)
            around = parent;
        if (around.Usable)
            labels.Add(around.View.Name);
        if (target.View.Name.Length == 0)
        {
            var inside = new HashSet<int> { target.View.Id };
            foreach (var view in tree.Controls.Select(c => c.View))
                if (inside.Contains(view.Parent) && inside.Add(view.Id))
                    labels.Add(view.Name);
        }
        return name == "click-at" && labels.All(string.IsNullOrWhiteSpace) ||
            labels.Append(target.View.AutomationId).Any(Consequential().IsMatch);
    }

    internal static OcrPage CheckOcr(OcrPage page, Frame frame)
    {
        if (page.Truncated)
            throw Refusal.Protected(Protection.IncompleteOcr);
        var lines = new List<OcrLine>(page.Lines.Count);
        foreach (var line in page.Lines)
        {
            if (line.X < 0 || line.Y < 0 || line.Width <= 0 || line.Height <= 0 ||
                (long)line.X + line.Width > frame.Width || (long)line.Y + line.Height > frame.Height)
                throw Refusal.Protected(Protection.IncompleteOcr);
            lines.Add(line with { Text = Label(line.Text, line.Text.Length) });
        }
        // OCR can split words and insert spaces between Chinese characters or across line breaks.
        var text = string.Join(' ', lines.Select(l => l.Text)).Normalize(NormalizationForm.FormKC);
        var compact = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        if (Sensitive().IsMatch(text) || Sensitive().IsMatch(compact))
            throw Refusal.Protected(Protection.SensitiveOcr);
        return page with { Lines = lines };
    }

    internal static string Label(string value, int max = 160)
    {
        var safe = new string(value.Take(max).Select(c => char.GetUnicodeCategory(c) is UnicodeCategory.Format
            or UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? ' ' : c).ToArray());
        if (safe.Length > 0 && char.IsHighSurrogate(safe[^1]))
            safe = safe[..^1];
        return safe.Length < value.Length ? safe + "…" : safe;
    }
}

internal sealed record ActionPlan(Command Command, LiveWindow Window, Control? Element, Pixel? From, Pixel? To)
{
    internal bool UsesPointer => Moves(Command);
    internal bool InMenu => Element is { InMenu: true };
    internal static bool Moves(Command command) => command.Name is "move" or "move-at" or "move-random" or "click" or "click-at" or "secondary" or "scroll" or "drag";

    // Point somewhere inside the control instead of always at its centre: spread around it, within the inner 70 %.
    // Skip points that another window or a smaller control inside this one would receive.
    internal ActionPlan Aim(Tree tree, Func<ActionPlan, bool> hits, Random random)
    {
        if (Element?.View is not { Bounds: { } rect } node || !UsesPointer)
            return this;
        var info = Window.Info;
        var visible = new Bounds(info.X, info.Y, info.Width, info.Height);
        var nested = Nested(tree, node).ToArray();
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var point = new Pixel(rect.X + Offset(rect.Width), rect.Y + Offset(rect.Height));
            if ((InMenu || visible.Contains(point)) && !nested.Any(view => view.Bounds!.Value.Contains(point)) &&
                this with { From = point } is var aimed && hits(aimed))
                return aimed;
        }
        return Covered(tree) ? throw Refusal.Covered() : this;

        int Offset(int size)
        {
            double share;
            do
                share = 0.17 * PointerPath.Normal(random);
            while (Math.Abs(share) > 0.35);
            return (int)(size * (0.5 + share));
        }
    }

    // A press here would go to a smaller control inside this one, such as the delete button of a list entry.
    internal bool Covered(Tree tree) => Command.Name is "click" or "click-at" or "secondary" && Element?.View is { } node && From is { } point &&
        Nested(tree, node).Any(view => view.Bounds!.Value.Contains(point) && view.Name != node.Name);

    private static IEnumerable<Node> Nested(Tree tree, Node node)
    {
        var inner = new HashSet<int> { node.Id };
        foreach (var control in tree.Controls)
            if (inner.Contains(control.View.Parent) && inner.Add(control.View.Id) && control is { Usable: true, View: { Offscreen: false, Bounds: not null } })
                yield return control.View;
    }

    internal static ActionPlan Create(Command command, LiveWindow window, InputState input, Tree tree, FrameStamp? frame)
    {
        var info = window.Info;
        if (command.Name is "activate" or "restore")
        {
            if (command.Name == "restore" && !info.Minimized)
                throw new Refusal("not_minimized", "Only an observed minimized window may be restored.");
            if (!info.Minimized && input.Foreground == info.Id)
                throw new Refusal("already_active", "The target is already in the foreground.");
            return new(command, window, null, null, null);
        }
        if (info.Minimized || input.Foreground != info.Id)
            throw new Refusal("not_foreground", "The target must be visible and in the foreground.");
        if (tree.Truncated || tree.Controls.Count == 0)
            throw Refusal.Protected(Protection.IncompleteTree);
        // Keys would go to the menu, and other mouse input would only close it.
        if (input.Menu && command.Name is not ("move" or "move-at" or "click" or "click-at" or "secondary"))
            throw Refusal.MenuOpen();
        if (command.Name == "move-random")
            return new(command, window, null, null, null);

        var visible = new Bounds(info.X, info.Y, info.Width, info.Height);
        if (command.Name is "move-at" or "click-at" or "scroll" or "drag" && command.Element == 0)
        {
            if (frame is null)
                throw new Refusal("frame_required", "Observe with screenshot enabled first.");
            Pixel Map(int x, int y)
            {
                if (x < 0 || x >= frame.Width || y < 0 || y >= frame.Height)
                    throw Refusal.Request();
                var point = new Pixel(checked(frame.X + x), checked(frame.Y + y));
                return visible.Contains(point) ? point : throw Refusal.Request();
            }

            var from = Map(command.X, command.Y);
            Pixel? to = command.Name == "drag" ? Map(command.ToX, command.ToY) : null;
            if (to is { } end && (end == from || Math.Abs((long)end.X - from.X) > 2048 || Math.Abs((long)end.Y - from.Y) > 2048))
                throw Refusal.Request();
            return new(command, window, null, from, to);
        }

        var control = tree.Controls.SingleOrDefault(c => c.View.Id == command.Element) ?? throw Refusal.Changed();
        var node = control.View;
        // Autofill lists use the same kind of window and may offer cards or accounts. Only real menu items may be used.
        if (control.InMenu && node.Role != "MenuItem")
            throw Refusal.Obscured();
        if (control.InMenu ? command.Name is not ("move" or "click" or "click-at") : input.Menu && command.Name is "click" or "click-at")
            throw Refusal.MenuOpen();
        if (!node.Enabled || node.Offscreen || node.Bounds is not { Width: > 0, Height: > 0 } rect ||
            !control.InMenu && !visible.Contains(rect.Center))
            throw new Refusal("not_visible", "The control is disabled or not visibly inside the target.");
        if (command.Name is "type" or "key" && (input.Focus == 0 || !node.Focused || tree.Focused != node.Id))
            throw new Refusal("not_focused", "The selected control does not own keyboard focus.");
        var supported = command.Name switch
        {
            "click" => node.Click is not null,
            // Not the frame, a scroll bar or the page as a whole: a random point there means nothing.
            "click-at" => control.InMenu || control.Usable || node.Role is not ("Window" or "Pane" or "Document" or "TitleBar" or "ScrollBar" or "Thumb"),
            "focus" => node.Focusable,
            "set-value" => node.CanSetValue,
            "type" => node.CanType,
            "move" or "key" or "secondary" or "scroll" => true,
            _ => false
        };
        if (!supported)
            throw new Refusal("unsupported", "The control does not support that action. No fallback was attempted.");
        return new(command, window, control, rect.Center, null);
    }
}
