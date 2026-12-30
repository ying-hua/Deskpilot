using System.Windows.Automation;

namespace DeskPilot;

internal static class UiaTree
{
    private const int MaxElements = 1500, MaxDepth = 48;
    private static readonly AutomationProperty[] Properties =
    [
        AutomationElement.ProcessIdProperty, AutomationElement.ControlTypeProperty, AutomationElement.AutomationIdProperty,
        AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
        AutomationElement.NativeWindowHandleProperty,
        AutomationElement.IsPasswordProperty, AutomationElement.IsKeyboardFocusableProperty, AutomationElement.HasKeyboardFocusProperty,
        AutomationElement.IsValuePatternAvailableProperty, AutomationElement.IsTextPatternAvailableProperty,
        AutomationElement.IsInvokePatternAvailableProperty, AutomationElement.IsTogglePatternAvailableProperty,
        AutomationElement.IsSelectionItemPatternAvailableProperty, ValuePattern.IsReadOnlyProperty,
        TogglePattern.ToggleStateProperty, SelectionItemPattern.IsSelectedProperty
    ];

    internal static Tree Read(LiveWindow window)
    {
        // One request for the whole tree. Asking for every control on its own takes several times as long in a browser.
        var request = new CacheRequest { TreeScope = TreeScope.Subtree, TreeFilter = Automation.RawViewCondition };
        foreach (var property in Properties)
            request.Add(property);
        AutomationElement root;
        using (request.Activate())
            root = AutomationElement.FromHandle((nint)window.Info.Id);
        var nodes = new List<Control>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var truncated = false;

        void Visit(AutomationElement element, int parent, int depth, bool inMenu)
        {
            if (depth > MaxDepth || nodes.Count >= MaxElements)
            {
                truncated = true;
                return;
            }
            if (element.Cached.ProcessId != window.Info.Pid)
            {
                if (element.Cached.ControlType == ControlType.Pane && element.CachedChildren.Count == 0 &&
                    DesktopGuard.IsRenderSurface(element.Current.NativeWindowHandle, element.Cached.ProcessId, window.Target) &&
                    element.Current.Name.Length == 0)
                    return;
                throw Refusal.Protected(Protection.UiaOwnerUnverified);
            }
            var runtime = Runtime(element);
            if (!seen.Add(runtime))
                throw Refusal.Changed();
            var id = nodes.Count + 1;
            inMenu = inMenu || depth > 0 && DesktopGuard.IsMenuWindow(element.Cached.NativeWindowHandle, window.Target);
            nodes.Add(ReadControl(window, element, runtime, id, parent, inMenu));
            foreach (AutomationElement child in element.CachedChildren)
            {
                if (truncated)
                    break;
                Visit(child, id, depth + 1, inMenu);
            }
        }

        Visit(root, 0, 0, false);
        InnerFocus(nodes);
        if (nodes.Count(c => c.View.Focused) > 1)
            throw Refusal.Changed();
        return new Tree(nodes, truncated);
    }

    // Chromium reports focus on the frame window and the document as well as on the focused field. Keep the innermost.
    internal static void InnerFocus(List<Control> nodes)
    {
        foreach (var focused in nodes.Where(c => c.View.Focused).ToArray())
            for (var id = focused.View.Parent; id > 0; id = nodes[id - 1].View.Parent)
                nodes[id - 1] = nodes[id - 1] with { View = nodes[id - 1].View with { Focused = false } };
    }

    private static string Runtime(AutomationElement element)
    {
        var id = element.GetRuntimeId();
        return id is { Length: > 0 } ? string.Join('.', id) : throw Refusal.Protected(Protection.UiaIdentityUnverified);
    }

    private static bool TextField(ControlType type) =>
        type == ControlType.Edit || type == ControlType.Document || type == ControlType.ComboBox;

    // The Open dialog's folder tree and file name lists never report IsPassword. Its text boxes do and stay checked.
    private static bool Editable(LiveWindow window, ControlType type, bool hasValue) => (TextField(type) || hasValue) &&
        !(window.Target.OpenFileDialog && (type == ControlType.TreeItem || type == ControlType.ComboBox));

    // Plain text the user can only read. Anything that can be clicked, focused or edited keeps the strict label check.
    private static bool Prose(ControlType type, string? click, bool interactive) =>
        type == ControlType.Text && click == null && !interactive;

