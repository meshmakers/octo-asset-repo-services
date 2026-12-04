using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>
///     The asset repository's part of the rule that deploy-deciding <c>System.Communication</c> types (DeployableWorkload
///     and its derived types, DeploymentSite, HelmRepositoryConfiguration, ServiceAccountConfiguration) are written only
///     by <c>CommunicationManagement</c> or <c>TenantManagement</c>. The rule itself is the engine's default writer rule
///     with its per-type replacement writer sets (<see cref="RtDefaultWritePolicy.RolesByType" />, mode
///     <c>DataPermissions:DefaultWriters:TypeRolesMode</c>), which covers every write path (GraphQL, ImportRt, MCP,
///     mesh adapter). This class keeps two contracts of the former asset-repository guard:
///     <list type="bullet">
///         <item>
///             the GraphQL error code <see cref="RoleRequiredErrorCode" /> for the engine's refusal (message 179) of a
///             System.Communication type, the same code as the communication controller's REST 403;
///         </item>
///         <item>
///             the staging key <see cref="ModeConfigurationKey" /> as a <b>lower bound</b>: <c>Enforce</c> (or an invalid
///             value, fail closed) raises the mode of the four communication entries (and only those) to Enforce, so a
///             cluster that armed the former guard keeps exactly that armed; other <c>RolesByType</c> entries keep
///             <c>TypeRolesMode</c>. <c>LogOnly</c> or unset changes nothing. The bound can be removed once every cluster
///             sets <c>DataPermissions:DefaultWriters:TypeRolesMode=Enforce</c> itself.
///         </item>
///     </list>
/// </summary>
internal static class CommunicationWriteAuthorization
{
    /// <summary>The former guard's mode key, shared with the communication controller's write policy.</summary>
    public const string ModeConfigurationKey = "CommunicationWriteAuthorization:Mode";

    /// <summary>Stable GraphQL error code of a refusal (the same code as the communication controller's REST 403).</summary>
    public const string RoleRequiredErrorCode = "CommunicationManagementRequired";

    /// <summary>The engine's message number of a refusal by a type's replacement writer set.</summary>
    public const int TypeWriterRoleDeniedMessageNumber = 179;

    private const string CommunicationModelPrefix = "System.Communication/";

    /// <summary>
    ///     Registers the lower bound: after the engine bound <c>DataPermissions:DefaultWriters</c>,
    ///     <see cref="ModeConfigurationKey" /> = Enforce (or an invalid value) raises the communication entries to Enforce.
    ///     The engine's resolver reads the options once at start, so a change needs a restart.
    /// </summary>
    internal static IServiceCollection AddCommunicationWriteModeLowerBound(this IServiceCollection services)
    {
        services.AddOptions<RtDefaultWriteOptions>()
            .PostConfigure<IServiceProvider>((options, serviceProvider) =>
            {
                var configured = serviceProvider.GetService<IConfiguration>()?[ModeConfigurationKey];
                var emptied = new List<string>();
                var invalid = ApplyLowerBound(options, configured, emptied);
                var logger = serviceProvider.GetService<ILoggerFactory>()
                    ?.CreateLogger(typeof(CommunicationWriteAuthorization));
                if (invalid)
                {
                    logger?.LogWarning(
                        "Invalid {Key} value (expected LogOnly or Enforce); the writer sets of the deploy-deciding communication types are enforced (fail closed)",
                        ModeConfigurationKey);
                }

                foreach (var typeKey in emptied)
                {
                    logger?.LogWarning(
                        "The configured writer set of {TypeKey} holds neither CommunicationManagement nor TenantManagement; with {Key} armed no non-system caller may write that type",
                        typeKey, ModeConfigurationKey);
                }
            });
        return services;
    }

