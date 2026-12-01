using OpenClaw.Core.Models;

namespace OpenClaw.Core.Sessions;

/// <summary>The authority of the originating turn when choosing another session as a write target.</summary>
public sealed record SessionWriteCaller(string? AccountId, bool IsAdmin)
{
    private static readonly AsyncLocal<SessionWriteCaller?> Current = new();

    public static SessionWriteCaller ForTool(Session? session)
        => Current.Value ?? new SessionWriteCaller(session?.AuthenticatedUserId, false);

    public bool CanWrite(Session target)
        => string.IsNullOrWhiteSpace(target.OwnerAccountId) || IsAdmin ||
           string.Equals(target.OwnerAccountId, AccountId, StringComparison.Ordinal);

    public IDisposable Enter()
    {
        var prior = Current.Value;
        Current.Value = this;
        return new Scope(prior);
    }

    private sealed class Scope(SessionWriteCaller? prior) : IDisposable
    {
        public void Dispose() => Current.Value = prior;
    }
}
