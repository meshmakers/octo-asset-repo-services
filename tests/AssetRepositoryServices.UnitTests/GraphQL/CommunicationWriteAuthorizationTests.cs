using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     The asset repository's part of the per-type writer sets: <c>CommunicationWriteAuthorization:Mode</c> is a lower
///     bound of the engine's <c>TypeRolesMode</c> (a cluster that armed the former guard stays armed, an invalid value
///     fails closed, LogOnly or unset changes nothing), and the engine's refusal of a System.Communication type keeps the
///     GraphQL code <c>CommunicationManagementRequired</c>.
/// </summary>
public class CommunicationWriteAuthorizationTests
{
    private const string CustomType = "Custom/Ledger";

    private static RtDefaultWriteOptions Resolve(string? legacyMode, string? typeRolesMode = null,
        Dictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>(extra ?? []);
        if (legacyMode != null)
        {
            values[CommunicationWriteAuthorization.ModeConfigurationKey] = legacyMode;
        }

        if (typeRolesMode != null)
        {
            values["DataPermissions:DefaultWriters:TypeRolesMode"] = typeRolesMode;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddCommunicationWriteModeLowerBound();
        // The engine's binding (AddRuntimeEngine) registers after the host's lower bound; PostConfigure still runs last.
        services.AddOptions<RtDefaultWriteOptions>()
            .Configure(o => configuration.GetSection(RtDefaultWriteOptions.SectionName).Bind(o));
        return services.BuildServiceProvider().GetRequiredService<IOptions<RtDefaultWriteOptions>>().Value;
    }

    [Theory]
    [InlineData("Enforce")]
    [InlineData("enforce")]
    [InlineData("Enforc")]
    public void LegacyEnforceOrInvalidValue_EnforcesTheCommunicationEntries(string legacyMode)
    {
        var policy = Resolve(legacyMode).ToPolicy();

        policy.TypeRolesMode.Should().Be(RtDefaultWriteMode.AuditOnly, "the global mode stays as configured");
        foreach (var key in RtDefaultWritePolicy.DefaultRolesByType.Keys)
        {
            RtDefaultWritePolicy.TryParseTypeKey(key, out var typeKey).Should().BeTrue();
            policy.TypeRolesModeOf(typeKey).Should().Be(RtDefaultWriteMode.Enforce, key);
        }
    }

    // Odin's check: the lower bound arms only the communication entries, never another entry an operator configured.
    [Fact]
    public void LegacyEnforce_LeavesAnOperatorsOtherEntryInItsOwnMode()
    {
        var policy = Resolve("Enforce", extra: new Dictionary<string, string?>
        {
            [$"DataPermissions:DefaultWriters:RolesByType:{CustomType}:0"] = "LedgerManagement"
        }).ToPolicy();

        RtDefaultWritePolicy.TryParseTypeKey(CustomType, out var custom).Should().BeTrue();
        policy.RolesByType.Should().ContainKey(custom);
        policy.TypeRolesModeOf(custom).Should().Be(RtDefaultWriteMode.AuditOnly);
        policy.TypeRolesModeOf(("System.Communication", "DeployableWorkload")).Should().Be(RtDefaultWriteMode.Enforce);
    }

    [Fact]
    public void LegacyEnforce_RestoresTheFormerGuardsSets_WhereAnOperatorsMapLeftOutOrChangedThem()
    {
        var policy = Resolve("Enforce", extra: new Dictionary<string, string?>
        {
            [$"DataPermissions:DefaultWriters:RolesByType:{CustomType}:0"] = "LedgerManagement",
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication_DeploymentSite:0"] = "DataModelManagement"
        }).ToPolicy();

        policy.RolesByType[("System.Communication", "DeploymentSite")].Should()
            .BeEquivalentTo("CommunicationManagement", "TenantManagement");
        policy.RolesByType[("System.Communication", "HelmRepositoryConfiguration")].Should()
            .BeEquivalentTo("CommunicationManagement", "TenantManagement");
        policy.RolesByType.Should().HaveCount(5);
    }

    [Fact]
    public void LegacyEnforce_AnOperatorsModeEntryInAnotherSpelling_CannotTurnTheEntryBackOff()
    {
        var policy = Resolve("Enforce", extra: new Dictionary<string, string?>
        {
            ["DataPermissions:DefaultWriters:TypeRolesModeByType:System.Communication_DeployableWorkload"] = "Off"
        }).ToPolicy();

        policy.TypeRolesModeOf(("System.Communication", "DeployableWorkload")).Should().Be(RtDefaultWriteMode.Enforce);
        policy.TypeRolesModeByType.Should().HaveCount(4);
    }

    [Fact]
    public void LegacyEnforce_KeepsAnOperatorsStricterSet_NeverWidensIt()
    {
        var policy = Resolve("Enforce", extra: new Dictionary<string, string?>
        {
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication_DeploymentSite:0"] = "TenantManagement",
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication/HelmRepositoryConfiguration:0"] =
                "TenantManagement",
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication/HelmRepositoryConfiguration:1"] =
                "DataModelManagement"
        }).ToPolicy();

        policy.RolesByType[("System.Communication", "DeploymentSite")].Should().BeEquivalentTo("TenantManagement");
        policy.RolesByType[("System.Communication", "HelmRepositoryConfiguration")].Should()
            .BeEquivalentTo("TenantManagement");
        policy.RolesByType[("System.Communication", "DeployableWorkload")].Should()
            .BeEquivalentTo("CommunicationManagement", "TenantManagement");
    }

    [Fact]
    public void WithoutTheLegacyKey_AnOperatorsMapIsKeptAsConfigured()
    {
        var policy = Resolve(null, extra: new Dictionary<string, string?>
        {
            [$"DataPermissions:DefaultWriters:RolesByType:{CustomType}:0"] = "LedgerManagement"
        }).ToPolicy();

        policy.RolesByType.Should().HaveCount(5, "the operator's entry is merged onto the four default entries");
        policy.TypeRolesModeByType.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("LogOnly")]
    [InlineData(" ")]
    public void LegacyLogOnlyOrUnset_KeepsTheEngineDefault(string? legacyMode)
    {
        var policy = Resolve(legacyMode).ToPolicy();

        policy.TypeRolesMode.Should().Be(RtDefaultWriteMode.AuditOnly);
        policy.TypeRolesModeByType.Should().BeEmpty();
    }

    [Fact]
    public void LegacyLogOnly_NeverLowersAnExplicitEnforce()
    {
        Resolve("LogOnly", "Enforce").TypeRolesMode.Should().Be(RtDefaultWriteMode.Enforce);
    }

    [Theory]
    [InlineData(179, "System.Communication/Application-1", true)]
    [InlineData(179, "System.Communication/DeploymentSite", true)]
    [InlineData(179, "Custom/EdgeWorkload-1", false)]
    [InlineData(178, "System.Communication/Application-1", false)]
    public void OnlyTheTypeSetRefusalOfACommunicationType_GetsTheStableCode(int number, string ckTypeId,
        bool expected)
    {
        var result = new OperationResult();
        result.AddMessage(new OperationMessage(MessageLevel.Error, null, number, "refused",
            new Dictionary<string, string> { ["ckTypeId"] = ckTypeId }));

        CommunicationWriteAuthorization.IsCommunicationWriterRefusal(result).Should().Be(expected);
    }
}
