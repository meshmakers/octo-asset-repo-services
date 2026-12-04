using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

    // The lower bound arms only the communication entries, never another entry an operator configured.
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
    public void LegacyEnforce_GivesTheFormerGuardsSet_OnlyToEntriesTheOperatorLeftOut()
    {
        var policy = Resolve("Enforce", extra: new Dictionary<string, string?>
        {
            [$"DataPermissions:DefaultWriters:RolesByType:{CustomType}:0"] = "LedgerManagement"
        }).ToPolicy();

        policy.RolesByType[("System.Communication", "DeploymentSite")].Should()
            .BeEquivalentTo("CommunicationManagement", "TenantManagement");
        policy.RolesByType[("System.Communication", "HelmRepositoryConfiguration")].Should()
            .BeEquivalentTo("CommunicationManagement", "TenantManagement");
        policy.RolesByType.Should().HaveCount(5);
    }

    // Before the engine rule the former guard (CommunicationManagement, TenantManagement) and the operator's writer set
    // both had to admit a caller: the effective set was their intersection, never the guard's set alone.
    [Fact]
    public void LegacyEnforce_AnEntryWithoutAGuardRole_BecomesEmpty_AndIsReported()
    {
        var options = new RtDefaultWriteOptions
        {
            RolesByType = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["System.Communication_DeploymentSite"] = ["DataModelManagement"]
            }
        };
        var emptied = new List<string>();

        CommunicationWriteAuthorization.ApplyLowerBound(options, "Enforce", emptied);

        options.RolesByType.Should().ContainKey("System.Communication/DeploymentSite")
            .WhoseValue.Should().BeEmpty("no caller passed both the guard and the operator's set");
        emptied.Should().Equal("System.Communication/DeploymentSite");
        options.ToPolicy().RolesByType[("System.Communication", "DeploymentSite")].Should().BeEmpty();
    }

    [Fact]
    public void LegacyEnforce_AnOperatorsEmptyEntry_StaysEmpty_WithoutAWarning()
    {
        var options = new RtDefaultWriteOptions
        {
            RolesByType = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["System.Communication/ServiceAccountConfiguration"] = []
            }
        };
        var emptied = new List<string>();

        CommunicationWriteAuthorization.ApplyLowerBound(options, "Enforce", emptied);

        options.RolesByType!["System.Communication/ServiceAccountConfiguration"].Should()
            .BeEmpty("an empty entry admits no non-system writer and the lower bound never widens it");
        emptied.Should().BeEmpty("the operator configured nobody on purpose");
        options.RolesByType["System.Communication/DeploymentSite"].Should()
            .BeEquivalentTo("CommunicationManagement", "TenantManagement");
    }

    [Fact]
    public void LegacyEnforce_PartialOverlap_KeepsOnlyTheIntersection()
    {
        var options = new RtDefaultWriteOptions
        {
            RolesByType = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["System.Communication/HelmRepositoryConfiguration"] =
                    ["DataModelManagement", "CommunicationManagement", "Development"]
            }
        };

        CommunicationWriteAuthorization.ApplyLowerBound(options, "Enforce");

        options.RolesByType!["System.Communication/HelmRepositoryConfiguration"].Should()
            .Equal("CommunicationManagement");
    }

    [Fact]
    public void LegacyEnforce_AnEntryEmptiedByTheBound_LogsOneWarningNamingTheTypeKeyOnly()
    {
        var provider = new CapturingLoggerProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [CommunicationWriteAuthorization.ModeConfigurationKey] = "Enforce",
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication_DeploymentSite:0"] = "DataModelManagement"
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(b => b.AddProvider(provider));
        services.AddCommunicationWriteModeLowerBound();
        services.AddOptions<RtDefaultWriteOptions>()
            .Configure(o => configuration.GetSection(RtDefaultWriteOptions.SectionName).Bind(o));

        var options = services.BuildServiceProvider().GetRequiredService<IOptions<RtDefaultWriteOptions>>().Value;

        options.RolesByType!["System.Communication/DeploymentSite"].Should().BeEmpty();
        var warning = provider.Messages.Should().ContainSingle(m => m.Level == LogLevel.Warning).Subject;
        warning.Text.Should().Contain("System.Communication/DeploymentSite");
        warning.Text.Should().NotContain("DataModelManagement", "the warning names the type key, not the roles");
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Text)> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => owner.Messages.Add((logLevel, formatter(state, exception)));
        }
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
