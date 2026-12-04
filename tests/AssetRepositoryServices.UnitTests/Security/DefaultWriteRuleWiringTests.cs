using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Security;

/// <summary>
///     The engine's default writer rule reaches the asset repository's writes unchanged: the file system baseline wraps
///     the engine's data-permission resolver and must pass its rule through, or a cluster configured to Enforce would
///     silently run AuditOnly in the GraphQL mutations (the repository reads the rule from the resolver it is given).
/// </summary>
public class DefaultWriteRuleWiringTests
{
    [Theory]
    [InlineData("Enforce", RtDefaultWriteMode.Enforce)]
    [InlineData("AuditOnly", RtDefaultWriteMode.AuditOnly)]
    [InlineData("Off", RtDefaultWriteMode.Off)]
    public void FileSystemBaseline_PassesTheConfiguredModeThrough(string configured, RtDefaultWriteMode expected)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPermissions:DefaultWriters:Mode"] = configured
            }).Build());
        services.AddSingleton(A.Fake<ICkCacheService>());
        services.AddRuntimeEngine();
        services.AddFileSystemPermissionBaseline();

        using var provider = services.BuildServiceProvider();
        var resolver = provider.GetRequiredService<IDataPermissionResolver>();

        resolver.Should().BeOfType<FileSystemBaselineDataPermissionResolver>();
        resolver.DefaultWritePolicy!.Mode.Should().Be(expected);
    }

    /// <summary>The services as Program.cs registers them: the lower bound first, then the engine and the baseline.</summary>
    private static IDataPermissionResolver HostResolver(Dictionary<string, string?> configuration)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(configuration).Build());
        services.AddSingleton(A.Fake<ICkCacheService>());
        services.AddCommunicationWriteModeLowerBound();
        services.AddRuntimeEngine();
        services.AddFileSystemPermissionBaseline();
        return services.BuildServiceProvider().GetRequiredService<IDataPermissionResolver>();
    }

    // The legacy key arms the communication entries through the production wiring (options PostConfigure, the
    // engine's resolver read once, the file system wrapper), with the engine's own mode keys unset.
    [Theory]
    [InlineData("Enforce")]
    [InlineData("Enforc")]
    public void HostWiring_LegacyKeyEnforce_EnforcesTheCommunicationEntries(string legacyMode)
    {
        var policy = HostResolver(new Dictionary<string, string?>
        {
            [CommunicationWriteAuthorization.ModeConfigurationKey] = legacyMode
        }).DefaultWritePolicy!;

        policy.TypeRolesMode.Should().Be(RtDefaultWriteMode.AuditOnly);
        foreach (var key in RtDefaultWritePolicy.DefaultRolesByType.Keys)
        {
            RtDefaultWritePolicy.TryParseTypeKey(key, out var typeKey).Should().BeTrue();
            policy.TypeRolesModeOf(typeKey).Should().Be(RtDefaultWriteMode.Enforce, key);
        }
    }

    [Fact]
    public void HostWiring_NoLegacyKey_KeepsTheStagedDefault()
    {
        var policy = HostResolver([]).DefaultWritePolicy!;

        policy.TypeRolesModeOf(("System.Communication", "DeployableWorkload")).Should().Be(RtDefaultWriteMode.AuditOnly);
    }

    [Fact]
    public void Unconfigured_IsAuditOnly_TheSafeRolloutDefault()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(A.Fake<ICkCacheService>());
        services.AddRuntimeEngine();
        services.AddFileSystemPermissionBaseline();

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IDataPermissionResolver>().DefaultWritePolicy!.Mode
            .Should().Be(RtDefaultWriteMode.AuditOnly);
    }
}