    /// <summary>
    ///     When <paramref name="configuredMode" /> (the value of <see cref="ModeConfigurationKey" />) is <c>Enforce</c> or
    ///     not a known value (fail closed): sets the mode of the four communication entries of
    ///     <see cref="RtDefaultWritePolicy.DefaultRolesByType" /> to Enforce in
    ///     <see cref="RtDefaultWriteOptions.TypeRolesModeByType" /> (an operator's mode entry for the type, in any key
    ///     spelling, gives way), and bounds their writer sets by the former guard's (CommunicationManagement,
    ///     TenantManagement) as the former guard and the engine rule did together: an entry the operator did not
    ///     configure gets that set; a configured entry becomes the intersection of its roles with that set, so an empty
    ///     entry stays empty and an entry without CommunicationManagement or TenantManagement becomes empty (no non-system
    ///     writer; its type key is added to <paramref name="emptiedTypeKeys" /> for the caller's warning). The bound only
    ///     narrows, never widens. Other entries keep <see cref="RtDefaultWriteOptions.TypeRolesMode" />. <c>LogOnly</c>
    ///     and unset change nothing. Returns true when the value was invalid, for the caller's warning.
    /// </summary>
    internal static bool ApplyLowerBound(RtDefaultWriteOptions options, string? configuredMode,
        ICollection<string>? emptiedTypeKeys = null)
    {
        if (string.IsNullOrWhiteSpace(configuredMode) ||
            string.Equals(configuredMode.Trim(), "LogOnly", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        options.TypeRolesModeByType ??= new Dictionary<string, RtDefaultWriteMode>(StringComparer.Ordinal);
        foreach (var (key, roles) in RtDefaultWritePolicy.DefaultRolesByType)
        {
            // The operator's mode entry for this type, in any key spelling, gives way: the policy lets the last of
            // several spellings win, so a left-over alias could otherwise turn the entry back to Off or AuditOnly.
            foreach (var configured in options.TypeRolesModeByType.Keys.Where(k => SameType(k, key)).ToList())
            {
                options.TypeRolesModeByType.Remove(configured);
            }

            options.TypeRolesModeByType[key] = RtDefaultWriteMode.Enforce;
            if (options.RolesByType == null)
            {
                continue; // the engine's default entries apply
            }

            var entryConfigured = false;
            var configuredRoles = new List<string>();
            foreach (var configured in options.RolesByType.Keys.Where(k => SameType(k, key)).ToList())
            {
                entryConfigured = true;
                configuredRoles.AddRange(options.RolesByType[configured] ?? []);
                options.RolesByType.Remove(configured);
            }

            if (!entryConfigured)
            {
                options.RolesByType[key] = roles.ToArray();
                continue;
            }

            // A lower bound never widens: the former guard and the engine rule both had to admit the caller, so the
            // effective set is the intersection; an empty one admits no non-system writer (the engine's reading).
            var bounded = configuredRoles.Where(roles.Contains).Distinct(StringComparer.Ordinal).ToArray();
            options.RolesByType[key] = bounded;
            if (bounded.Length == 0 && configuredRoles.Count > 0)
            {
                emptiedTypeKeys?.Add(key);
            }
        }

        return !string.Equals(configuredMode.Trim(), "Enforce", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameType(string configuredKey, string defaultKey) =>
        RtDefaultWritePolicy.TryParseTypeKey(configuredKey, out var a) &&
        RtDefaultWritePolicy.TryParseTypeKey(defaultKey, out var b) && a == b;

    /// <summary>
    ///     True when <paramref name="operationResult" /> holds the engine's refusal by a replacement writer set (message
    ///     179) of a System.Communication type: GraphQL answers it with <see cref="RoleRequiredErrorCode" />. A type of
    ///     another model that derives from a guarded type is refused just the same, but its refusal keeps the generic
    ///     model-validation code (the message names the refused type, not its base chain).
    /// </summary>
    internal static bool IsCommunicationWriterRefusal(OperationResult operationResult) =>
        operationResult.Messages.Any(m =>
            m.MessageNumber == TypeWriterRoleDeniedMessageNumber &&
            m.Parameters.TryGetValue("ckTypeId", out var ckTypeId) &&
            ckTypeId.StartsWith(CommunicationModelPrefix, StringComparison.Ordinal));
}
