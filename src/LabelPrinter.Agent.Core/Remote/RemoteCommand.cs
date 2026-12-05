using System.Globalization;
using System.Text;
using LabelPrinter.Agent.Core.Updates;

namespace LabelPrinter.Agent.Core.Remote;

public enum Role { Viewer, Operator, Admin }
public enum CommandAction { Inspect, Pause, Resume, Cancel, Reprint }

public sealed record RemoteCommand(
    string Id, Guid AgentId, CommandAction Action, Guid? JobId, string User, Role Role,
    DateTimeOffset IssuedAt, string Nonce, byte[] Signature)
{
    /// <summary>Canonical signed bytes. Length-prefixed fields so no field can bleed into another.</summary>
    public byte[] Canonical()
    {
        var sb = new StringBuilder("lp-remote-cmd-v1\n");
        void F(string n, string? v) => sb.Append(n).Append('=').Append(v?.Length ?? -1).Append(':').Append(v).Append('\n');
        F("id", Id); F("agent", AgentId.ToString("D")); F("action", Action.ToString()); F("job", JobId?.ToString("D"));
        F("user", User); F("role", Role.ToString());
        F("ts", IssuedAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)); F("nonce", Nonce);
        return Encoding.UTF8.GetBytes(sb.ToString());
    }
}

public sealed record CommandVerdict(bool Allowed, string Code);

public interface IAuditSink { void Write(string line); }

/// <summary>
/// Verifies a backend-signed command: signature (Ed25519; the private key lives only in the backend), target agent,
/// freshness window, single use of (id, nonce) and RBAC. Every decision is audited. The replay set is in memory and
/// bounded; after a restart the freshness window alone bounds replay, which is why the window is short.
/// </summary>
public sealed class CommandAuthorizer(byte[][] trustedKeys, Guid agentId, TimeProvider clock, IAuditSink audit,
    TimeSpan? window = null, int maxSeen = 4096)
{
    private readonly TimeSpan _window = window ?? TimeSpan.FromSeconds(60);
    private readonly Dictionary<string, DateTimeOffset> _seen = [];
    private readonly object _gate = new();

    public static bool Permits(Role role, CommandAction a) => a switch
    {
        CommandAction.Inspect => true,
        CommandAction.Pause or CommandAction.Resume or CommandAction.Cancel => role >= Role.Operator,
        CommandAction.Reprint => role >= Role.Admin,
        _ => false,
    };

    public CommandVerdict Authorize(RemoteCommand c)
    {
        var v = Decide(c);
        audit.Write($"{clock.GetUtcNow():O} cmd={c.Id} action={c.Action} job={c.JobId} user={c.User} role={c.Role} -> {(v.Allowed ? "ALLOW" : "DENY")} {v.Code}");
        return v;
    }

    private CommandVerdict Decide(RemoteCommand c)
    {
        if (string.IsNullOrEmpty(c.Id) || string.IsNullOrEmpty(c.Nonce) || c.Signature is null) return new(false, "MALFORMED");
        var msg = c.Canonical();
        if (!trustedKeys.Any(k => Ed25519.Verify(k, c.Signature, msg))) return new(false, "BAD_SIGNATURE");
        if (c.AgentId != agentId) return new(false, "WRONG_AGENT");
        var now = clock.GetUtcNow();
        if (now - c.IssuedAt > _window || c.IssuedAt - now > _window) return new(false, "EXPIRED");
        lock (_gate)
        {
            foreach (var k in _seen.Where(kv => now - kv.Value > _window * 2).Select(kv => kv.Key).ToList()) _seen.Remove(k);
            var key = c.Id + "|" + c.Nonce;
            if (_seen.ContainsKey(key)) return new(false, "REPLAY");
            if (_seen.Count >= maxSeen) return new(false, "REPLAY_CACHE_FULL"); // fail closed
            _seen[key] = now;
        }
        if (!Permits(c.Role, c.Action)) return new(false, "FORBIDDEN");
        if (c.Action is CommandAction.Cancel or CommandAction.Reprint && c.JobId is null) return new(false, "JOB_REQUIRED");
        return new(true, "OK");
    }
}
