using System.Text;
using Inbox.Api.Hubs;
using Inbox.Application.Options;
using Inbox.Domain.Identity;
using Inbox.Infrastructure.Identity;
using Inbox.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Inbox.Api.Extensions;

public static class AuthenticationExtensions
{
    public static IServiceCollection AddApiAuthentication(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        // Bound here instead of through IOptions so the JWT handler can be configured inline. The
        // same options object is validated on start, so a missing or short signing key stops the
        // application from serving requests - but building the host still succeeds, which keeps
        // "dotnet ef migrations ..." usable in any environment.
        var jwt = configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.SigningKey) && options.SigningKey.Length >= 32,
                "Jwt:SigningKey must be at least 32 characters. Provide it through user-secrets or an environment variable.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Issuer),
                "Jwt:Issuer is required.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Audience),
                "Jwt:Audience is required.")
            .ValidateOnStart();

        services
            .AddAuthentication(options =>
            {
                // Set explicitly so the Identity cookie handlers registered by AddIdentity are never
                // selected: this API is JWT-only.
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.SaveToken = false;

                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwt.Issuer,
                    ValidateAudience = true,
                    ValidAudience = jwt.Audience,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = string.IsNullOrWhiteSpace(jwt.SigningKey)
                        ? null
                        : new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SigningKey)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromSeconds(30),
                    NameClaimType = AccessTokenService.SubjectClaim,
                    RoleClaimType = AccessTokenService.RoleClaim
                };

                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = ReadAccessTokenFromQueryString,
                    OnTokenValidated = ValidateAgentIsStillActiveAsync
                };
            });

        services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthorizationPolicies.AdminOnly, policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(AgentRoles.Admin));

            options.AddPolicy(AuthorizationPolicies.AgentOrAdmin, policy => policy
                .RequireAuthenticatedUser()
                .RequireRole(AgentRoles.Admin, AgentRoles.Agent));
        });

        return services;
    }

/// <summary>
    /// The SignalR WebSocket handshake cannot carry an Authorization header - the browser API for
    /// WebSockets has no header support at all - so the client passes the token as
    /// <c>?access_token=</c>. This hook turns that back into the bearer scheme the rest of the app
    /// uses. It is deliberately limited to the hub path: a query string ends up in access logs and
    /// browser history, so no other route may fall back to it.
    /// </summary>
    private static Task ReadAccessTokenFromQueryString(MessageReceivedContext context)
    {
        var accessToken = context.Request.Query["access_token"];

        if (string.IsNullOrEmpty(accessToken) ||
            !context.HttpContext.Request.Path.StartsWithSegments(InboxHub.Route, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        context.Token = accessToken;

        return Task.CompletedTask;
    }

    /// <summary>
    /// A token is checked against the account on every request, not only at login: a deactivated
    /// agent, a role that no longer matches, or a temporary password that was never replaced all take
    /// effect immediately instead of waiting for the access token to expire. One indexed lookup per
    /// request is an acceptable price for an internal tool with ~10 users; a short-lived cache would
    /// be the next step if that changed.
    /// </summary>
    private static async Task ValidateAgentIsStillActiveAsync(TokenValidatedContext context)
    {
        var subject = context.Principal?.FindFirst(AccessTokenService.SubjectClaim)?.Value;

        if (!Guid.TryParse(subject, out var agentId))
        {
            context.Fail("The access token does not identify an agent.");
            return;
        }

        var db = context.HttpContext.RequestServices.GetRequiredService<AppDbContext>();

        var account = await db.Agents
            .AsNoTracking()
            .Where(x => x.Id == agentId)
            .Select(x => new { x.IsActive, x.MustChangePassword, x.Role })
            .FirstOrDefaultAsync(context.HttpContext.RequestAborted);

        if (account is null || !account.IsActive)
        {
            context.Fail("The account is no longer active.");
            return;
        }

        // The role is compared with the database rather than trusted from the token, so a role change
        // stops the old token on its next request instead of up to fifteen minutes later. The client
        // recovers with its refresh token, which is minted from the current account.
        var tokenRole = context.Principal?.FindFirst(AccessTokenService.RoleClaim)?.Value;

        if (!string.Equals(tokenRole, account.Role.ToString(), StringComparison.Ordinal))
        {
            context.Fail("The session is stale. Please sign in again.");
            return;
        }

        // The must-change flag is compared the same way, in both directions: an admin reset marks the
        // account and kills tokens minted before it, and a completed change kills the token the
        // temporary password was used with. What is left is the one request that has to work.
        var tokenMustChange = string.Equals(
            context.Principal?.FindFirst(AccessTokenService.MustChangePasswordClaim)?.Value,
            "true",
            StringComparison.Ordinal);

        if (tokenMustChange != account.MustChangePassword)
        {
            context.Fail("The session is stale. Please sign in again.");
            return;
        }

        // A temporary password is a way to reach the change form, not an API pass: until it is
        // replaced, the only endpoint the token may call is the one that replaces it.
        if (account.MustChangePassword &&
            !context.HttpContext.Request.Path.StartsWithSegments(
                "/api/auth/change-password", StringComparison.OrdinalIgnoreCase))
        {
            context.Fail("The temporary password must be changed before the inbox can be used.");
        }
    }
}