using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;

/// <summary>
///     The full-access scope plus at least one of several tenant roles - the "any of" counterpart of the central
///     single-role requirement (<c>AddTenantRolePolicy</c>, octo-common-services), with the same claim probing and a
///     reason plus stable error code in the <c>403</c> body. The role part follows the mode of the engine's default
///     writer rule (<see cref="RtDefaultWriteMode" />, <c>DataPermissions:DefaultWriters:Mode</c>), so it rolls out
///     together with it: Off lets a caller without the role pass, AuditOnly lets it pass and logs it, Enforce refuses
///     it. The scope part is always enforced. Handled by <see cref="AnyTenantRoleAuthorizationHandler" />; without that
///     handler registered nothing succeeds (fail closed).
/// </summary>
/// <param name="roleNames">The tenant roles of which the caller needs one</param>
/// <param name="errorCode">The stable error code of a refusal</param>
/// <param name="operation">What the caller does, for the AuditOnly log line (e.g. <c>ImportRt</c>)</param>
internal sealed class AnyTenantRoleRequirement(IReadOnlyList<string> roleNames, string errorCode, string operation)
    : IAuthorizationRequirement
{
    /// <summary>The tenant roles of which the caller needs one.</summary>
    public IReadOnlyList<string> RoleNames { get; } = roleNames;

    /// <summary>The stable error code of a refusal.</summary>
    public string ErrorCode { get; } = errorCode;

    /// <summary>What the caller does, for the AuditOnly log line.</summary>
    public string Operation { get; } = operation;
}

/// <summary>
///     Handles <see cref="AnyTenantRoleRequirement" /> under the mode of the default writer rule (read from the engine's
///     data-permission resolver; AuditOnly when the host configures nothing).
/// </summary>
internal sealed class AnyTenantRoleAuthorizationHandler(
    IServiceProvider serviceProvider,
    ILogger<AnyTenantRoleAuthorizationHandler> logger) : AuthorizationHandler<AnyTenantRoleRequirement>
{
    // The central 403 body writer (ForbiddenReasonAuthorizationResultHandler, octo-common-services) writes message and
    // code only for a reason whose handler is a TenantRoleAuthorizationHandler, so the reasons name one as their source.
    private static readonly TenantRoleAuthorizationHandler ReasonSource = new();

    /// <summary>Registers the handler (once).</summary>
    public static IServiceCollection Register(IServiceCollection services)
    {
        if (services.All(d => d.ImplementationType != typeof(AnyTenantRoleAuthorizationHandler)))
        {
            services.AddSingleton<IAuthorizationHandler, AnyTenantRoleAuthorizationHandler>();
        }

        return services;
    }

    /// <inheritdoc />
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        AnyTenantRoleRequirement requirement)
    {
        if (!TenantRoleAuthorizationHandler.HasFullAccessScope(context.User))
        {
            context.Fail(new TenantRoleAuthorizationFailureReason(ReasonSource,
                $"Access is denied: this operation requires the scope '{CommonConstants.OctoApiFullAccess}'. " +
                "The token was issued without it; request a token with full API access.", requirement.ErrorCode));
            return Task.CompletedTask;
        }

        if (requirement.RoleNames.Any(role => TenantRoleAuthorizationHandler.HasTenantRole(context.User, role)))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        var mode = serviceProvider.GetService<IDataPermissionResolver>()?.DefaultWritePolicy?.Mode
                   ?? RtDefaultWriteMode.AuditOnly;
        switch (mode)
        {
            case RtDefaultWriteMode.Off:
                context.Succeed(requirement);
                break;
            case RtDefaultWriteMode.AuditOnly:
            {
                LogRefusal(context.User, requirement, enforced: false);
                context.Succeed(requirement);
                break;
            }
            default:
                // Enforce - and any value outside the enum (e.g. a numeric environment variable set outside the chart):
                // an unknown mode fails closed, it never turns the role check off.
                LogRefusal(context.User, requirement, enforced: true);
                context.Fail(new TenantRoleAuthorizationFailureReason(ReasonSource,
                    $"Access is denied: this operation requires one of the roles '{string.Join("', '", requirement.RoleNames)}' " +
                    "in the tenant. The token carries none of them; ask a tenant administrator to grant one.",
                    requirement.ErrorCode));
                break;
        }

        return Task.CompletedTask;
    }

    /// <summary>
    ///     The caller line of the default writer rule, in the engine's words: <c>(Enforce, refused)</c> or
    ///     <c>(AuditOnly, not blocked)</c>, with the caller's client id (the token's <c>client_id</c>, <c>none</c>
    ///     without one), principal kind and roles (read like every other surface of this service,
    ///     GraphQL.Helpers.GetSecurityContext). Never the subject (a user's <c>sub</c>, also in a delegated token) and
    ///     never a token.
    /// </summary>
    private void LogRefusal(System.Security.Claims.ClaimsPrincipal user, AnyTenantRoleRequirement requirement,
        bool enforced)
    {
        var caller = Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Helpers.GetSecurityContext(user);
        var clientId = LoggableClientId(caller.ClientId);
        var callerRoles = string.Join(", ", caller.Roles);
        var roles = string.Join(", ", requirement.RoleNames);
        if (enforced)
        {
            logger.LogWarning(
                "Default writer rule (Enforce, refused): client '{ClientId}' (principal kind {PrincipalKind}, roles [{CallerRoles}]) called {Operation} without one of the roles [{Roles}]; answered 403 {ErrorCode}",
                clientId, caller.PrincipalKind, callerRoles, requirement.Operation, roles, requirement.ErrorCode);
        }
        else
        {
            logger.LogWarning(
                "Default writer rule (AuditOnly, not blocked): client '{ClientId}' (principal kind {PrincipalKind}, roles [{CallerRoles}]) called {Operation} without one of the roles [{Roles}]; Enforce would answer 403 {ErrorCode}",
                clientId, caller.PrincipalKind, callerRoles, requirement.Operation, roles, requirement.ErrorCode);
        }
    }

    /// <summary>The client id on one log line (control characters become '_', at most 128 characters), or none.</summary>
    internal static string LoggableClientId(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return "none";
        }

        var cleaned = new string(clientId.Select(c => char.IsControl(c) ? '_' : c).ToArray());
        return cleaned.Length <= 128 ? cleaned : cleaned[..128];
    }
}
