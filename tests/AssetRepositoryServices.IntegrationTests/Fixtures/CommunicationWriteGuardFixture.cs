using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

/// <summary>
///     A compiler-output snapshot of a CK model in <c>testData/ck-models/</c> as an embedded model of the test host
///     (provenance and refresh: README.md there).
/// </summary>
public sealed class SnapshotCkModel(ICkYamlSerializer ckYamlSerializer, string modelFullName, string fileName)
    : ICkEmbeddedModel
{
    public CkModelId ModelId => new(modelFullName);

    public string Description => $"{modelFullName} (test snapshot)";

    public async Task<CkCompiledModelRoot> GetCompiledModelRootAsync(OperationResult operationResult)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "testData", "ck-models", fileName);
        await using var stream = File.OpenRead(path);
        return await ckYamlSerializer.DeserializeCompiledModelRootAsync(stream, path, operationResult);
    }
}

/// <summary>
///     AB#10464: the GraphQL host of <see cref="MethodGatewayGraphQlTestFixture" /> (real schema, MongoDB, log capture) with
///     the real <c>System.Communication</c> model (snapshot 4.26.0 and its dependency <c>System.Bot</c> 3.9.0) and a
///     configuration whose <c>CommunicationWriteAuthorization:Mode</c> a test sets (<see cref="SetMode" />). Tests of the
///     collection run one after the other.
/// </summary>
public class CommunicationWriteGuardFixture : MethodGatewayGraphQlTestFixture
{
    public const string CommunicationModelFullName = "System.Communication-4.26.0";
    public const string BotModelFullName = "System.Bot-3.9.0";

    private readonly IConfigurationRoot _configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();

    public CommunicationWriteGuardFixture()
    {
        // Registered after ServiceCollectionFixture's empty TryAdd: the last registration wins.
        Services.AddSingleton<IConfiguration>(_configuration);
        Services.AddTransient<ICkEmbeddedModel>(sp => new SnapshotCkModel(sp.GetRequiredService<ICkYamlSerializer>(),
            BotModelFullName, "ck-system.bot-3.9.0.yaml"));
        Services.AddTransient<ICkEmbeddedModel>(sp => new SnapshotCkModel(sp.GetRequiredService<ICkYamlSerializer>(),
            CommunicationModelFullName, "ck-system.communication-4.26.0.yaml"));
    }

    /// <summary>Sets <c>CommunicationWriteAuthorization:Mode</c>; null removes it (the default, LogOnly).</summary>
    public void SetMode(string? mode) => _configuration[CommunicationWriteRoleGuard.ModeConfigurationKey] = mode;

    protected override async Task InitializeServicesAsync()
    {
        await base.InitializeServicesAsync();

        var systemContext = GetSystemContext();
        foreach (var model in new[] { BotModelFullName, CommunicationModelFullName })
        {
            var result = new OperationResult();
            await systemContext.ImportCkModelAsync(new CkModelId(model), result);
            if (result.HasErrors || result.HasFatalErrors)
            {
                throw new InvalidOperationException($"Failed to import {model}: " + result.GetMessages());
            }
        }
    }
}
