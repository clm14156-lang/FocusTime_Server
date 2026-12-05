using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FocusTime.Api.Infrastructure.Persistence;
using FocusTime.Api.Modules.Identity;
using FocusTime.Api.Modules.Sessions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FocusTime.Api.Modules.FocusSync;

[ApiController, Authorize(Policy = SessionKinds.PcPolicy)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/v1/sync/targets")]
public sealed class TargetsSyncController(AppDbContext db, TimeProvider clock) : ControllerBase
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private Guid UserId => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    [HttpGet("changes")]
    public async Task<TargetDeltaPage> Changes(long cursor = 0, CancellationToken token = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await AccountTransactions.LockSessionAsync(db, clock, User, Request.Headers.Authorization.ToString(), token);
        var revision = await RevisionAsync(token);
        if (cursor < 0 || cursor > revision) throw FocusCursorCodec.Invalid();
        var rows = await db.Database.SqlQuery<StoredTarget>($"""
            SELECT target_id AS "Id",revision AS "Revision",bundle::text AS "Bundle",bundle_hash AS "Hash"
            FROM focus.targets WHERE user_id={UserId} AND revision>{cursor} ORDER BY revision LIMIT 21
            """).ToListAsync(token);
        var changes = new List<TargetRemoteChange>();
        var bytes = 0;
        foreach (var row in rows.Take(20))
        {
            var size = row.Bundle is null ? 128 : Encoding.UTF8.GetByteCount(row.Bundle);
            if (changes.Count > 0 && bytes + size > 512_000) break;
            changes.Add(new(row.Id, row.Revision, row.Bundle is null ? null : JsonSerializer.Deserialize<TargetBundle>(row.Bundle, Json)));
            bytes += size;
        }
        var more = changes.Count < rows.Count;
        await transaction.CommitAsync(token);
        return new(more ? changes[^1].Revision : revision, more, changes);
    }

    [HttpPost("push")]
    [RequestSizeLimit(1_048_576)]
    public async Task<TargetDeltaAck> Push(TargetDeltaPush request, CancellationToken token)
    {
        if (request.Edits is not { Count: >= 1 and <= 20 } ||
            request.Edits.Any(e => e is null || !Id(e.Id) || e.LocalVersion < 1 || e.BaseRevision < 0 ||
                e.Bundle is { } b && (b.Target is null || b.Target.TargetId != e.Id || !Valid(b))) ||
            request.Edits.Select(e => e.Id).Distinct(StringComparer.Ordinal).Count() != request.Edits.Count)
            throw new AuthFault(400, "validation_failed", "Invalid target edits.");
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        await AccountTransactions.LockSessionAsync(db, clock, User, Request.Headers.Authorization.ToString(), token);
        var revision = await RevisionAsync(token);
        var results = new List<TargetReceipt>();
        foreach (var edit in request.Edits)
        {
            var current = await db.Database.SqlQuery<StoredTarget>($"""
                SELECT target_id AS "Id",revision AS "Revision",bundle::text AS "Bundle",bundle_hash AS "Hash"
                FROM focus.targets WHERE user_id={UserId} AND target_id={edit.Id}
                """).SingleOrDefaultAsync(token);
            var bundle = edit.Bundle is null ? null : edit.Bundle with
            {
                Tasks = edit.Bundle.Tasks.OrderBy(t => t.SortOrder).ThenBy(t => t.TaskId, StringComparer.Ordinal)
                    .Select(t => t with { SubTasks = t.SubTasks.OrderBy(s => s.SortOrder).ThenBy(s => s.Id, StringComparer.Ordinal).ToArray() }).ToArray()
            };
            var json = bundle is null ? null : JsonSerializer.Serialize(bundle, Json);
            if (json is not null && Encoding.UTF8.GetByteCount(json) > 512_000)
            {
                results.Add(new(edit.Id, edit.LocalVersion, current?.Revision ?? 0, false, "payload_too_large"));
                continue;
            }
            var hash = json is null ? null : AuthSecurity.Hash(json);
            if (current is not null && current.Hash == hash)
            {
                results.Add(new(edit.Id, edit.LocalVersion, current.Revision, true));
                continue;
            }
            // Permanent deletion wins even over a stale update or a delete before first upload.
            if (bundle is not null && (current is { Bundle: null } || current?.Revision != edit.BaseRevision && (current is not null || edit.BaseRevision != 0)))
            {
                results.Add(new(edit.Id, edit.LocalVersion, current?.Revision ?? 0, false,
                    current is { Bundle: null } ? "target_deleted" : "targets_changed"));
                continue;
            }
            if (bundle is not null && await HasForeignTaskIdsAsync(bundle, token))
            {
                results.Add(new(edit.Id, edit.LocalVersion, current?.Revision ?? 0, false, "task_id_conflict"));
                continue;
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO focus.targets(user_id,target_id,revision,bundle,bundle_hash)
                VALUES({UserId},{edit.Id},{++revision},CAST({json} AS jsonb),{hash})
                ON CONFLICT(user_id,target_id) DO UPDATE SET revision=excluded.revision,bundle=excluded.bundle,bundle_hash=excluded.bundle_hash
                """, token);
            if (bundle is null) await PurgeFocusAsync(edit.Id, token);
            results.Add(new(edit.Id, edit.LocalVersion, revision, true));
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO focus.target_sync_states(user_id,revision) VALUES({UserId},{revision})
            ON CONFLICT(user_id) DO UPDATE SET revision=excluded.revision
            """, token);
        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        return new(results);
    }

    private Task<long> RevisionAsync(CancellationToken token) => db.Database.SqlQuery<long>($"""
        SELECT revision AS "Value" FROM focus.target_sync_states WHERE user_id={UserId}
        """).SingleOrDefaultAsync(token);

    private async Task<bool> HasForeignTaskIdsAsync(TargetBundle bundle, CancellationToken token)
    {
        var others = await db.Database.SqlQuery<StoredTarget>($"""
            SELECT target_id AS "Id",revision AS "Revision",bundle::text AS "Bundle",bundle_hash AS "Hash"
            FROM focus.targets WHERE user_id={UserId} AND target_id<>{bundle.Target.TargetId} AND bundle IS NOT NULL
            """).ToListAsync(token);
        var tasks = bundle.Tasks.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
        var children = bundle.Tasks.SelectMany(t => t.SubTasks).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        return others.Any(o => JsonSerializer.Deserialize<TargetBundle>(o.Bundle!, Json)!.Tasks
            .Any(t => tasks.Contains(t.TaskId) || t.SubTasks.Any(s => children.Contains(s.Id))));
    }

    private async Task PurgeFocusAsync(string targetId, CancellationToken token)
    {
        var records = await db.FocusRecords.FromSqlInterpolated($"""
            SELECT r.* FROM focus.records r WHERE r."UserId"={UserId} AND
                (r."PayloadJson"->>'targetId'={targetId} OR EXISTS(
                    SELECT 1 FROM focus.changes c WHERE c."UserId"=r."UserId" AND c."RecordId"=r."RecordId"
                    AND c."PayloadJson"->>'targetId'={targetId}))
            """).ToListAsync(token);
        if (records.Count == 0) return;
        var state = await db.FocusSyncStates.SingleOrDefaultAsync(s => s.UserId == UserId, token);
        if (state is null) { state = new() { UserId = UserId }; db.FocusSyncStates.Add(state); }
        foreach (var record in records)
        {
            // Scrub old pagination snapshots too: a replay must not return deleted task/history data.
            await db.FocusChanges.Where(c => c.UserId == UserId && c.RecordId == record.RecordId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(c => c.IsDeleted, true).SetProperty(c => c.PayloadJson, "{}"), token);
            record.IsDeleted = true;
            record.PayloadJson = "{}";
            record.PayloadHash = AuthSecurity.Hash("null");
            record.Revision = ++state.LastRevision;
            record.ReceivedAtUtc = clock.GetUtcNow();
            db.FocusChanges.Add(new() { UserId = UserId, RecordId = record.RecordId, Revision = record.Revision,
                SourceDeviceId = record.SourceDeviceId, IsDeleted = true, PayloadJson = "{}", ReceivedAtUtc = record.ReceivedAtUtc });
        }
    }

    private static bool Id(string? s) => Text(s, 128) && !string.IsNullOrWhiteSpace(s);
    private static bool Text(string? s, int max) => s is not null && s.Length <= max && !s.Contains('\0');
    private static bool Color(string? s) => s is null || s.Length == 7 && s[0] == '#' && s.Skip(1).All(Uri.IsHexDigit);
    private static bool Valid(TargetBundle b) => b.Target is { } t && Id(t.TargetId) &&
        Text(t.Name, 4096) && !string.IsNullOrWhiteSpace(t.Name) && t.SortOrder >= 0 &&
        (t.Remark is null || Text(t.Remark, 150)) && Color(t.IconColorHex) &&
        (t.IconFileName is null || Text(t.IconFileName, 255) && t.IconFileName.Length > 0 &&
            !t.IconFileName.Contains('/') && !t.IconFileName.Contains('\\') && !t.IconFileName.Contains("..") && !t.IconFileName.Contains(':')) &&
        t.TargetDurationMinutes is not (<= 0 or > 599940) && b.Tasks is { Count: <= 5000 } &&
        b.Tasks.All(task => task is not null && Id(task.TaskId) && task.TargetId == t.TargetId &&
            Text(task.Name, 4096) && !string.IsNullOrWhiteSpace(task.Name) && Text(task.Description, 65536) &&
            task.SortOrder >= 0 && (task.FlagColor is null || Text(task.FlagColor, 128)) && task.SubTasks is { Count: <= 20 } &&
            task.SubTasks.All(s => s is not null && Id(s.Id) && s.TaskId == task.TaskId &&
                Text(s.Title, 4096) && !string.IsNullOrWhiteSpace(s.Title) && s.SortOrder >= 0 &&
                (s.FlagColor is null || Text(s.FlagColor, 128)))) &&
        b.Tasks.Select(task => task.TaskId).Distinct(StringComparer.Ordinal).Count() == b.Tasks.Count &&
        b.Tasks.SelectMany(task => task.SubTasks).Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() == b.Tasks.Sum(task => task.SubTasks.Count);
}
