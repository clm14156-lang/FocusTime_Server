using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FocusTime.Api.Modules.FocusSync;
using FocusTime.Api.Modules.FocusSync.Contracts;
using FocusTime.Api.Modules.Identity.Contracts;
using Microsoft.EntityFrameworkCore;

namespace FocusTime.Api.Tests;

public sealed class TargetSyncTests
{
    private static TargetBundle Goal(string id = "goal")
    {
        var now = DateTimeOffset.UtcNow;
        return new(new(id, "目标", false, 0, now, now) { Remark = "备注", IconFileName = "folder.png", IconColorHex = "#123456" },
            [new("task-" + id, id, "任务", false, 0, now, now)
            { Description = "任务说明", FlagColor = "priority_1",
                SubTasks = [new("sub-" + id, "task-" + id, "子任务", true, 0, now, now) { FlagColor = "red" }] }]);
    }

    private static async Task<HttpResponseMessage> Request(HttpClient client, TokenResponse user, HttpMethod method,
        string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user.AccessToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }
    private static async Task<TargetDeltaAck> Push(HttpClient c, TokenResponse u, params TargetEdit[] edits)
    {
        using var response = await Request(c, u, HttpMethod.Post, "/api/v1/sync/targets/push", new TargetDeltaPush(edits));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("no-store", response.Headers.CacheControl!.ToString());
        return (await response.Content.ReadFromJsonAsync<TargetDeltaAck>())!;
    }
    private static async Task<TargetDeltaPage> Pull(HttpClient c, TokenResponse u, long cursor = 0)
    {
        using var response = await Request(c, u, HttpMethod.Get, "/api/v1/sync/targets/changes?cursor=" + cursor);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TargetDeltaPage>())!;
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task AnotherDeviceRestoresMetadataAndFullTaskTreeWhileOldSessionIsRejected()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient();
        var a = await FocusSyncTests.SignIn(c, f); var goal = Goal();
        Assert.True(Assert.Single((await Push(c, a, new TargetEdit("goal", 1, 0, goal))).Receipts).Accepted);
        using var login = await c.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(a.User.Email, "SyncTest12345", new(Guid.NewGuid(), "PC B", "Windows", "4")));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var b = (await login.Content.ReadFromJsonAsync<TokenResponse>())!;
        var restored = Assert.Single((await Pull(c, b)).Changes).Bundle!;
        Assert.Equal(goal.Target, restored.Target);
        var task = Assert.Single(restored.Tasks);
        Assert.Equal("任务说明", task.Description); Assert.True(Assert.Single(task.SubTasks).IsCompleted);
        using var denied = await Request(c, a, HttpMethod.Get, "/api/v1/sync/targets/changes");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task RetryIsIdempotentAndStaleModificationDoesNotOverwriteNewerData()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient(); var u = await FocusSyncTests.SignIn(c, f);
        var goal = Goal(); var edit = new TargetEdit("goal", 1, 0, goal);
        var first = Assert.Single((await Push(c, u, edit)).Receipts);
        var retry = Assert.Single((await Push(c, u, edit)).Receipts);
        Assert.Equal(first.Revision, retry.Revision); Assert.True(retry.Accepted);
        var changed = goal with { Target = goal.Target with { Name = "新名称" } };
        var updated = Assert.Single((await Push(c, u, new TargetEdit("goal", 2, first.Revision, changed))).Receipts);
        Assert.True(updated.Accepted);
        var stale = Assert.Single((await Push(c, u, new TargetEdit("goal", 3, first.Revision, goal))).Receipts);
        Assert.False(stale.Accepted); Assert.Equal("targets_changed", stale.Code);
        Assert.Equal("新名称", Assert.Single((await Pull(c, u)).Changes).Bundle!.Target.Name);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task ArchiveAndRestorePreserveTasksAndHistoricalFocus()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient(); var u = await FocusSyncTests.SignIn(c, f);
        var goal = Goal(); await Push(c, u, new TargetEdit("goal", 1, 0, goal));
        var op = FocusSyncTests.Op(FocusSyncTests.Record() with { TargetId = "goal" }); await FocusSyncTests.Push(c, u, op);
        var archived = goal with { Target = goal.Target with { IsArchived = true, ArchivedAtUtc = DateTimeOffset.UtcNow } };
        await Push(c, u, new TargetEdit("goal", 2, 1, archived));
        var cloud = Assert.Single((await Pull(c, u)).Changes);
        Assert.True(cloud.Bundle!.Target.IsArchived); Assert.Single(cloud.Bundle.Tasks);
        Assert.False((await db.FocusRecords.AsNoTracking().SingleAsync()).IsDeleted);
        await Push(c, u, new TargetEdit("goal", 3, cloud.Revision, goal));
        Assert.False(Assert.Single((await Pull(c, u)).Changes).Bundle!.Target.IsArchived);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task DeletionPurgesCloudHistoryAndOldSnapshotsAndRejectsOfflineResurrection()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient(); var u = await FocusSyncTests.SignIn(c, f);
        var goal = Goal(); await Push(c, u, new TargetEdit("goal", 1, 0, goal));
        var op = FocusSyncTests.Op(FocusSyncTests.Record() with { TargetId = "goal" }); await FocusSyncTests.Push(c, u, op);
        var deletion = Assert.Single((await Push(c, u, new TargetEdit("goal", 2, 0, null))).Receipts);
        Assert.True(deletion.Accepted); Assert.Null(Assert.Single((await Pull(c, u)).Changes).Bundle);
        var record = await db.FocusRecords.AsNoTracking().SingleAsync();
        Assert.True(record.IsDeleted); Assert.Equal("{}", record.PayloadJson);
        Assert.All(await db.FocusChanges.AsNoTracking().ToListAsync(), x => { Assert.True(x.IsDeleted); Assert.Equal("{}", x.PayloadJson); });
        var stale = Assert.Single((await Push(c, u, new TargetEdit("goal", 3, deletion.Revision, goal))).Receipts);
        Assert.False(stale.Accepted); Assert.Equal("target_deleted", stale.Code);
        var oldFocus = Assert.Single((await FocusSyncTests.Push(c, u, FocusSyncTests.Op(
            FocusSyncTests.Record() with { TargetId = "goal" }))).Results);
        Assert.Equal(SyncOperationStatus.Rejected, oldFocus.Status); Assert.Equal("target_deleted", oldFocus.Code);
        var repeat = Assert.Single((await Push(c, u, new TargetEdit("goal", 2, 0, null))).Receipts);
        Assert.Equal(deletion.Revision, repeat.Revision);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task DeleteBeforeFirstUploadAlsoDeletesLegacyHistoryAndBlocksTheOldTarget()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient(); var u = await FocusSyncTests.SignIn(c, f);
        await FocusSyncTests.Push(c, u, FocusSyncTests.Op(FocusSyncTests.Record() with { TargetId = "goal" }));
        await Push(c, u, new TargetEdit("goal", 1, 0, null));
        Assert.True((await db.FocusRecords.AsNoTracking().SingleAsync()).IsDeleted);
        Assert.Equal("target_deleted", Assert.Single((await Push(c, u, new TargetEdit("goal", 2, 0, Goal()))).Receipts).Code);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task AccountsHaveIndependentTargetsTombstonesAndVersionNumbers()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient();
        var a = await FocusSyncTests.SignIn(c, f, "a@example.test"); var b = await FocusSyncTests.SignIn(c, f, "b@example.test");
        await Push(c, a, new TargetEdit("goal", 1, 0, null));
        Assert.Empty((await Pull(c, b)).Changes);
        Assert.True(Assert.Single((await Push(c, b, new TargetEdit("goal", 1, 0, Goal()))).Receipts).Accepted);
        Assert.NotNull(Assert.Single((await Pull(c, b)).Changes).Bundle);
        Assert.Null(Assert.Single((await Pull(c, a)).Changes).Bundle);
        using var versions = await Request(c, b, HttpMethod.Get, "/api/v1/sync/versions");
        var version = await versions.Content.ReadFromJsonAsync<FocusSyncController.SyncVersions>();
        Assert.Equal(1, version!.Targets);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task InvalidRelationsDuplicateIdsPathTraversalAndGuestAccessAreRejected()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient(); var u = await FocusSyncTests.SignIn(c, f);
        using var guest = await c.GetAsync("/api/v1/sync/targets/changes");
        Assert.Equal(HttpStatusCode.Unauthorized, guest.StatusCode);
        var goal = Goal();
        foreach (var invalid in new[] {
            goal with { Target = goal.Target with { IconFileName = "../secret" } },
            goal with { Tasks = [goal.Tasks[0] with { TargetId = "other" }] },
            goal with { Tasks = [goal.Tasks[0], goal.Tasks[0]] } })
        {
            using var response = await Request(c, u, HttpMethod.Post, "/api/v1/sync/targets/push",
                new TargetDeltaPush([new TargetEdit("goal", 1, 0, invalid)]));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.Empty((await Pull(c, u)).Changes);
        using var badCursor = await Request(c, u, HttpMethod.Get, "/api/v1/sync/targets/changes?cursor=-1");
        Assert.Equal(HttpStatusCode.BadRequest, badCursor.StatusCode);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task BoundedPagesKeepProgressAndTaskIdsCannotMoveBetweenGoals()
    {
        await using var d = await TestDatabase.CreateAsync(); await using var db = d.CreateContext(); await db.Database.MigrateAsync();
        await using var f = new ApiFactory(d.ConnectionString); using var c = f.CreateClient(); var u = await FocusSyncTests.SignIn(c, f);
        await Push(c, u, Enumerable.Range(0, 20).Select(i => new TargetEdit("g" + i, 1, 0, Goal("g" + i))).ToArray());
        await Push(c, u, new TargetEdit("extra", 1, 0, Goal("extra")));
        var page = await Pull(c, u); Assert.Equal(20, page.Changes.Count); Assert.True(page.HasMore);
        var last = await Pull(c, u, page.NextCursor); Assert.Single(last.Changes); Assert.False(last.HasMore);
        var stolen = Goal("stolen") with { Tasks = [Goal("g0").Tasks[0] with { TargetId = "stolen" }] };
        Assert.Equal("task_id_conflict", Assert.Single((await Push(c, u, new TargetEdit("stolen", 1, 0, stolen))).Receipts).Code);
    }
}
