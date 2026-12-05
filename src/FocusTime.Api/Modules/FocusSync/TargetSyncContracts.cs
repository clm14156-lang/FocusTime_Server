using System.Text.Json.Serialization;

namespace FocusTime.Api.Modules.FocusSync;

// Editable target aggregate. Focus history continues using FocusRecordPayload snapshots.
public sealed record TargetBundle(TargetData Target, IReadOnlyList<TargetTaskData> Tasks);
public sealed record TargetData(string TargetId, string Name, bool IsArchived, int SortOrder,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    public DateTimeOffset? ArchivedAtUtc { get; init; }
    public string? IconFileName { get; init; }
    public string? IconColorHex { get; init; }
    public string? Remark { get; init; }
    public int? TargetDurationMinutes { get; init; }
}
public sealed record TargetTaskData(string TaskId, string TargetId, string Name, bool IsCompleted, int SortOrder,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    public DateTimeOffset? CompletedAtUtc { get; init; }
    public string Description { get; init; } = "";
    public string? FlagColor { get; init; }
    public IReadOnlyList<TargetSubTaskData> SubTasks { get; init; } = [];
}
public sealed record TargetSubTaskData(string Id, string TaskId, string Title, bool IsCompleted, int SortOrder,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc)
{
    public string? FlagColor { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TargetEdit(string Id, long LocalVersion, long BaseRevision, TargetBundle? Bundle);
public sealed record TargetDeltaPush(IReadOnlyList<TargetEdit> Edits);
public sealed record TargetReceipt(string Id, long LocalVersion, long Revision, bool Accepted, string? Code = null);
public sealed record TargetDeltaAck(IReadOnlyList<TargetReceipt> Receipts);
public sealed record TargetRemoteChange(string Id, long Revision, TargetBundle? Bundle);
public sealed record TargetDeltaPage(long NextCursor, bool HasMore, IReadOnlyList<TargetRemoteChange> Changes);
public sealed record StoredTarget(string Id, long Revision, string? Bundle, string? Hash);
