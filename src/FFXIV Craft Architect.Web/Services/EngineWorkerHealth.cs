using System.Text.Json;

namespace FFXIV_Craft_Architect.Web.Services;

public enum EngineWorkerHealthStatus
{
    Unknown = 0,
    Ready = 1,
    Restarting = 2,
    Unavailable = 3
}

/// <summary>
/// One physical engine Worker failure as recorded by the tab that supervised it.
/// <see cref="Threshold"/> names the limit that tripped so the next occurrence
/// explains its own root cause.
/// </summary>
public sealed record EngineWorkerFailure(
    string Code,
    string? Cause,
    string Message,
    string? Reason,
    string? Threshold,
    int Attempt,
    int MaxAttempts,
    string? Outcome,
    DateTimeOffset OccurredAtUtc,
    int PendingCommands);

/// <summary>
/// Raised when a command could not finish because the engine Worker failed,
/// restarted underneath it, or is unavailable. It deliberately does not derive
/// from <see cref="InvalidOperationException"/>: callers that downgrade ordinary
/// command rejections to warnings must not turn a dead engine into missing data.
/// </summary>
public sealed class EngineWorkerUnavailableException : Exception
{
    public EngineWorkerUnavailableException(string code, string message, string? threshold = null)
        : base(message)
    {
        Code = code;
        Threshold = threshold;
    }

    public string Code { get; }

    public string? Threshold { get; }
}

public static class EngineWorkerFailureCodes
{
    public const string Restarted = "engine-restarted";
    public const string Unavailable = "engine-unavailable";

    public static bool IsEngineFailure(string? code) =>
        code is Restarted or Unavailable;
}

internal static class EngineWorkerEventParser
{
    public static (string Kind, EngineWorkerFailure? Failure) Parse(JsonElement engineEvent)
    {
        var kind = ReadString(engineEvent, "kind") ?? string.Empty;
        if (kind is not ("restarting" or "failed"))
        {
            return (kind, null);
        }

        var code = ReadString(engineEvent, "code") ?? "engine-failed";
        var occurredAt = DateTimeOffset.TryParse(
            ReadString(engineEvent, "occurredAtUtc"),
            out var parsed)
            ? parsed
            : DateTimeOffset.UtcNow;
        return (kind, new EngineWorkerFailure(
            code,
            ReadString(engineEvent, "cause"),
            ReadString(engineEvent, "message") ?? $"Calculation engine failed ({code}).",
            ReadString(engineEvent, "reason"),
            ReadString(engineEvent, "threshold"),
            ReadInt(engineEvent, "attempt"),
            ReadInt(engineEvent, "maxAttempts"),
            ReadString(engineEvent, "outcome"),
            occurredAt,
            ReadInt(engineEvent, "pendingCommands")));
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int ReadInt(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var number)
            ? number
            : 0;
}
