using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Security.Claims;
using FocusTime.Api.Modules.FocusSync;
using FocusTime.Api.Modules.Sessions;
using FocusTime.Api.Modules.Identity;
using FocusTime.Api.Modules.Identity.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace FocusTime.Api.Tests;

public sealed class SinglePcSessionTests
{
    private const string Email = "single-pc@example.test";
    private const string Password = "SinglePc12345";

    private static async Task Register(HttpClient client, ApiFactory factory)
    {
        var code = await (await client.PostAsJsonAsync("/api/v1/auth/registration-code", new { email = Email }))
            .Content.ReadFromJsonAsync<EmailChallengeResponse>();
        var response = await client.PostAsJsonAsync("/api/v1/auth/register",
            new RegisterRequest(Email, code!.ChallengeId, factory.Mail.Code(Email), Password));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static async Task<TokenResponse> Login(HttpClient client, string operatingSystem = "Windows")
    {
        var response = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(Email, Password, new(Guid.NewGuid(), "test", operatingSystem, "1.0")));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<TokenResponse>())!;
    }

    private static async Task<HttpResponseMessage> Me(HttpClient client, TokenResponse token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        return await client.SendAsync(request);
    }

    private static async Task AssertReplaced(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(body.GetProperty("code").GetString(), new[] { "authentication_required", "invalid_session" });
        Assert.Equal(SessionKinds.Replaced, body.GetProperty("reason").GetString());
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task NewPcLogin_RevokesOldAccessAndRefresh_PreservesWebAndAdmin()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var first = await Login(client);
        var web = await Login(client, "Web");
        await using var scope = factory.Services.CreateAsyncScope();
        var administrator = await scope.ServiceProvider.GetRequiredService<AccountService>()
            .LoginAdministratorAsync(new(Email, Password, new(Guid.NewGuid(), "admin", "Web Admin", "1.0")), _ => true, default);
        var second = await Login(client);
        await AssertReplaced(await Me(client, first));
        await AssertReplaced(await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(first.RefreshToken, Guid.NewGuid())));
        Assert.Equal(HttpStatusCode.OK, (await Me(client, second)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Me(client, web)).StatusCode);
        using var adminRequest = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
        adminRequest.Headers.Authorization = new("Bearer", administrator.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(adminRequest)).StatusCode);
        Assert.Equal(1, await db.LoginSessions.CountAsync(x => x.ClientKind == SessionKinds.Pc && x.RevokedAtUtc == null));
        Assert.Equal(1, await db.LoginSessions.CountAsync(x => x.ClientKind == SessionKinds.Web && x.RevokedAtUtc == null));
        Assert.Equal(1, await db.LoginSessions.CountAsync(x => x.ClientKind == SessionKinds.Admin && x.RevokedAtUtc == null));
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task ConcurrentPcLogins_LeaveExactlyOneUsableSession()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var tokens = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Login(client)));
        Assert.Equal(1, await db.LoginSessions.CountAsync(x => x.ClientKind == SessionKinds.Pc && x.RevokedAtUtc == null));
        var results = await Task.WhenAll(tokens.Select(token => Me(client, token)));
        Assert.Single(results, response => response.StatusCode == HttpStatusCode.OK);
        foreach (var response in results.Where(response => response.StatusCode != HttpStatusCode.OK)) await AssertReplaced(response);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task RequestAuthenticatedBeforeReplacement_IsRejectedAtItsTransactionalSessionCheck()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var first = await Login(client);
        await Login(client);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] {
            new Claim(ClaimTypes.NameIdentifier, first.User.Id.ToString()),
            new Claim("sid", first.SessionId.ToString()) }, "test"));
        // Model a request whose middleware ran before the new login committed.
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            var error = await Assert.ThrowsAsync<AuthFault>(() => AccountTransactions.LockSessionAsync(
                db, TimeProvider.System, principal, "Bearer " + first.AccessToken, default));
            Assert.Equal(SessionKinds.Replaced, error.Code);
        }
        await using var scope = factory.Services.CreateAsyncScope();
        var sync = scope.ServiceProvider.GetRequiredService<FocusSyncService>();
        var syncError = await Assert.ThrowsAsync<AuthFault>(() => sync.ChangesAsync(
            first.User.Id, first.SessionId, null, 50, default));
        Assert.Equal(SessionKinds.Replaced, syncError.Code);
        Assert.Equal(0, await db.FocusRecords.CountAsync());
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task FailedLogin_DoesNotRevokeTheExistingPcSession()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var first = await Login(client);
        var failure = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(Email, "WrongPassword123", new(Guid.NewGuid(), "other", "Windows", "1.0")));
        Assert.Equal(HttpStatusCode.Unauthorized, failure.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Me(client, first)).StatusCode);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task RefreshReplayRecovery_CannotResurrectAReplacedSession()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var first = await Login(client);
        var request = new RefreshRequest(first.RefreshToken, Guid.NewGuid());
        var refreshed = await client.PostAsJsonAsync("/api/v1/auth/refresh", request);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var rotated = (await refreshed.Content.ReadFromJsonAsync<TokenResponse>())!;
        await Login(client);
        await AssertReplaced(await client.PostAsJsonAsync("/api/v1/auth/refresh", request));
        await AssertReplaced(await client.PostAsJsonAsync("/api/v1/auth/refresh", new RefreshRequest(rotated.RefreshToken, Guid.NewGuid())));
    }

    [Fact]
    public async Task RemovedNotificationEndpoint_Returns404()
    {
        await using var factory = new ApiFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/sync/notifications")).StatusCode);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task DatabaseConstraint_RejectsASecondUnrevokedPcEvenWithoutTheLoginService()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        await Login(client);
        var first = await db.LoginSessions.AsNoTracking().SingleAsync();
        db.LoginSessions.Add(new()
        {
            UserId = first.UserId, DeviceId = first.DeviceId, SecurityStamp = first.SecurityStamp,
            ClientKind = SessionKinds.Pc, AccessHash = new string('F', 64), CreatedAtUtc = first.CreatedAtUtc,
            LastSeenAtUtc = first.LastSeenAtUtc, AccessExpiresAtUtc = first.AccessExpiresAtUtc, ExpiresAtUtc = first.ExpiresAtUtc
        });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal("ux_sessions_one_pc", Assert.IsType<Npgsql.PostgresException>(error.InnerException).ConstraintName);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task BrowserSession_CannotBeUsedForPcCloudSyncOrPcMembershipProofs()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var pc = await Login(client);
        var web = await Login(client, "Web");
        client.DefaultRequestHeaders.Authorization = new("Bearer", web.AccessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/me/membership")).StatusCode);
        foreach (var path in new[] { "/api/v1/sync/versions", "/api/v1/sync/focus-records/changes", "/api/v1/sync/website-rules/changes" })
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/me/entitlement-lease", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Me(client, pc)).StatusCode);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task PcReplacement_ExcludesTheOldPcFromQuota_AndQuotaFailureDoesNotRevokeIt()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        await db.Database.MigrateAsync();
        await using var factory = new ApiFactory(database.ConnectionString);
        using var client = factory.CreateClient();
        await Register(client, factory);
        var first = await Login(client);
        var pc = await db.LoginSessions.AsNoTracking().SingleAsync();
        LoginSession Browser() => new()
        {
            UserId = pc.UserId, DeviceId = pc.DeviceId, SecurityStamp = pc.SecurityStamp, ClientKind = SessionKinds.Web,
            AccessHash = Guid.NewGuid().ToString("N").PadRight(64, 'A'), CreatedAtUtc = pc.CreatedAtUtc,
            LastSeenAtUtc = pc.LastSeenAtUtc, AccessExpiresAtUtc = pc.AccessExpiresAtUtc, ExpiresAtUtc = pc.ExpiresAtUtc
        };
        db.LoginSessions.AddRange(Enumerable.Range(0, 99).Select(_ => Browser()));
        await db.SaveChangesAsync();
        var second = await Login(client);
        await AssertReplaced(await Me(client, first));
        db.LoginSessions.Add(Browser());
        await db.SaveChangesAsync();
        var refused = await client.PostAsJsonAsync("/api/v1/auth/login",
            new LoginRequest(Email, Password, new(Guid.NewGuid(), "another PC", "Windows", "1.0")));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Me(client, second)).StatusCode);
    }

    [PostgresFact, Trait("Category", "PostgreSQL")]
    public async Task Migration_PreservesBrowserAndAdmin_RevokesOnlyOlderPcSessions()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        var previous = db.Database.GetMigrations().TakeWhile(id => !id.EndsWith("_SinglePcSession", StringComparison.Ordinal)).Last();
        await db.GetService<IMigrator>().MigrateAsync(previous);
        var user = new AppUser { Id = Guid.NewGuid(), Email = Email, NormalizedEmail = Email.ToUpperInvariant(),
            UserName = Email, NormalizedUserName = Email.ToUpperInvariant(), EmailConfirmed = true, SecurityStamp = Guid.NewGuid().ToString("N") };
        db.Users.Add(user);
        var now = DateTimeOffset.UtcNow;
        var ids = new List<Guid>();
        foreach (var os in new[] { "Windows", "Windows", "Web", "Web Admin" })
        {
            var device = new LoginDevice { UserId = user.Id, InstallationId = Guid.NewGuid(), Name = os,
                OperatingSystem = os, ClientVersion = "1", CreatedAtUtc = now, LastSeenAtUtc = now };
            db.LoginDevices.Add(device);
            await db.SaveChangesAsync();
            var id = Guid.NewGuid();
            var hash = id.ToString("N") + id.ToString("N");
            var created = now.AddMinutes(ids.Count);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO identity.sessions ("Id","UserId","DeviceId","SecurityStamp","AccessHash","AccessExpiresAtUtc","CreatedAtUtc","LastSeenAtUtc","ExpiresAtUtc")
                VALUES ({id},{user.Id},{device.Id},{user.SecurityStamp},{hash},{now.AddMinutes(15)},{created},{created},{now.AddDays(30)})
                """);
            if (os != "Web Admin")
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO identity.refresh_credentials ("Id","SessionId","TokenHash") VALUES ({Guid.NewGuid()},{id},{hash})
                    """);
            ids.Add(id);
        }
        await db.Database.MigrateAsync();
        var rows = await db.LoginSessions.AsNoTracking().ToDictionaryAsync(x => x.Id);
        Assert.Equal(SessionKinds.Replaced, rows[ids[0]].RevocationReason);
        Assert.NotNull(rows[ids[0]].RevokedAtUtc);
        Assert.Null(rows[ids[1]].RevokedAtUtc);
        Assert.Equal(SessionKinds.Pc, rows[ids[1]].ClientKind);
        Assert.Equal(SessionKinds.Web, rows[ids[2]].ClientKind);
        Assert.Null(rows[ids[2]].RevokedAtUtc);
        Assert.Equal(SessionKinds.Admin, rows[ids[3]].ClientKind);
        Assert.Null(rows[ids[3]].RevokedAtUtc);
        Assert.False(db.Database.HasPendingModelChanges());
    }
}
