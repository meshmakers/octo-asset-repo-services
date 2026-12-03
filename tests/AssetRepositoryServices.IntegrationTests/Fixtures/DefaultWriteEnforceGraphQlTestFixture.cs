using System.Security.Claims;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

/// <summary>
///     AB#10093: the real GraphQL schema, engine and MongoDB with the engine's default writer rule in <c>Enforce</c> and no
///     data policy at all, so every type of the test model is ungoverned and only the default writer set may write it. The
///     mode reaches the engine through the <see cref="IDataPermissionResolver" /> seam (the host reads it from
///     <c>DataPermissions:DefaultWriters:Mode</c>), the pattern of <see cref="HiddenRecordGraphQlTestFixture" />.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class DefaultWriteEnforceGraphQlTestFixture : GraphQlTestFixture
{
    public DefaultWriteEnforceGraphQlTestFixture()
    {
        Services.AddSingleton<IDataPermissionResolver>(new EnforcingResolver());
    }

    /// <summary>A client-credentials token (no <c>sub</c>, a <c>client_id</c>) with the given roles.</summary>
    public static ClaimsPrincipal Client(string clientId, params string[] roles)
    {
        var claims = new List<Claim> { new("client_id", clientId), new("scope", "octo_api") };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private sealed class EnforcingResolver : IDataPermissionResolver
    {
        private static readonly Task<RtDataPolicyTable> EmptyTable = Task.FromResult(new RtDataPolicyTable([]));

        public RtDefaultWritePolicy? DefaultWritePolicy { get; } = new(RtDefaultWriteMode.Enforce,
            RtDefaultWritePolicy.DefaultRoles,
            RtDefaultWritePolicy.DefaultRolesByModel);

        public Task<RtDataPolicyTable> GetPolicyTableAsync(IRuntimeRepository runtimeRepository) => EmptyTable;

        public void Invalidate(string tenantId)
        {
        }
    }
}
