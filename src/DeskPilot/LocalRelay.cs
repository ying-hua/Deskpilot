using System.Security.Principal;

namespace DeskPilot;

internal sealed partial class TicketStore
{
    private sealed record RelayState(string Source, Issued Main, Issued? Action = null, int Revision = 0);

    internal Relay OpenRelay(string slot, string name)
    {
        var key = Digest.Of(new { slot, AppContext.BaseDirectory });
        var entropy = Entropy<RelayState>(key);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User?.Value ?? throw Refusal.Protected(Protection.LocalState);
        var binding = Digest.Of(new { key, session, user, logon = DesktopGuard.LogonId(identity.AccessToken) });
        var listing = Command.NoInput(name);
        if (listing)
            CheckDirectory(Directory);
        try
        {
            var file = new FileStream(StatePath(entropy), listing ? FileMode.OpenOrCreate : FileMode.Open,
                FileAccess.ReadWrite, FileShare.None);
            return new Relay(file, entropy, name, this, binding);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw name == "launch" ? Refusal.SelectionUnavailable() : Refusal.GrantUnavailable();
        }
    }

    // Hold the slot exclusively for this command. Never export a bearer token to the caller.
    internal sealed class Relay(FileStream file, byte[] entropy, string name, TicketStore store, string binding) : IDisposable
    {
        private RelayState? active, granted;
        internal string Binding { get; } = binding;
        internal Saved<Grant>? Reuse { get; private set; }
        internal string? ActiveKey => active?.Main.Token;

        internal Command Bind(Command command)
        {
            if (command.Name != name || command.Token.Length != 0)
                throw Refusal.Request();
            var state = file.Length == 0 ? null : Unprotect<RelayState>(file, entropy, Refusal.Ticket);
            if (state?.Source == "authorize")
            {
                if (name == "revoke")
                {
                    Replace(file, []);
                    if (state.Action != null)
                        store.DiscardObservation(state.Action.Token);
                    return command with { Token = state.Main.Token };
                }
                active = state;
                var saved = store.Read<Grant>(state.Main.Token);
                if (saved.ExpiresUtc != state.Main.ExpiresUtc || saved.Value.LocalBinding != Binding)
                    throw Refusal.GrantUnavailable();
                if (name is "windows" or "authorize")
                {
                    if (name == "authorize" && (saved.Value.Target.Owner.Id != command.Window || saved.Value.Control != command.Control))
                        throw new Refusal("invalid_ticket", "Window or access does not match the current authorization. Stop.", "scope_mismatch");
                    // Read-only status: preserve the original lifetime and any outstanding one-use observation.
                    Reuse = saved;
                    return command with { Token = state.Main.Token };
                }
                if (name == "apps")
                    throw new Refusal("local_in_use", "This task already has a window authorization. Do not replace it.");
                if (name == "launch")
                    throw Refusal.SelectionUnavailable();

                var selected = state.Main;
                if (name != "observe")
                {
                    if (!saved.Value.Control)
                        throw new Refusal("invalid_ticket", "Read-only authorization cannot be used for actions. Stop.", "control_required");
                    if (state.Action == null || state.Action.ExpiresUtc <= store.Now || state.Revision != command.Revision ||
                        saved.Value.Revision != state.Revision)
                        throw Refusal.ObservationUnavailable();
                    selected = state.Action;
                }
                active = state with { Action = null, Revision = 0 };
                Replace(file, Protect(active, entropy));
                if (state.Action != null && selected != state.Action)
                    store.DiscardObservation(state.Action.Token);
                return command with { Token = selected.Token };
            }

            if (Command.NoInput(name))
            {
                Replace(file, []);
                return command;
            }
            if (name is not ("authorize" or "launch"))
                throw Refusal.GrantUnavailable();
            if (state == null)
                throw name == "launch" ? Refusal.SelectionUnavailable() : Refusal.GrantUnavailable();
            if (state.Source != (name == "authorize" ? "windows" : "apps") || state.Main.ExpiresUtc <= store.Now)
                throw Refusal.SelectionUnavailable();
            Replace(file, []);
            return command with { Token = state.Main.Token };
        }

        internal void Remember(Issued? issued, int revision)
        {
            // Observations, including the one that follows an action, belong to the active grant.
            if (active != null)
                Replace(file, Protect(active = active with { Action = issued, Revision = revision }, entropy));
            else if (issued != null)
            {
                var state = new RelayState(name, issued);
                Replace(file, Protect(state, entropy));
                if (name == "authorize")
                    granted = state;
            }
        }

        // Authorization succeeded. The observation returned with it belongs to the new grant.
        internal void Follow() => active = granted;

        public void Dispose() => file.Dispose();
    }
}
