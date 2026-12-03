using FakeItEasy;
using FluentAssertions;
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
