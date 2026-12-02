using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Services;

/// <summary>
///     The options and the wait of the blueprint step of a tenant create: configured base blueprint names replace the
///     default (the configuration binder must not add them to a preset list), and the wait reports what is still missing.
/// </summary>
public class CreateTimeBlueprintApplierTests
{
    private static CreateTimeBlueprintOptions Bind(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddOptions<CreateTimeBlueprintOptions>().BindConfiguration(CreateTimeBlueprintOptions.SectionName);
        return services.BuildServiceProvider().GetRequiredService<IOptions<CreateTimeBlueprintOptions>>().Value;
    }

    [Fact]
    public void Options_WithoutConfiguration_WaitForTheIdentitySeed()
    {
        var options = Bind([]);

        options.EffectiveBaseBlueprintNames.Should().Equal("System.Identity.Bootstrap");
        options.BaseBlueprintWait.Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Options_ConfiguredNames_ReplaceTheDefault()
    {
        var options = Bind(new Dictionary<string, string?>
        {
            ["TenantCreateBlueprint:BaseBlueprintNames:0"] = "Other.Base",
            ["TenantCreateBlueprint:BaseBlueprintWait"] = "00:00:20"
        });

        options.EffectiveBaseBlueprintNames.Should().Equal("Other.Base");
        options.BaseBlueprintWait.Should().Be(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Wait_ReturnsTheMissingNames_WhenTheyDoNotArriveInTime()
    {
        var installations = A.Fake<ITenantBlueprintInstallations>();
        A.CallTo(() => installations.GetByBlueprintNameAsync("t1", "System.Identity.Bootstrap", A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(null));
        var applier = new CreateTimeBlueprintApplier(A.Fake<IBlueprintService>(), A.Fake<IBlueprintCatalogManager>(),
            installations,
            Options.Create(new CreateTimeBlueprintOptions
            {
                BaseBlueprintWait = TimeSpan.FromMilliseconds(200), PollInterval = TimeSpan.FromMilliseconds(50)
            }),
            NullLogger<CreateTimeBlueprintApplier>.Instance);

        var missing = await applier.WaitForBaseBlueprintsAsync("t1", TestContext.Current.CancellationToken);

        missing.Should().Equal("System.Identity.Bootstrap");
        A.CallTo(() => installations.GetByBlueprintNameAsync("t1", "System.Identity.Bootstrap", A<CancellationToken>._))
            .MustHaveHappenedTwiceOrMore();
    }

    [Fact]
    public async Task Wait_ReturnsNothing_OnceTheBaseBlueprintIsInstalled()
    {
        var installations = A.Fake<ITenantBlueprintInstallations>();
        A.CallTo(() => installations.GetByBlueprintNameAsync("t1", "System.Identity.Bootstrap", A<CancellationToken>._))
            .ReturnsNextFromSequence(null, new BlueprintInstallation
            {
                BlueprintId = new("System.Identity.Bootstrap-1.0.0"),
                InstalledAt = DateTime.UtcNow,
                LastUpdatedAt = DateTime.UtcNow,
                IsDependency = false
            });
        var applier = new CreateTimeBlueprintApplier(A.Fake<IBlueprintService>(), A.Fake<IBlueprintCatalogManager>(),
            installations,
            Options.Create(new CreateTimeBlueprintOptions
            {
                BaseBlueprintWait = TimeSpan.FromSeconds(10), PollInterval = TimeSpan.FromMilliseconds(10)
            }),
            NullLogger<CreateTimeBlueprintApplier>.Instance);

        var missing = await applier.WaitForBaseBlueprintsAsync("t1", TestContext.Current.CancellationToken);

        missing.Should().BeEmpty();
    }
}
