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
                // Same caller fields as the engine's survey line: subject, principal kind and the roles the caller holds
                // (read like every other surface of this service, GraphQL.Helpers.GetSecurityContext); never a token.
                var caller = Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Helpers.GetSecurityContext(context.User);
                logger.LogWarning(
                    "Default writer rule (AuditOnly, not blocked): subject '{SubjectId}' (principal kind {PrincipalKind}, roles [{CallerRoles}]) called {Operation} without one of the roles [{Roles}]; Enforce would answer 403 {ErrorCode}",
                    caller.SubjectId ?? "<unknown>", caller.PrincipalKind, string.Join(", ", caller.Roles),
                    requirement.Operation, string.Join(", ", requirement.RoleNames), requirement.ErrorCode);
                context.Succeed(requirement);
                break;
            }
            default:
                // Enforce - and any value outside the enum (e.g. a numeric environment variable set outside the chart):
                // an unknown mode fails closed, it never turns the role check off.
                context.Fail(new TenantRoleAuthorizationFailureReason(ReasonSource,
                    $"Access is denied: this operation requires one of the roles '{string.Join("', '", requirement.RoleNames)}' " +
                    "in the tenant. The token carries none of them; ask a tenant administrator to grant one.",
                    requirement.ErrorCode));
                break;
        }

        return Task.CompletedTask;
    }
}
