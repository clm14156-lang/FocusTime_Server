using System.Security.Cryptography;
using FocusTime.Api.Modules.Sessions;
using FocusTime.Api.Modules.Sessions.Contracts;
using FocusTime.Api.Infrastructure.Persistence;
using FocusTime.Api.Modules.Identity.Contracts;
using FocusTime.Api.Modules.Membership;
using FocusTime.Api.Modules.Admin;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace FocusTime.Api.Modules.Identity;

public sealed class AccountService(AppDbContext db, UserManager<AppUser> users, AuthSecurity security,
    IEmailSender mail, TimeProvider clock, ILogger<AccountService> logger, LoginProtection loginProtection,
    MembershipService memberships, AdminAlertSignals alerts, IHttpContextAccessor http)
{
    // PostgreSQL timestamps have microsecond precision. Milliseconds also make replay responses exact.
    private DateTimeOffset Now => DateTimeOffset.FromUnixTimeMilliseconds(clock.GetUtcNow().ToUnixTimeMilliseconds());
    private static string Normalize(string email) => email.Trim().Normalize().ToUpperInvariant();
    private static AuthFault InvalidCode() => new(400, "invalid_code", "The verification code is invalid or expired.");
    private static AuthFault InvalidSession() => new(401, "invalid_session", "Please sign in again.");
    private static UserProfile Profile(AppUser user) => new(user.Id, user.Email!, user.EmailConfirmed);

    // Every mutation for one account uses the same transaction-scoped lock, across API instances.
    // Hash collisions only serialize unrelated accounts; they never grant access.
    private Task LockAsync(string email, CancellationToken ct)
    {
        return AccountTransactions.LockAsync(db, email, ct);
    }

    public async Task<EmailChallengeResponse> SendCodeAsync(string email, string purpose, CancellationToken ct)
    {
        email = Normalize(email);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(email, ct);
        var recent = await db.EmailChallenges.Where(x => x.Email == email &&
            x.CreatedAtUtc > Now.AddHours(-1)).ToListAsync(ct);
        var securityCodes = await db.SecurityChallenges.Where(x => x.Email == email && x.CreatedAtUtc > Now.AddHours(-1))
            .Select(x => x.CreatedAtUtc).ToListAsync(ct);
        recent.AddRange(securityCodes.Select(created => new EmailChallenge { CreatedAtUtc = created }));
        var last = recent.OrderByDescending(x => x.CreatedAtUtc).FirstOrDefault();
        if (last is not null && last.CreatedAtUtc > Now.AddSeconds(-60) || recent.Count >= 5)
        {
            var until = recent.Count >= 5 ? recent.Min(x => x.CreatedAtUtc).AddHours(1)
                : last!.CreatedAtUtc.AddSeconds(60);
            throw new AuthFault(429, "email_rate_limited", "Please wait before requesting another code.",
                Math.Max(1, (int)Math.Ceiling((until - Now).TotalSeconds)));
        }
        var challenge = new EmailChallenge { Email = email, Purpose = purpose,
            CreatedAtUtc = Now, ExpiresAtUtc = Now.AddMinutes(10) };
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6",
            System.Globalization.CultureInfo.InvariantCulture);
        challenge.CodeHash = security.CodeHash(challenge, code);
        foreach (var previous in recent.Where(x => x.Purpose == purpose)) previous.Consumed = true;
        db.EmailChallenges.Add(challenge);
        // Unknown reset accounts receive the same challenge shape, but no email and no usable ticket.
        if (purpose == "register" || await users.FindByEmailAsync(email) is { ClosedAtUtc: null })
        {
            try
            {
                await mail.SendCodeAsync(email, purpose, code, ct);
                if (purpose == "register") alerts.RecordRegistrationMail(true);
            }
            catch (Exception error) when (purpose == "register" && error is not OperationCanceledException)
            {
                alerts.RecordRegistrationMail(false);
                throw;
            }
            catch (AuthFault fault) when (purpose == "reset" && fault.Code == "email_unavailable")
            {
                // Do not reveal account existence through different SMTP failure responses.
                logger.LogWarning("Password recovery email delivery failed. Retry after the email cooldown.");
            }
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(challenge.Id, challenge.ExpiresAtUtc, 60);
    }

    private async Task<EmailChallenge> VerifyCodeAsync(Guid id, string purpose, string code,
        string? email, CancellationToken ct)
    {
        var found = await db.EmailChallenges.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (found is null) throw InvalidCode();
        await LockAsync(found.Email, ct);
        var challenge = await db.EmailChallenges.SingleAsync(x => x.Id == id, ct);
        if (challenge.Purpose != purpose || (email is not null && challenge.Email != Normalize(email)) ||
            challenge.Consumed || challenge.ExpiresAtUtc <= Now || challenge.Attempts >= 5)
            throw InvalidCode();
        challenge.Attempts++;
        if (!AuthSecurity.Equal(challenge.CodeHash, security.CodeHash(challenge, code)))
        {
            // Persist failed attempts even though the caller's transaction will roll back.
            await db.SaveChangesAsync(ct);
            await db.Database.CurrentTransaction!.CommitAsync(ct);
            throw InvalidCode();
        }
        return challenge;
    }

    private async Task<AppUser> RegisterUserAsync(RegisterRequest request, CancellationToken ct)
    {
        var challenge = await VerifyCodeAsync(request.ChallengeId, "register", request.Code, request.Email, ct);
        if (await users.FindByEmailAsync(challenge.Email) is not null)
            throw new AuthFault(409, "email_registered", "This email is already registered.");
        var user = new AppUser { Email = request.Email.Trim(), UserName = request.Email.Trim(),
            EmailConfirmed = true, LockoutEnabled = true };
        Check(await users.CreateAsync(user, request.Password));
        challenge.Consumed = true;
        return user;
    }

    public async Task<UserProfile> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await RegisterUserAsync(request, ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Profile(user);
    }

    public async Task<TokenResponse> RegisterWithSessionAsync(RegisterRequest request, CancellationToken ct)
    {
        security.EnsureConfigured();
        var device = request.Device;
        if (device is null || device.InstallationId == Guid.Empty)
            throw new AuthFault(400, "invalid_device", "InstallationId is required.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await RegisterUserAsync(request, ct);
        var (session, access, refresh) = await CreateSessionAsync(user, device, false, ct);
        var response = Response(session, user, access, refresh!);
        if (request.Source == "website")
        {
            try
            {
                await memberships.StageRegistrationTrialAsync(user.Id, ct);
                await db.SaveChangesAsync(ct);
                response = response with { User = await memberships.ApplyAsync(response.User, ct, includeStatus: true) };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not grant the registration trial for user {UserId}.", user.Id);
                throw;
            }
        }
        else
        {
            response = response with { User = await memberships.ApplyAsync(response.User, ct) };
        }
        // The account, consumed challenge, login credentials and registration trial commit together.
        await tx.CommitAsync(ct);
        return response;
    }

    public async Task<TokenResponse> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        var (session, user, access, refresh) = await SignInAsync(request, null, ct);
        return Response(session, user, access, refresh!);
    }

    public async Task<LoginCaptchaResponse> RefreshLoginCaptchaAsync(RefreshLoginCaptchaRequest request, CancellationToken ct)
    {
        if (request.InstallationId == Guid.Empty)
            throw new AuthFault(400, "invalid_device", "InstallationId is required.");
        var email = Normalize(request.Email);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(email, ct);
        var attempt = await loginProtection.BeginRequestAsync(email, ct);
        var captcha = loginProtection.RequiresCaptcha(attempt)
            ? await loginProtection.IssueAsync(attempt, request.InstallationId, ct)
            : null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return captcha ?? throw new AuthFault(409, "captcha_not_required", "Sign in again to continue.");
    }

    public async Task<(UserProfile User, string AccessToken, DateTimeOffset ExpiresAtUtc)> LoginAdministratorAsync(
        LoginRequest request, Func<Guid, bool> allows, CancellationToken ct)
    {
        var (session, user, access, _) = await SignInAsync(request, allows, ct);
        return (Profile(user), access, session.AccessExpiresAtUtc);
    }

    private async Task<(LoginSession Session, AppUser User, string Access, string? Refresh)> SignInAsync(
        LoginRequest request, Func<Guid, bool>? allowsAdministrator, CancellationToken ct)
    {
        security.EnsureConfigured();
        if (request.Device.InstallationId == Guid.Empty)
            throw new AuthFault(400, "invalid_device", "InstallationId is required.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var email = Normalize(request.Email);
        await LockAsync(email, ct);
        var attempt = allowsAdministrator is null ? await loginProtection.BeginRequestAsync(email, ct) : null;
        if (attempt is not null && await loginProtection.CheckAsync(attempt, request, ct) is { } captchaFault)
            throw await RejectAsync(captchaFault);

        var user = await users.FindByEmailAsync(email);
        // The administrator endpoint must not validate passwords for ordinary accounts.
        if (user is null || user.ClosedAtUtc is not null || (allowsAdministrator is not null && !allowsAdministrator(user.Id)))
        {
            // Match the expensive password hash path for unknown accounts.
            _ = users.PasswordHasher.HashPassword(new AppUser(), request.Password);
            throw await InvalidCredentialsAsync();
        }
        if (user.LockoutEnabled && user.LockoutEnd == DateTimeOffset.MaxValue)
            throw await RejectAsync(new AuthFault(403, "account_disabled", "This account has been disabled."));
        if (await users.IsLockedOutAsync(user))
            throw await RejectAsync(new AuthFault(429, "account_locked", "Too many failed attempts. Try again later.",
                Math.Max(1, (int)Math.Ceiling(((user.LockoutEnd ?? Now.AddMinutes(15)) - Now).TotalSeconds))));
        if (!await users.CheckPasswordAsync(user, request.Password) || !user.EmailConfirmed)
        {
            Check(await users.AccessFailedAsync(user));
            throw await InvalidCredentialsAsync();
        }
        Check(await users.ResetAccessFailedCountAsync(user));
        if (attempt is not null) loginProtection.ResetFailures(attempt);
        (LoginSession session, string access, string? refresh) credentials;
        try { credentials = await CreateSessionAsync(user, request.Device, allowsAdministrator is not null, ct); }
        catch (AuthFault fault) when (attempt is not null && fault.Code == "session_limit_reached")
        { throw await RejectAsync(fault); }
        await tx.CommitAsync(ct);
        return (credentials.session, user, credentials.access, credentials.refresh);

        async Task<AuthFault> RejectAsync(AuthFault fault)
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return fault;
        }

        async Task<AuthFault> InvalidCredentialsAsync()
        {
            var captcha = attempt is null ? null : await loginProtection.RecordFailureAsync(attempt, request.Device.InstallationId, ct);
            var fault = await RejectAsync(new AuthFault(401, "invalid_credentials", "Email or password is incorrect.") { Captcha = captcha });
            if (http.HttpContext?.Connection.RemoteIpAddress is { } ip)
                alerts.RecordLoginFailure(security.Derive($"alert-source:{ip}"), security.Derive($"alert-account:{email}"));
            return fault;
        }
    }

    private async Task<(LoginSession Session, string Access, string? Refresh)> CreateSessionAsync(
        AppUser user, DeviceRegistration registration, bool administrator, CancellationToken ct)
    {
        var kind = SessionKinds.For(registration, administrator);
        var active = db.LoginSessions.Where(x => x.UserId == user.Id && x.RevokedAtUtc == null &&
            x.ExpiresAtUtc > Now && x.SecurityStamp == user.SecurityStamp);
        var retained = kind == SessionKinds.Pc ? active.Where(x => x.ClientKind != SessionKinds.Pc) : active;
        if (await retained.CountAsync(ct) >= 100)
            throw new AuthFault(409, "session_limit_reached", "Sign out an existing session before signing in again.");
        var device = await db.LoginDevices.SingleOrDefaultAsync(x => x.UserId == user.Id &&
            x.InstallationId == registration.InstallationId, ct);
        if (device is null)
        {
            device = new LoginDevice { UserId = user.Id, InstallationId = registration.InstallationId,
                CreatedAtUtc = Now };
            db.LoginDevices.Add(device);
        }
        else if (await retained.CountAsync(x => x.DeviceId == device.Id, ct) >= 10)
            throw new AuthFault(409, "session_limit_reached", "Sign out an existing session on this device first.");
        device.Name = registration.Name;
        device.OperatingSystem = registration.OperatingSystem;
        device.ClientVersion = registration.ClientVersion;
        device.LastSeenAtUtc = Now;
        var now = Now;
        var expires = !administrator ? now.AddDays(30) : now.AddHours(8);
        // Both callers hold the account advisory transaction lock. Revoke and
        // create atomically; the partial unique index is a second line of defense.
        if (kind == SessionKinds.Pc)
            await db.LoginSessions.Where(x => x.UserId == user.Id && x.ClientKind == SessionKinds.Pc && x.RevokedAtUtc == null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedAtUtc, Now)
                    .SetProperty(x => x.RevocationReason, SessionKinds.Replaced), ct);
        var session = new LoginSession { UserId = user.Id, DeviceId = device.Id, ClientKind = kind,
            SecurityStamp = user.SecurityStamp!, CreatedAtUtc = now, LastSeenAtUtc = now, ExpiresAtUtc = expires };
        db.LoginSessions.Add(session);
        var access = AuthSecurity.RandomToken();
        var refresh = !administrator ? AuthSecurity.RandomToken() : null;
        SetCredentials(session, access, refresh);
        await db.SaveChangesAsync(ct);
        return (session, access, refresh);
    }

    private void SetCredentials(LoginSession session, string access, string? refresh)
    {
        session.AccessHash = AuthSecurity.Hash(access);
        session.LastSeenAtUtc = Now;
        session.AccessExpiresAtUtc = refresh is null ? session.ExpiresAtUtc :
            new[] { Now.AddMinutes(15), session.ExpiresAtUtc }.Min();
        if (refresh is not null)
            db.RefreshCredentials.Add(new RefreshCredential { SessionId = session.Id, TokenHash = AuthSecurity.Hash(refresh) });
    }
    private static TokenResponse Response(LoginSession session, AppUser user, string access, string refresh) =>
        new("Bearer", access, session.AccessExpiresAtUtc, refresh, session.ExpiresAtUtc,
            session.Id, session.DeviceId, Profile(user));

    internal async Task<TokenResponse> ReplaceSessionCredentialsAsync(AppUser user, LoginSession session, CancellationToken ct)
    {
        await db.RefreshCredentials.Where(x => x.SessionId == session.Id).ExecuteDeleteAsync(ct);
        session.SecurityStamp = user.SecurityStamp!;
        var access = AuthSecurity.RandomToken(); var refresh = AuthSecurity.RandomToken();
        SetCredentials(session, access, refresh);
        return Response(session, user, access, refresh);
    }

    public async Task<TokenResponse> RefreshAsync(RefreshRequest request, CancellationToken ct)
    {
        if (request.RequestId == Guid.Empty) throw new AuthFault(400, "invalid_request_id", "RequestId is required.");
        var hash = AuthSecurity.Hash(request.RefreshToken);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var owner = await (from token in db.RefreshCredentials where token.TokenHash == hash
            join ownerSession in db.LoginSessions on token.SessionId equals ownerSession.Id
            join ownerUser in db.Users on ownerSession.UserId equals ownerUser.Id select ownerUser.Email).SingleOrDefaultAsync(ct);
        if (owner is null) throw InvalidSession();
        await LockAsync(owner, ct);
        var credential = await db.RefreshCredentials.SingleAsync(x => x.TokenHash == hash, ct);
        var session = await db.LoginSessions.SingleAsync(x => x.Id == credential.SessionId, ct);
        var user = await db.Users.SingleAsync(x => x.Id == session.UserId, ct);
        if (session.RevokedAtUtc is not null) throw SessionKinds.Revoked(session);
        if (user.ClosedAtUtc is not null || (user.LockoutEnabled && user.LockoutEnd == DateTimeOffset.MaxValue) ||
            session.ExpiresAtUtc <= Now || session.SecurityStamp != user.SecurityStamp)
            throw InvalidSession();
        var access = security.Derive($"access:{request.RefreshToken}:{request.RequestId:N}");
        var refresh = security.Derive($"refresh:{request.RefreshToken}:{request.RequestId:N}");
        if (credential.UsedAtUtc is not null)
        {
            var successor = await db.RefreshCredentials.SingleAsync(x => x.Id == credential.SuccessorId, ct);
            if (credential.RequestId == request.RequestId && credential.UsedAtUtc > Now.AddSeconds(-60) &&
                successor.UsedAtUtc is null && AuthSecurity.Equal(session.AccessHash, AuthSecurity.Hash(access)))
                return Response(session, user, access, refresh);
            session.RevokedAtUtc = Now;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            throw new AuthFault(401, "refresh_reused", "The session was revoked. Please sign in again.");
        }
        credential.UsedAtUtc = Now;
        credential.RequestId = request.RequestId;
        SetCredentials(session, access, refresh);
        credential.SuccessorId = db.ChangeTracker.Entries<RefreshCredential>()
            .Single(x => x.State == EntityState.Added).Entity.Id;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Response(session, user, access, refresh);
    }

    public async Task LogoutAsync(string refreshToken, CancellationToken ct)
    {
        var hash = AuthSecurity.Hash(refreshToken);
        var owner = await (from token in db.RefreshCredentials where token.TokenHash == hash
            join ownerSession in db.LoginSessions on token.SessionId equals ownerSession.Id
            join ownerUser in db.Users on ownerSession.UserId equals ownerUser.Id select ownerUser.Email).SingleOrDefaultAsync(ct);
        if (owner is null) return;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(owner, ct);
        var session = await (from token in db.RefreshCredentials where token.TokenHash == hash
            join item in db.LoginSessions on token.SessionId equals item.Id select item).SingleAsync(ct);
        session.RevokedAtUtc ??= Now;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<PasswordResetTicket> VerifyResetAsync(VerifyPasswordResetRequest request, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var challenge = await VerifyCodeAsync(request.ChallengeId, "reset", request.Code, null, ct);
        if (await users.FindByEmailAsync(challenge.Email) is not { ClosedAtUtc: null }) throw InvalidCode();
        var ticket = AuthSecurity.RandomToken();
        challenge.Consumed = true;
        challenge.TicketHash = AuthSecurity.Hash(ticket);
        challenge.TicketExpiresAtUtc = Now.AddMinutes(10);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(ticket, challenge.TicketExpiresAtUtc.Value);
    }

    public async Task CompleteResetAsync(CompletePasswordResetRequest request, CancellationToken ct)
    {
        var hash = AuthSecurity.Hash(request.ResetTicket);
        var found = await db.EmailChallenges.AsNoTracking().SingleOrDefaultAsync(x => x.TicketHash == hash, ct);
        if (found is null) throw new AuthFault(400, "invalid_reset_ticket", "The reset ticket is invalid or expired.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(found.Email, ct);
        var challenge = await db.EmailChallenges.SingleAsync(x => x.Id == found.Id, ct);
        if (challenge.TicketConsumed || challenge.TicketExpiresAtUtc <= Now)
            throw new AuthFault(400, "invalid_reset_ticket", "The reset ticket is invalid or expired.");
        var user = await users.FindByEmailAsync(challenge.Email) ?? throw InvalidCode();
        if (user.ClosedAtUtc is not null) throw InvalidCode();
        foreach (var validator in users.PasswordValidators) Check(await validator.ValidateAsync(users, user, request.NewPassword));
        user.PasswordHash = users.PasswordHasher.HashPassword(user, request.NewPassword);
        Check(await users.UpdateSecurityStampAsync(user));
        user.AccessFailedCount = 0;
        // Password recovery may clear a temporary lockout. Permanent administrative bans require restoration.
        if (user.LockoutEnd != DateTimeOffset.MaxValue) user.LockoutEnd = null;
        challenge.TicketConsumed = true;
        // Invalidate every outstanding recovery capability, including previously issued tickets.
        await db.EmailChallenges.Where(x => x.Email == challenge.Email && x.Purpose == "reset")
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Consumed, true)
                .SetProperty(x => x.TicketConsumed, true), ct);
        await db.LoginSessions.Where(x => x.UserId == user.Id && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAtUtc, Now), ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded) throw new AuthFault(400, "password_policy_failed",
            "Use 8–128 characters with at least one letter and one digit.");
    }
}
