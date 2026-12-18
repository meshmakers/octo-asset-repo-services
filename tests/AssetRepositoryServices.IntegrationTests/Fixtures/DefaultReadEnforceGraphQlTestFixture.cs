using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

/// <summary>
///     The real GraphQL schema, engine and MongoDB with the engine's default reader rule in <c>Enforce</c> (AB#10501,
///     AB#11227) and no data policy at all, so every type of the test model is ungoverned and only a role of its reader set
///     reads it. The mode reaches the engine through the <see cref="IDataPermissionResolver" /> seam (the host reads it
///     from <c>DataPermissions:DefaultReaders:Mode</c>), the pattern of <see cref="DefaultWriteEnforceGraphQlTestFixture" />.
///     The default writer rule stays at its default (AuditOnly), so the tests seed through GraphQL with any caller.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class DefaultReadEnforceGraphQlTestFixture : GraphQlTestFixture
{
    public DefaultReadEnforceGraphQlTestFixture()
    {
        Services.AddSingleton<IDataPermissionResolver>(new EnforcingReadResolver());
    }

    /// <summary>
    ///     The replacement set of the test model (AB#11227), like the default one of System.Identity: a caller in the broad
    ///     reader set reads the test model's types only with this role too. A <c>TenantReader</c> without it reads the
    ///     System types (stored queries among them) but not the entities of the test model.
    /// </summary>
    public const string TestModelReaderRole = "TestModelReader";

    private sealed class EnforcingReadResolver : IDataPermissionResolver
    {
        private static readonly Task<RtDataPolicyTable> EmptyTable = Task.FromResult(new RtDataPolicyTable([]));

        public RtDefaultReadPolicy? DefaultReadPolicy { get; } = new(RtDefaultReadMode.Enforce,
            RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
            new Dictionary<string, IReadOnlyList<string>>(RtDefaultReadPolicy.DefaultReplacementRolesByModel,
                StringComparer.Ordinal)
            {
                ["AssetRepositoryIntegrationTest"] = [TestModelReaderRole]
            });

        public Task<RtDataPolicyTable> GetPolicyTableAsync(IRuntimeRepository runtimeRepository) => EmptyTable;

        public void Invalidate(string tenantId)
        {
        }
    }
}
