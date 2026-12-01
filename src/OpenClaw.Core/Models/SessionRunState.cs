using System.Text.Json;

namespace OpenClaw.Core.Models;

public enum SessionRunState : byte
{
    Idle,
    Running,
    Continuing,
    Paused,
    Blocked,
    BudgetLimited,
    Completed,
    Failed
}

public static class SessionRunStateReader
{
    public static string? Read(JsonElement session)
    {
        if (!session.TryGetProperty("runState", out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        if (value.ValueKind == JsonValueKind.Number && value.TryGetByte(out var number) && Enum.IsDefined((SessionRunState)number))
            return ((SessionRunState)number).ToString();
        return null;
    }
}
