using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DeskPilot;

internal sealed record Issued(string Token, DateTimeOffset ExpiresUtc);
internal sealed record Saved<T>(DateTimeOffset CreatedUtc, DateTimeOffset ExpiresUtc, T Value);

internal sealed partial class TicketStore
{
    internal const int GrantSeconds = 300;
    private readonly Lazy<DirectoryInfo> state;
    private DirectoryInfo Directory => state.Value;
    private readonly TimeProvider clock;
    private readonly int session;
    internal IControlIndicator Indicator { get; }

    internal TicketStore(string root, TimeProvider clock, IControlIndicator? indicator = null)
    {
        state = new Lazy<DirectoryInfo>(() => OpenDirectory(root));
        this.clock = clock;
        Indicator = indicator ?? new WindowsControlIndicator();
        using var process = Process.GetCurrentProcess();
        session = process.SessionId;
    }

    private DirectoryInfo OpenDirectory(string root)
    {
        var directory = new DirectoryInfo(root);
        if (directory.Exists)
        {
            CheckDirectory(directory);
            foreach (var file in directory.EnumerateFiles())
            {
                if (file.LastWriteTimeUtc < Now.UtcDateTime.AddSeconds(-GrantSeconds) &&
                    (IsStateFile(file.Name) || IsFrameFile(file.Name)))
                    file.Delete();
            }
        }
        return directory;
    }

    internal static TicketStore ForCurrentUser()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local) || local.StartsWith(@"\\", StringComparison.Ordinal))
            throw Refusal.Protected(Protection.LocalState);
        return new TicketStore(Path.Combine(local, "DeskPilot", "State.v1"), TimeProvider.System);
    }

    internal DateTimeOffset Now => clock.GetUtcNow();
    internal static bool IsToken(string text) => text.Length == 64 && text.All(char.IsAsciiHexDigitLower);

    private static bool IsStateFile(string name) => name.Length == 68 && name.EndsWith(".bin", StringComparison.Ordinal)
        && IsToken(name[..64]);

    private static bool IsFrameFile(string name) => name.Length == 133 && name[64] == '-' &&
        name.EndsWith(".png", StringComparison.Ordinal) && IsToken(name[..64]) && IsToken(name[65..129]);

    private static void CheckDirectory(DirectoryInfo directory)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw Refusal.Protected(Protection.LocalState);
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(user);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
            directory.Refresh();
        }
        var acl = directory.GetAccessControl();
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
            !acl.AreAccessRulesProtected || !user.Equals(acl.GetOwner(typeof(SecurityIdentifier))) ||
            acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow && !user.Equals(rule.IdentityReference)))
            throw Refusal.Protected(Protection.LocalState);
    }

    private byte[] Entropy<T>(string token)
    {
        if (!IsToken(token))
            throw Refusal.Ticket();
        return SHA256.HashData(Encoding.UTF8.GetBytes($"DeskPilot.v1:{session}:{typeof(T).Name}:{token}"));
    }

    private string StatePath(byte[] entropy) => Path.Combine(Directory.FullName, Convert.ToHexStringLower(entropy) + ".bin");

    private static Refusal Missing<T>() => typeof(T) == typeof(Grant) ? Refusal.GrantUnavailable()
        : typeof(T) == typeof(Observation) ? Refusal.ObservationUnavailable()
        : typeof(T) == typeof(WindowChoices) || typeof(T) == typeof(AppChoices) ? Refusal.SelectionUnavailable()
        : Refusal.Ticket();

    internal Issued Issue<T>(T value, int seconds, DateTimeOffset? limit = null)
    {
        var now = Now;
        var expires = now.AddSeconds(seconds);
        if (limit is { } end && end < expires)
            expires = end;
        if (expires <= now)
            throw Missing<T>();
        var token = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var entropy = Entropy<T>(token);
        WriteNew(StatePath(entropy), Protect(new Saved<T>(now, expires, value), entropy));
        return new Issued(token, expires);
    }

    internal Saved<T> Read<T>(string token, bool consume = false) => Access<T>(token, consume, null);

    // Advance before inspecting the target, even if the new observation will be incomplete.
    internal Saved<Grant> BeginObservation(string token) =>
        Access<Grant>(token, false, grant => grant with { Revision = checked(grant.Revision + 1) });

    private Saved<T> Access<T>(string token, bool consume, Func<T, T>? update, bool cleanup = false)
    {
        var entropy = Entropy<T>(token);
        try
        {
            // Exclusive delete-on-close makes consumption atomic across independent CLI processes.
            using var file = new FileStream(StatePath(entropy), FileMode.Open,
                update == null ? FileAccess.Read : FileAccess.ReadWrite, consume || update != null ? FileShare.None : FileShare.Read,
                4096, consume ? FileOptions.DeleteOnClose : FileOptions.None);
            var saved = Unprotect<Saved<T>>(file, entropy, Missing<T>);
            if (!cleanup)
            {
                CheckExpiry(saved);
                if (saved.Value is Grant grant)
                    RequireActive(grant);
            }
            if (update != null)
            {
                saved = saved with { Value = update(saved.Value) };
                Replace(file, Protect(saved, entropy));
            }
            return saved;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Missing<T>();
        }
    }

    private static byte[] Protect<T>(T value, byte[] entropy) =>
        ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), entropy, DataProtectionScope.CurrentUser);

    private static T Unprotect<T>(FileStream file, byte[] entropy, Func<Refusal> invalid) where T : class
    {
        if (file.Length is <= 0 or > 1024 * 1024)
            throw invalid();
        var encrypted = new byte[file.Length];
        file.ReadExactly(encrypted);
        try
        {
            var data = ProtectedData.Unprotect(encrypted, entropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<T>(data) ?? throw invalid();
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw invalid();
        }
    }

    private static void Replace(FileStream file, byte[] bytes)
    {
        file.Position = 0;
        file.SetLength(0);
        file.Write(bytes);
        file.Flush();
    }

    internal void CheckExpiry<T>(Saved<T> saved)
    {
        var now = Now;
        if (now < saved.CreatedUtc || now >= saved.ExpiresUtc)
        {
            if (saved.Value is Grant grant)
                StopIndicator(grant.IndicatorId);
            throw Missing<T>();
        }
    }

    internal string SaveFrame(string grant, byte[] png)
    {
        var path = Path.Combine(Directory.FullName, FramePrefix(grant) +
            RandomNumberGenerator.GetHexString(64, lowercase: true) + ".png");
        WriteNew(path, png);
        return path;
    }

    internal void Revoke(string grant)
    {
        var prefix = FramePrefix(grant);
        try
        {
            var saved = Access<Grant>(grant, consume: true, update: null, cleanup: true);
            StopIndicator(saved.Value.IndicatorId);
        }
        finally
        {
            Directory.Refresh();
            if (Directory.Exists)
                foreach (var frame in Directory.EnumerateFiles(prefix + "*.png").Where(file => IsFrameFile(file.Name)))
                    frame.Delete();
        }
    }

    internal void StopGrant(string key)
    {
        // Preserve the encrypted record solely for revoke. A later successful liveness check cannot resurrect it.
        var saved = Access<Grant>(key, false, grant => grant with { Stopped = true }, cleanup: true);
        StopIndicator(saved.Value.IndicatorId);
    }

    internal void DiscardObservation(string key) => File.Delete(StatePath(Entropy<Observation>(key)));

    private string FramePrefix(string grant) => Convert.ToHexStringLower(Entropy<Grant>(grant)) + "-";

    private void WriteNew(string path, byte[] data)
    {
        CheckDirectory(Directory);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(data);
    }
}