    private static Control ReadControl(LiveWindow window, AutomationElement element, string runtime, int id, int parent, bool inMenu)
    {
        var cached = element.Cached;
        object Property(AutomationProperty property) => element.GetCachedPropertyValue(property, true);
        var type = cached.ControlType;
        var hasValue = Property(AutomationElement.IsValuePatternAvailableProperty) is true;
        var password = Property(AutomationElement.IsPasswordProperty) as bool?;
        // Names and values are deliberately absent from the cache: check protection before asking for either.
        Policy.CheckControl(password, Editable(window, type, hasValue), cached.AutomationId);
        var click = Property(AutomationElement.IsInvokePatternAvailableProperty) is true ? "invoke"
            : Property(AutomationElement.IsTogglePatternAvailableProperty) is true ? "toggle"
            : Property(AutomationElement.IsSelectionItemPatternAvailableProperty) is true ? "select" : null;
        var name = element.Current.Name;
        var hidden = inMenu && type == ControlType.MenuItem && Policy.HideMenuItem(name);
        if (hidden)
            click = null;
        else
            Policy.CheckLabel(name, Prose(type, click, cached.IsKeyboardFocusable || hasValue));
        var writable = hasValue && Property(ValuePattern.IsReadOnlyProperty) is false && TextField(type);
        var canType = writable;
        string? value = null;
        // The whole tree was read in one go, so a field may have become a password field since.
        if (Editable(window, type, hasValue))
            Policy.CheckControl(element.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) as bool?, true, cached.AutomationId);
        if (hasValue)
            value = element.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) as string;
        else if (TextField(type) && Property(AutomationElement.IsTextPatternAvailableProperty) is true)
        {
            var range = Pattern<TextPattern>(element, TextPattern.Pattern).DocumentRange;
            canType = range.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
            value = range.GetText(4096);
        }

        var toggle = Property(TogglePattern.ToggleStateProperty) as ToggleState?;
        var selected = Property(SelectionItemPattern.IsSelectedProperty) as bool?;
        // Hovering moves a menu's highlight, which some menus report as focus. Keyboard focus stays in the window.
        var view = new Node(id, parent, type.ProgrammaticName.Split('.')[^1], hidden ? "" : Policy.Label(name),
            Policy.Label(cached.AutomationId), PhysicalBounds(cached.BoundingRectangle), cached.IsEnabled && !hidden,
            cached.IsOffscreen, cached.IsKeyboardFocusable && !hidden, cached.HasKeyboardFocus && !inMenu, click, writable, canType,
            toggle?.ToString(), selected);
        return new Control(view, runtime, Content(name, cached.AutomationId, value), element, inMenu);
    }

    private static string Content(string name, string automationId, string? value) => Digest.Of(new { name, AutomationId = automationId, value });

    internal static Bounds? PhysicalBounds(System.Windows.Rect rect)
    {
        if (rect.IsEmpty || !(rect.Width > 0 && rect.Height > 0) || !double.IsFinite(rect.Left) ||
            !double.IsFinite(rect.Top) || !double.IsFinite(rect.Right) || !double.IsFinite(rect.Bottom))
            return null;
        var left = checked((int)Math.Floor(rect.Left));
        var top = checked((int)Math.Floor(rect.Top));
        return new Bounds(left, top, checked((int)Math.Ceiling(rect.Right) - left),
            checked((int)Math.Ceiling(rect.Bottom) - top));
    }

    internal static bool Hits(LiveWindow window, Pixel point, Control? selected)
    {
        var root = Runtime(AutomationElement.FromHandle((nint)window.Info.Id));
        var element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
        var matches = selected == null;
        for (var depth = 0; element != null && depth <= MaxDepth; depth++)
        {
            var now = element.Current;
            if (now.ProcessId != window.Info.Pid)
                return false;
            Policy.CheckControl(element.GetCurrentPropertyValue(AutomationElement.IsPasswordProperty, true) as bool?,
                Editable(window, now.ControlType, element.GetCurrentPropertyValue(AutomationElement.IsValuePatternAvailableProperty) is true),
                now.AutomationId);
            var runtime = Runtime(element);
            if (selected?.Runtime == runtime)
            {
                var name = now.Name;
                Policy.CheckLabel(name, Prose(now.ControlType, selected.View.Click,
                    now.IsKeyboardFocusable || selected.View.CanSetValue));
                if (!now.IsEnabled || now.IsOffscreen || (!selected.InMenu && now.HasKeyboardFocus != selected.View.Focused) ||
                    !Seen.Close(PhysicalBounds(now.BoundingRectangle), selected.View.Bounds) || Policy.Label(name) != selected.View.Name ||
                    Policy.Label(now.AutomationId) != selected.View.AutomationId ||
                    now.ControlType.ProgrammaticName.Split('.')[^1] != selected.View.Role)
                    return false;
                matches = true;
            }
            if (runtime == root)
                return matches;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        return false;
    }

    internal static bool HasFocus(Control? control)
    {
        try
        {
            return control?.Native?.Current is { } now && (now.IsPassword ? throw Refusal.Protected(Protection.SensitiveControl) : now.HasKeyboardFocus);
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
    }

    private static T Pattern<T>(AutomationElement element, AutomationPattern pattern) where T : class =>
        element.TryGetCurrentPattern(pattern, out var current) && current is T result ? result : throw Refusal.Changed();

    internal static void Dispatch(ActionPlan plan, Action revalidate)
    {
        var control = plan.Element ?? throw Refusal.Changed();
        var element = control.Native ?? throw Refusal.Changed();
        if (Runtime(element) != control.Runtime || element.Current.ProcessId != plan.Window.Info.Pid)
            throw Refusal.Changed();
        Action operation;
        if (plan.Command.Name == "set-value")
        {
            var value = Pattern<ValuePattern>(element, ValuePattern.Pattern);
            // The last look before the text is replaced: the user may have typed something since the tree was read.
            if (value.Current.IsReadOnly || Content(element.Current.Name, element.Current.AutomationId, value.Current.Value) != control.ContentHash)
                throw Refusal.Changed();
            operation = () => value.SetValue(plan.Command.Text);
        }
        else
        {
            operation = (plan.Command.Name, control.View.Click) switch
            {
                ("focus", _) => element.SetFocus,
                ("click", "invoke") => Pattern<InvokePattern>(element, InvokePattern.Pattern).Invoke,
                ("click", "toggle") => Pattern<TogglePattern>(element, TogglePattern.Pattern).Toggle,
                ("click", "select") => Pattern<SelectionItemPattern>(element, SelectionItemPattern.Pattern).Select,
                _ => throw Refusal.Changed()
            };
        }
        revalidate();
        operation();
    }
}
