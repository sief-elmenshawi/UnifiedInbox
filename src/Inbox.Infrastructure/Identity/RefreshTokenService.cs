using Inbox.Application.Auth;
using Inbox.Application.Options;
using Inbox.Domain.Common;
using Inbox.Domain.Entities;
using Inbox.Infrastructure.Persistence;
using Inbox.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Inbox.Infrastructure.Identity;

/// <summary>
/// Refresh tokens are rotated on every use: the presented token is revoked and a replacement is
/// issued in the same family, in one transaction. Presenting an already-revoked token means the
/// token leaked, so the entire family is revoked.
/// </summary>
public sealed class RefreshTokenService(
    AppDbContext db,
    IOptions<JwtOptions> options,
    TimeProvider clock) : IRefreshTokenService
{
    public const string ReasonRotated = "rotated";
    public const string ReasonExpired = "expired";
    public const string ReasonReuseDetected = "reuse_detected";
    public const string ReasonLogout = "logout";
    public const string ReasonPasswordChanged = "password_changed";
    public const string ReasonDeactivated = "account_deactivated";

    public async Task<(string Token, DateTimeOffset ExpiresAtUtc)> IssueAsync(
        Agent agent,
        Guid familyId,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var expiresAt = now.Add(options.Value.RefreshTokenLifetime);
        var token = SecureToken.Create();

        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            AgentId = agent.Id,
            TokenHash = SecureToken.Hash(token),
            FamilyId = familyId,
            CreatedAtUtc = now.UtcDateTime,
            ExpiresAtUtc = expiresAt.UtcDateTime
        });

        await db.SaveChangesAsync(cancellationToken);

        return (token, expiresAt);
    }

    public Task<RefreshToken?> FindAsync(string token, CancellationToken cancellationToken = default) =>
        // Untracked on purpose: rotation claims the row with a conditional update of its own, and a
        // tracked entity's stale RevokedAtUtc must never be what decides that.
        db.RefreshTokens.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == SecureToken.Hash(token), cancellationToken);

    /// <summary>
    /// Revokes the presented token and issues its replacement atomically. The claim is a conditional
    /// update - "revoke this row only if it is still unrevoked" - so two rotations of the same token
    /// cannot both succeed: the loser affected zero rows, which means the token was used twice, and
    /// a token used twice is treated as leaked and its whole family is revoked.
    /// </summary>
    public async Task<Result<(string Token, DateTimeOffset ExpiresAtUtc)>> RotateAsync(
        RefreshToken current,
        CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();

        if (current.RevokedAtUtc is not null)
        {
            await RevokeFamilyAsync(current.FamilyId, ReasonReuseDetected, cancellationToken);
            return Result.Failure<(string, DateTimeOffset)>(
                Error.Unauthorized("auth.refresh_token_reuse", "This refresh token has already been used. Please sign in again."));
        }

        if (current.ExpiresAtUtc <= now.UtcDateTime)
        {
            await RevokeAsync(current, ReasonExpired, cancellationToken);
            return Result.Failure<(string, DateTimeOffset)>(
                Error.Unauthorized("auth.refresh_token_expired", "The session has expired. Please sign in again."));
        }

        var newToken = SecureToken.Create();
        var newTokenHash = SecureToken.Hash(newToken);
        var expiresAt = now.Add(options.Value.RefreshTokenLifetime);

        // The race this settles is real: two requests carrying the same token can both pass the
        // checks above, and a read-then-write rotation would mint a successor for each of them.
        var claimed = await db.RefreshTokens
            .Where(x => x.Id == current.Id && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.RevokedAtUtc, now.UtcDateTime)
                .SetProperty(x => x.RevokedReason, ReasonRotated)
                .SetProperty(x => x.ReplacedByTokenHash, newTokenHash), cancellationToken);

        if (claimed == 0)
        {
            // Somebody else rotated this token first. Whether that was a leak or a client retrying
            // after a lost response, the safe answer is the same one reuse detection already gives.
            await RevokeFamilyAsync(current.FamilyId, ReasonReuseDetected, cancellationToken);
            return Result.Failure<(string, DateTimeOffset)>(
                Error.Unauthorized("auth.refresh_token_reuse", "This refresh token has already been used. Please sign in again."));
        }

        db.RefreshTokens.Add(new RefreshToken
        {
            Id = Guid.NewGuid(),
            AgentId = current.AgentId,
            TokenHash = newTokenHash,
            FamilyId = current.FamilyId,
            CreatedAtUtc = now.UtcDateTime,
            ExpiresAtUtc = expiresAt.UtcDateTime
        });

        await db.SaveChangesAsync(cancellationToken);

        return Result.Success((newToken, expiresAt));
    }

    public async Task RevokeAsync(RefreshToken refreshToken, string reason, CancellationToken cancellationToken = default)
    {
        if (refreshToken.RevokedAtUtc is not null)
        {
            return;
        }

        // The entity handed in is untracked (see FindAsync), so the revocation is a conditional
        // update rather than a change-tracked save.
        var now = clock.GetUtcNow().UtcDateTime;

        await db.RefreshTokens
            .Where(x => x.Id == refreshToken.Id && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.RevokedAtUtc, now)
                .SetProperty(x => x.RevokedReason, reason), cancellationToken);
    }

    public async Task RevokeFamilyAsync(Guid familyId, string reason, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        await db.RefreshTokens
            .Where(x => x.FamilyId == familyId && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.RevokedAtUtc, now)
                .SetProperty(x => x.RevokedReason, reason), cancellationToken);
    }

    public async Task RevokeAllForAgentAsync(Guid agentId, string reason, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        await db.RefreshTokens
            .Where(x => x.AgentId == agentId && x.RevokedAtUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.RevokedAtUtc, now)
                .SetProperty(x => x.RevokedReason, reason), cancellationToken);
    }
}