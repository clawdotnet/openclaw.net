namespace OpenClaw.Core.Observability;

/// <summary>
/// Lets built-in read tools state that the text they return is an error, so evidence does not count it as a
/// successful read. The returned text, status and metrics stay unchanged.
/// </summary>
internal static class ToolReadReport
{
    internal const string Failure = "failure";
    internal const string Timeout = "timeout";
    internal const string Denied = "denied";

    private static readonly AsyncLocal<Scope?> Current = new();

    internal static Scope Begin(TurnContext turn) => new(turn);

    internal static void Identify(string tool, string resource)
    {
        if (Current.Value is { } scope)
            scope.Operation = scope.Turn.IdentifyRead(tool, resource);
    }

    internal static string Failed(string text) => Report(text, Failure);
    internal static string TimedOut(string text) => Report(text, Timeout);
    internal static string Refused(string text) => Report(text, Denied);

    private static string Report(string text, string outcome)
    {
        if (Current.Value is { } scope)
            scope.Outcome = outcome;
        return text;
    }

    internal sealed class Scope : IDisposable
    {
        private readonly Scope? _prior = Current.Value;

        internal Scope(TurnContext turn)
        {
            Turn = turn;
            Current.Value = this;
        }

        internal TurnContext Turn { get; }
        internal Models.HarnessReadOperation? Operation { get; set; }

        internal string? Outcome { get; set; }

        public void Dispose() => Current.Value = _prior;
    }
}
