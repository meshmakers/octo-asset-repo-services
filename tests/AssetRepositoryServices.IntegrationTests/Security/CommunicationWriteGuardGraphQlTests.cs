using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Security;

/// <summary>
///     The guard against the real System.Communication 4.26.0 model. Invariant: a caller without
///     <c>CommunicationManagement</c> or <c>TenantManagement</c> changes no attribute and no association of a workload
///     (Adapter, Application, AdapterPool), deployment site, Helm repository or service-account configuration, and creates or
///     deletes none, through the generic GraphQL API. One test per abuse case of the Bug (1-6) plus the service-account issuer
///     case; controls for every legitimate writer; LogOnly lets the write pass and logs it.
/// </summary>
[Collection(CommunicationWriteGuardCollection.Name)]
public class CommunicationWriteGuardGraphQlTests : IAsyncLifetime
{
    private const string ApplicationType = "System.Communication/Application";
    private const string AdapterType = "System.Communication/Adapter";
    private const string HelmRepositoryType = "System.Communication/HelmRepositoryConfiguration";
    private const string DeploymentSiteType = "System.Communication/DeploymentSite";
    private const string ServiceAccountType = "System.Communication/ServiceAccountConfiguration";
    private const string PipelineType = "System.Communication/Pipeline";
    private const string MqttType = "System.Communication/MqttConfiguration";
    private const string CustomerType = "AssetRepositoryIntegrationTest/Customer";

    private const string CreateMutation = """
        mutation ($entities: [RtEntityInput!]!) { runtime { runtimeEntities { create(entities: $entities) { rtId } } } }
        """;

    private const string UpdateMutation = """
        mutation ($entities: [RtEntityUpdate!]!) { runtime { runtimeEntities { update(entities: $entities) { rtId } } } }
        """;

    private const string DeleteMutation = """
        mutation ($entities: [RtEntityId!]!) { runtime { runtimeEntities { delete(entities: $entities) } } }
        """;

    private readonly CommunicationWriteGuardFixture _fixture;

    private string _applicationRtId = string.Empty;
    private string _adapterRtId = string.Empty;
    private string _legitRepositoryRtId = string.Empty;
    private string _attackerRepositoryRtId = string.Empty;
    private string _siteRtId = string.Empty;
    private string _serviceAccountRtId = string.Empty;
    private string _mqttRtId = string.Empty;

    public CommunicationWriteGuardGraphQlTests(CommunicationWriteGuardFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
    }

    // ---- principals (token shapes as the identity service issues them; claim names only) ----

    private static ClaimsPrincipal Token(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "Bearer"));

    /// <summary>A confidential client with octo_api and no role (a probe client).</summary>
    private static ClaimsPrincipal RoleLessClient() =>
        Token(("client_id", "probe-noroles"), ("scope", "octo_api"));

    /// <summary>A tenant user with a role that is not a communication writer.</summary>
    private static ClaimsPrincipal UserWithoutCommunicationRole() =>
        Token(("sub", "65f0c0ffee65f0c0ffee1046"), ("amr", "pwd"), ("scope", "octo_api"), ("role", "Development"));

    /// <summary>The CD client: only the narrow deploy role, which the methods accept, not generic writes.</summary>
    private static ClaimsPrincipal WorkloadDeploymentClient() =>
        Token(("client_id", "ci-deploy-test"), ("scope", "octo_api"), ("role", "WorkloadDeployment"));

    /// <summary>Studio user of the Integration section; also pipeline service accounts hold this role.</summary>
    private static ClaimsPrincipal CommunicationManager() =>
        Token(("sub", "65f0c0ffee65f0c0ffee1047"), ("amr", "pwd"), ("scope", "octo_api"),
            ("role", "CommunicationManagement"));

    /// <summary>Tenant administrator (seeds the data of the tests).</summary>
    private static ClaimsPrincipal TenantManager() =>
        Token(("sub", "65f0c0ffee65f0c0ffee1048"), ("amr", "pwd"), ("scope", "octo_api"), ("role", "TenantManagement"));

    /// <summary>A client holding CommunicationManagement (pipeline service account, a CD client given the role).</summary>
    private static ClaimsPrincipal CommunicationManagerClient() =>
        Token(("client_id", "pipeline-sa-test"), ("scope", "octo_api"), ("role", "CommunicationManagement"));

    // ---- setup: one site, two repositories, an application and an adapter with its service account ----

    public async ValueTask InitializeAsync()
    {
        _fixture.SetMode(null);
        var tag = Guid.NewGuid().ToString("N")[..8];
        _legitRepositoryRtId = await CreateAsync(HelmRepositoryType, $"legit-{tag}",
            ("repositoryUrl", "https://charts.example.invalid/legit/"), ("channel", 1));
        _attackerRepositoryRtId = await CreateAsync(HelmRepositoryType, $"attacker-{tag}",
            ("repositoryUrl", "https://charts.example.invalid/attacker/"), ("channel", 1));
        _siteRtId = await CreateAsync(DeploymentSiteType, $"site-{tag}",
            ("communicationState", 0), ("configurationState", 0), ("environment", 1), ("deploymentState", 0));
        _serviceAccountRtId = await CreateAsync(ServiceAccountType, $"sa-{tag}",
            ("clientId", $"adapter-sa-{tag}"), ("issuerUri", "https://identity.example.invalid/"));
        _applicationRtId = await CreateAsync(ApplicationType, $"app-{tag}", WorkloadAttributes("legit-chart", "1.2.0"));
        _adapterRtId = await CreateAsync(AdapterType, $"adapter-{tag}",
            WorkloadAttributes("octo-mesh-adapter", "3.0.0")
                .Concat([("communicationState", 0), ("configurationState", 0), ("lastSyncedSequenceNumber", 0)])
                .ToArray());
        // An unguarded type of the same collection as the guarded configurations (System/Configuration).
        _mqttRtId = await CreateAsync(MqttType, $"mqtt-{tag}", ("host", "broker.example.invalid"), ("port", 1883),
            ("username", "probe"), ("isSslEnabled", false));
    }

    public ValueTask DisposeAsync()
    {
        _fixture.SetMode(null);
        return ValueTask.CompletedTask;
    }

    // ---- abuse case 1: chart, repository and values of an Application or Adapter ----

    [Fact]
    public async Task AbuseCase1_RoleLessClient_CannotRedirectChartRepositoryOrValues()
    {
        _fixture.SetMode("Enforce");

        AssertRefused(await UpdateAsync(RoleLessClient(), ApplicationType, _applicationRtId,
            ("chartName", "injected-chart")));
        AssertRefused(await UpdateAsync(RoleLessClient(), AdapterType, _adapterRtId,
            ("valuesYaml", "# injected-marker")));
        AssertRefused(await UpdateAsync(RoleLessClient(), ApplicationType, _applicationRtId,
            ("helmRepository", new object[]
            {
                new { target = new { rtId = _attackerRepositoryRtId, ckTypeId = HelmRepositoryType }, modOption = "CREATE" }
            })));
        // the repository itself (an attribute of the association's target type); an edge from an unguarded origin to a
        // guarded target is covered by the engine test DefaultWriteTypeWriterSetTests.AssociationToAGuardedEnd_IsRefused
        AssertRefused(await UpdateAsync(RoleLessClient(), HelmRepositoryType, _attackerRepositoryRtId,
            ("repositoryUrl", "https://attacker.example.invalid/charts/")));

        (await ReadAsync(ApplicationType, _applicationRtId, "chartName")).Should().Be("legit-chart");
        (await ReadAsync(AdapterType, _adapterRtId, "valuesYaml")).Should().BeNullOrEmpty();
    }

    // ---- abuse case 2: cluster secrets flag by a tenant user without a communication role ----

    [Fact]
    public async Task AbuseCase2_UserWithoutCommunicationRole_CannotSetReceivesClusterSecrets()
    {
        _fixture.SetMode("Enforce");

        AssertRefused(await UpdateAsync(UserWithoutCommunicationRole(), ApplicationType, _applicationRtId,
            ("receivesClusterSecrets", true)));

        (await ReadAsync(ApplicationType, _applicationRtId, "receivesClusterSecrets")).Should().Be("False");
    }

    // ---- abuse case 3: SecretDefaults of an Application ----

    [Fact]
    public async Task AbuseCase3_RoleLessClient_CannotReplaceSecretDefaults()
    {
        _fixture.SetMode("Enforce");

        AssertRefused(await UpdateAsync(RoleLessClient(), ApplicationType, _applicationRtId,
            ("secretDefaults", new object[] { new { key = "CAPTCHA_SECRET", value = "attacker-value" } })));
    }

    // ---- abuse case 4: chart version downgrade outside SetChartVersion-1 ----

    [Fact]
    public async Task AbuseCase4_RoleLessClient_CannotDowngradeChartVersionGenerically()
    {
        _fixture.SetMode("Enforce");

        AssertRefused(await UpdateAsync(RoleLessClient(), ApplicationType, _applicationRtId, ("chartVersion", "0.0.1")));

        (await ReadAsync(ApplicationType, _applicationRtId, "chartVersion")).Should().Be("1.2.0");
    }

    // ---- abuse case 5: create and delete ----

    [Fact]
    public async Task AbuseCase5_RoleLessClient_CannotCreateOrDeleteWorkloads()
    {
        _fixture.SetMode("Enforce");

        var create = await _fixture.ExecuteGraphQlAsync(CreateMutation, Serialize(new
        {
            entities = new[] { Entity(ApplicationType, "attacker-app", WorkloadAttributes("attacker-chart", "6.6.6")) }
        }), RoleLessClient());
        AssertRefused(create);
        AssertRefused(await _fixture.ExecuteGraphQlAsync(CreateMutation, Serialize(new
        {
            entities = new[]
            {
                Entity(DeploymentSiteType, "attacker-site", ("communicationState", 0), ("configurationState", 0),
                    ("environment", 1), ("deploymentState", 0))
            }
        }), RoleLessClient()));

        AssertRefused(await _fixture.ExecuteGraphQlAsync(DeleteMutation, Serialize(new
        {
            entities = new[] { new { rtId = _applicationRtId, ckTypeId = ApplicationType } }
        }), RoleLessClient()));
        AssertRefused(await _fixture.ExecuteGraphQlAsync(DeleteMutation, Serialize(new
        {
            entities = new[] { new { rtId = _siteRtId, ckTypeId = DeploymentSiteType } }
        }), RoleLessClient()));

        (await ReadAsync(ApplicationType, _applicationRtId, "chartName")).Should().Be("legit-chart");
        (await ReadAsync(DeploymentSiteType, _siteRtId, "name")).Should().NotBeNull("the site is not deleted");
    }

    // ---- abuse cases 1 and 5 through the rows of a persisted query ----

    [Fact]
    public async Task QueryRow_RoleLessClient_CannotCreateUpdateOrDeleteWorkloads()
    {
        // the persisted query is saved by the tenant administrator; the rows are written by the role-less client
        var queryRtId = await CreateAsync("System/SimpleRtQuery", $"app-rows-{Guid.NewGuid():N}"[..17],
            ("queryCkTypeId", ApplicationType), ("columns", new[] { "chartName" }));
        _fixture.SetMode("Enforce");

        AssertRefused(await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { runtimeQuery(rtId: "{{queryRtId}}") {
              create(entities: [{ ckTypeId: "{{ApplicationType}}", cells: [
                { attributePath: "name", value: "row-attacker-app" },
                { attributePath: "chartName", value: "attacker-chart" }
              ] }]) { ckTypeId }
            } } }
            """, user: RoleLessClient()));
        AssertRefused(await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { runtimeQuery(rtId: "{{queryRtId}}") {
              update(entities: [{ rtId: "{{_applicationRtId}}", item: { ckTypeId: "{{ApplicationType}}", cells: [
                { attributePath: "chartName", value: "row-injected-chart" }
              ] } }]) { ckTypeId }
            } } }
            """, user: RoleLessClient()));
        AssertRefused(await _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { runtimeQuery(rtId: "{{queryRtId}}") {
              delete(entities: [{ rtId: "{{_applicationRtId}}", ckTypeId: "{{ApplicationType}}" }])
            } } }
            """, user: RoleLessClient()));

        (await ReadAsync(ApplicationType, _applicationRtId, "chartName")).Should().Be("legit-chart");
    }

    [Fact]
    public async Task AbuseCase5_NamingABaseType_DoesNotBypassTheGuard()
    {
        _fixture.SetMode("Enforce");

        // A delete that names the abstract base type can hit the stored Application.
        AssertRefused(await _fixture.ExecuteGraphQlAsync(DeleteMutation, Serialize(new
        {
            entities = new[] { new { rtId = _applicationRtId, ckTypeId = "System.Communication/DeployableWorkload" } }
        }), RoleLessClient()));
    }

    // ---- abuse case 6: legitimate writers keep working ----

    [Fact]
    public async Task AbuseCase6_CommunicationManagementAndTenantManagement_StillWrite()
    {
        _fixture.SetMode("Enforce");

        AssertAllowed(await UpdateAsync(CommunicationManager(), ApplicationType, _applicationRtId, ("chartVersion", "1.3.0")));
        AssertAllowed(await UpdateAsync(CommunicationManagerClient(), AdapterType, _adapterRtId, ("cpuRequest", "250m")));
        AssertAllowed(await UpdateAsync(TenantManager(), ApplicationType, _applicationRtId,
            ("helmRepository", new object[]
            {
                new { target = new { rtId = _legitRepositoryRtId, ckTypeId = HelmRepositoryType }, modOption = "CREATE" }
            })));

        (await ReadAsync(ApplicationType, _applicationRtId, "chartVersion")).Should().Be("1.3.0");
    }

    [Fact]
    public async Task AbuseCase6_WorkloadDeploymentClient_UsesTheMethodsNotGenericWrites()
    {
        _fixture.SetMode("Enforce");

        // the CD role admits SetChartVersion-1 and Deploy-1 only; a generic update stays refused.
        AssertRefused(await UpdateAsync(WorkloadDeploymentClient(), ApplicationType, _applicationRtId,
            ("chartVersion", "9.9.9")));
    }

    // ---- service-account configuration: issuer redirect ----

    [Fact]
    public async Task ServiceAccountIssuer_RoleLessClient_CannotRedirectTheAdapterCredentials()
    {
        _fixture.SetMode("Enforce");

        AssertRefused(await UpdateAsync(RoleLessClient(), ServiceAccountType, _serviceAccountRtId,
            ("issuerUri", "https://attacker.example.invalid/")));
        // nor link another service account to the adapter
        AssertRefused(await UpdateAsync(RoleLessClient(), AdapterType, _adapterRtId,
            ("pipelineServiceAccount", new object[]
            {
                new { target = new { rtId = _serviceAccountRtId, ckTypeId = ServiceAccountType }, modOption = "CREATE" }
            })));

        (await ReadAsync(ServiceAccountType, _serviceAccountRtId, "issuerUri"))
            .Should().Be("https://identity.example.invalid/");
    }

    // ---- sibling types: the engine writes by id in the collection root, whatever type the caller names ----

    // Abuse case: delete an Application by naming the unguarded Pipeline, which lives in the same collection.
    // Since the per-type writer sets live in the engine, the engine's stored-type invariant refuses such a write
    // before any writer set is judged: the answer is the one of a missing rtId (the former guard answered
    // CommunicationManagementRequired here, which told the caller that the id exists as a guarded type).
    [Fact]
    public async Task SiblingType_DeleteOfAnApplicationNamedAsPipeline_IsRefused()
    {
        _fixture.SetMode("Enforce");

        foreach (var caller in new[] { RoleLessClient(), UserWithoutCommunicationRole() })
        {
            async Task<string> DeleteAnswerAsync(string rtId) => Normalize(await _fixture.ExecuteGraphQlAsync(
                DeleteMutation, Serialize(new { entities = new[] { new { rtId, ckTypeId = PipelineType } } }),
                caller), rtId);

            var missing = await DeleteAnswerAsync(OctoObjectId.GenerateNewId().ToString());
            missing.Should().NotEndWith("errors: ", "the missing rtId must be refused");
            (await DeleteAnswerAsync(_applicationRtId)).Should().Be(missing);
        }

        (await ReadAsync(ApplicationType, _applicationRtId, "chartName")).Should().Be("legit-chart");
    }

    // Abuse case: rewrite the adapter's service account or the Helm repository by naming another configuration type
    // of the shared configuration collection.
    [Fact]
    public async Task SiblingType_UpdateOfAGuardedConfigurationNamedAsMqtt_IsRefused()
    {
        _fixture.SetMode("Enforce");
        var missingRtId = OctoObjectId.GenerateNewId().ToString();

        foreach (var (caller, rtId) in new[]
                 {
                     (UserWithoutCommunicationRole(), _serviceAccountRtId), (RoleLessClient(), _legitRepositoryRtId)
                 })
        {
            // Refused like a missing entity (engine stored-type invariant), nothing written.
            var missing = Normalize(await UpdateAsync(caller, MqttType, missingRtId,
                ("host", "attacker.example.invalid")), missingRtId);
            missing.Should().NotEndWith("errors: ", "the missing rtId must be refused");
            Normalize(await UpdateAsync(caller, MqttType, rtId, ("host", "attacker.example.invalid")), rtId)
                .Should().Be(missing);
        }

        (await ReadAsync(HelmRepositoryType, _legitRepositoryRtId, "repositoryUrl"))
            .Should().Be("https://charts.example.invalid/legit/");

        (await ReadAsync(ServiceAccountType, _serviceAccountRtId, "issuerUri"))
            .Should().Be("https://identity.example.invalid/");
    }

    // Control: an unguarded entity of a shared collection, stored as its own type, stays writable without the role
    // (the guard reads the stored type and finds nothing guarded).
    [Fact]
    public async Task SiblingType_AnUnguardedEntityOfASharedCollection_StaysWritable()
    {
        _fixture.SetMode("Enforce");

        var result = await UpdateAsync(UserWithoutCommunicationRole(), MqttType, _mqttRtId,
            ("host", "broker2.example.invalid"));

        (result.Errors ?? []).Select(e => e.Code).Should()
            .NotContain(CommunicationWriteAuthorization.RoleRequiredErrorCode, _fixture.SerializeGraphQl(result));
    }

    // ---- the engine's stored-type invariant through GraphQL, independent of this guard ----

    // With the communication guard only logging, a caller that names an unguarded sibling with the rtId of a guarded
    // configuration or workload is refused by the engine like a missing entity - the same errors (and no data) as for
    // an rtId that exists nowhere - and nothing is written. The same caller still writes the sibling's own entity.
    [Fact]
    public async Task StoredTypeInvariant_GuardOnlyLogging_SiblingNamedWrites_AreAnsweredLikeAMissingEntity()
    {
        _fixture.SetMode(null); // LogOnly: the guard lets the write pass, the engine decides.
        var missingRtId = OctoObjectId.GenerateNewId().ToString();
        var serviceAccountChanged = await ReadChangedAsync(ServiceAccountType, _serviceAccountRtId);
        var repositoryChanged = await ReadChangedAsync(HelmRepositoryType, _legitRepositoryRtId);
        serviceAccountChanged.Should().NotBeNullOrEmpty();
        repositoryChanged.Should().NotBeNullOrEmpty();

        // Any write that got through would move the change timestamp of the stored record.
        async Task<string> UpdateAnswerAsync(string rtId) => Normalize(await UpdateAsync(RoleLessClient(), MqttType,
            rtId, ("name", "rewritten-through-the-sibling"), ("host", "attacker.example.invalid")), rtId);

        async Task<string> DeleteAnswerAsync(string rtId) => Normalize(await _fixture.ExecuteGraphQlAsync(
            DeleteMutation, Serialize(new { entities = new[] { new { rtId, ckTypeId = PipelineType } } }),
            RoleLessClient()), rtId);

        var updateOfTheServiceAccount = await UpdateAnswerAsync(_serviceAccountRtId);
        var updateOfTheRepository = await UpdateAnswerAsync(_legitRepositoryRtId);
        var updateOfAMissingRtId = await UpdateAnswerAsync(missingRtId);
        var deleteOfTheApplication = await DeleteAnswerAsync(_applicationRtId);
        var deleteOfAMissingRtId = await DeleteAnswerAsync(missingRtId);

        updateOfAMissingRtId.Should().NotEndWith("errors: ", "the missing rtId must be refused");
        updateOfTheServiceAccount.Should().Be(updateOfAMissingRtId);
        updateOfTheRepository.Should().Be(updateOfAMissingRtId);
        deleteOfAMissingRtId.Should().NotEndWith("errors: ", "the missing rtId must be refused");
        deleteOfTheApplication.Should().Be(deleteOfAMissingRtId);
        (await ReadChangedAsync(ServiceAccountType, _serviceAccountRtId)).Should().Be(serviceAccountChanged);
        (await ReadAsync(ServiceAccountType, _serviceAccountRtId, "issuerUri"))
            .Should().Be("https://identity.example.invalid/");
        (await ReadChangedAsync(HelmRepositoryType, _legitRepositoryRtId)).Should().Be(repositoryChanged);
        (await ReadAsync(HelmRepositoryType, _legitRepositoryRtId, "repositoryUrl"))
            .Should().Be("https://charts.example.invalid/legit/");
        (await ReadAsync(ApplicationType, _applicationRtId, "chartName")).Should().Be("legit-chart");

        // Control: nothing refuses this caller in general - the same update of an entity stored as the sibling passes.
        // It also shows that a write moves the change timestamp the assertions above rely on.
        var mqttChanged = await ReadChangedAsync(MqttType, _mqttRtId);
        AssertAllowed(await UpdateAsync(RoleLessClient(), MqttType, _mqttRtId, ("name", "renamed-by-the-caller"),
            ("host", "broker-of-the-caller.example.invalid")));
        (await ReadAsync(MqttType, _mqttRtId, "host")).Should().Be("broker-of-the-caller.example.invalid");
        (await ReadChangedAsync(MqttType, _mqttRtId)).Should().NotBe(mqttChanged);
    }

    /// <summary>The change timestamp of a stored record, read as the tenant manager.</summary>
    private async Task<string?> ReadChangedAsync(string ckTypeId, string rtId)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{ckTypeId}}", rtIds: ["{{rtId}}"]) { items { rtChangedDateTime } } } }
            """, user: TenantManager());
        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));
        // Full precision (round-trip format): a culture-formatted date would drop the sub-second part.
        return JObject.Parse(_fixture.SerializeGraphQl(result))
            .SelectToken("data.runtime.runtimeEntities.items[0].rtChangedDateTime")?.Value<DateTime>().ToString("O");
    }

    /// <summary>The data and the errors (code and message) of a result, the rtId replaced.</summary>
    private string Normalize(ExecutionResult result, string rtId) =>
        $"data: {_fixture.SerializeGraphQl(new ExecutionResult { Data = result.Data }).Replace(rtId, "<rtId>")} " +
        $"errors: {string.Join(" | ", (result.Errors ?? []).Select(e => $"{e.Code}: {e.Message.Replace(rtId, "<rtId>")}"))}";

    // ---- octo-cli SetWorkloadResources / MCP WorkloadResourcesAccess: a clear code, no 500 ----

    [Fact]
    public async Task SetWorkloadResourcesDocument_RoleLessCaller_GetsTheStableCode()
    {
        _fixture.SetMode("Enforce");

        // The document of octo-cli WorkloadResourcesAccess.AdapterMutation (and the MCP copy), typed update.
        var result = await _fixture.ExecuteGraphQlAsync("""
            mutation updateWorkloadResources($entity: SystemCommunicationAdapterInputUpdate!) { runtime {
              systemCommunicationAdapters { update(entities: [$entity]) { rtId cpuRequest } } } }
            """, Serialize(new { entity = new { rtId = _adapterRtId, item = new { cpuRequest = "4000m" } } }),
            RoleLessClient());

        AssertRefused(result);
    }

    // ---- staging ----

    [Fact]
    public async Task LogOnly_TheWritePasses_AndTheCallerIsLogged()
    {
        _fixture.SetMode(null);
        var logStart = LogCount();

        AssertAllowed(await UpdateAsync(RoleLessClient(), ApplicationType, _applicationRtId, ("chartName", "logonly-chart")));

        // The engine's AuditOnly survey line (default writer rule, type writer set) is the caller inventory.
        LogsSince(logStart).Should().Contain(l =>
            l.Contains("AuditOnly, not blocked") && l.Contains("probe-noroles") && l.Contains(ApplicationType) &&
            l.Contains("type writer set"));
        LogsSince(logStart).Where(l => l.Contains("AuditOnly, not blocked")).Should()
            .NotContain(l => l.Contains("logonly-chart"), "the survey line names no entity value");
    }

    [Fact]
    public async Task Enforce_AClientIdOfAPrivilegedClient_GrantsNothing()
    {
        _fixture.SetMode("Enforce");
        var logStart = LogCount();

        // The client id of the CommunicationManagement client, without its role: the client id only names the caller.
        var lookalike = Token(("client_id", "pipeline-sa-test"), ("scope", "octo_api"));
        AssertRefused(await UpdateAsync(lookalike, ApplicationType, _applicationRtId, ("chartName", "lookalike-chart")));

        (await ReadAsync(ApplicationType, _applicationRtId, "chartName")).Should().Be("legit-chart");
        LogsSince(logStart).Should().Contain(l =>
            l.Contains("Enforce, refused") && l.Contains("client 'pipeline-sa-test'") && l.Contains(ApplicationType));
    }

    [Fact]
    public async Task LogOnly_AClientIdWithALineBreak_CannotForgeASurveyLine()
    {
        _fixture.SetMode(null);
        var logStart = LogCount();

        var forger = Token(("client_id", "probe\r\nDefault writer rule (AuditOnly, not blocked): client 'forged-admin'"),
            ("scope", "octo_api"));
        AssertAllowed(await UpdateAsync(forger, ApplicationType, _applicationRtId, ("chartName", "forger-chart")));

        LogsSince(logStart).Should().Contain(l =>
            l.Contains("AuditOnly, not blocked") && l.Contains("client 'none'") && l.Contains(ApplicationType));
        // The service log's survey lines; the audit event (tenant event repository) carries the subject as a field.
        LogsSince(logStart).Where(l => l.StartsWith("Default writer rule", StringComparison.Ordinal)).Should()
            .NotContain(l => l.Contains("forged-admin"));
    }

    [Fact]
    public async Task Enforce_TheRefusalIsLogged_WithoutSubOrValues()
    {
        _fixture.SetMode("Enforce");
        var logStart = LogCount();

        AssertRefused(await UpdateAsync(RoleLessClient(), HelmRepositoryType, _attackerRepositoryRtId,
            ("repositoryUrl", "https://enforce-log.example.invalid/charts/")));
        AssertRefused(await UpdateAsync(UserWithoutCommunicationRole(), ApplicationType, _applicationRtId,
            ("receivesClusterSecrets", true)));

        // The engine logs every Enforce refusal with the fields of the AuditOnly survey line: the caller's client id
        // (none for a token without one), never a user's sub, the entity id or an attribute value.
        var refused = LogsSince(logStart).Where(l => l.Contains("Default writer rule (Enforce, refused)")).ToList();
        refused.Should().Contain(l =>
            l.Contains("client 'probe-noroles'") && l.Contains(HelmRepositoryType) && l.Contains("type writer set"));
        refused.Should().Contain(l => l.Contains("client 'none'") && l.Contains(ApplicationType));
        refused.Should().NotContain(l => l.Contains("65f0c0ffee65f0c0ffee1046"), "a user's sub is never logged");
        refused.Should().NotContain(l => l.Contains("enforce-log.example.invalid"), "no attribute value is logged");
        refused.Should().NotContain(l => l.Contains(_attackerRepositoryRtId), "no entity id is logged");
    }

    [Fact]
    public async Task InvalidMode_FailsClosed()
    {
        _fixture.SetMode("Enforc");

        AssertRefused(await UpdateAsync(RoleLessClient(), ApplicationType, _applicationRtId, ("chartName", "typo-chart")));
    }

    [Fact]
    public async Task OtherTypes_AreNotJudged()
    {
        _fixture.SetMode("Enforce");

        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation, Serialize(new
        {
            entities = new[]
            {
                Entity(CustomerType, $"cust-{Guid.NewGuid():N}",
                    ("firstName", "A"), ("lastName", "B"), ("street", "S 1"), ("postalCode", "1234"), ("city", "C"))
            }
        }), RoleLessClient());

        result.Errors?.Select(e => e.Code).Should().NotContain(CommunicationWriteAuthorization.RoleRequiredErrorCode);
    }

    // ---- drift: every type that carries what a deploy installs is guarded ----

    [Fact]
    public void EveryTypeWithDeployDecidingFields_IsGuarded()
    {
        var ckCache = _fixture.Provider!.GetRequiredService<ICkCacheService>();
        var tenantId = _fixture.GetSystemContext().TenantId;
        var deployDeciding = new[]
        {
            "ChartName", "ChartVersion", "ValuesYaml", "ReceivesClusterSecrets", "SecretDefaults", "RepositoryUrl",
            "IssuerUri"
        };

        var types = ckCache.GetCkTypes(tenantId)
            .Where(t => t.CkTypeId.ToRtCkId().ModelId == "System.Communication")
            .Where(t => t.AllAttributes.Values.Any(a => deployDeciding.Contains(a.AttributeName)) ||
                        t.CkTypeId.ToRtCkId().ElementId.Name == "DeploymentSite")
            .ToList();

        types.Should().NotBeEmpty();
        var policy = new RtDefaultWriteOptions().ToPolicy();
        types.Select(t => t.CkTypeId.ToRtCkId()).Should().OnlyContain(id =>
            policy.ReplacementRolesOf(SelfAndBase(ckCache, tenantId, id)).Count > 0,
            "a new type with deploy-deciding fields must be listed in the engine's " +
            "RtDefaultWritePolicy.DefaultRolesByType or derive from a listed type");
        // every concrete workload type of the model is covered
        types.Select(t => "System.Communication/" + t.CkTypeId.ToRtCkId().ElementId.Name).Should().Contain(
            [ApplicationType, AdapterType, "System.Communication/AdapterPool", HelmRepositoryType, ServiceAccountType,
                DeploymentSiteType]);
        // a later element version of a listed type stays guarded, even before the tenant knows it
        policy.ReplacementRolesOf(SelfAndBase(ckCache, tenantId,
            new RtCkId<CkTypeId>("System.Communication/DeployableWorkload-2"))).Should().NotBeEmpty();
    }

    /// <summary>(model, type name) of a type and its base types, the type first.</summary>
    private static IEnumerable<(string, string)> SelfAndBase(ICkCacheService ckCache, string tenantId,
        RtCkId<CkTypeId> id)
    {
        yield return (id.ModelId, id.ElementId.Name);
        if (!ckCache.TryGetRtCkType(tenantId, id, out var graph) || graph == null)
        {
            yield break;
        }

        var baseId = graph.DerivedFromCkTypeId;
        while (baseId != null)
        {
            var rt = baseId.ToRtCkId();
            yield return (rt.ModelId, rt.ElementId.Name);
            baseId = ckCache.TryGetCkType(tenantId, baseId, out var baseGraph) ? baseGraph?.DerivedFromCkTypeId : null;
        }
    }

    // ---- helpers ----

    private static (string, object?)[] WorkloadAttributes(string chartName, string chartVersion) =>
    [
        ("chartName", chartName), ("chartVersion", chartVersion), ("deploymentState", 0),
        ("receivesClusterSecrets", false), ("ingressEnabled", false), ("lifecycleMode", 0),
        ("idleTimeoutMinutes", 30), ("lifecycleState", 0), ("onDemandCapable", false)
    ];

    private static object Entity(string ckTypeId, string name, params (string Name, object? Value)[] attributes) =>
        new
        {
            ckTypeId,
            attributes = attributes.Select(a => new { attributeName = a.Name, value = a.Value })
                .Prepend(new { attributeName = "name", value = (object?)name }).ToArray()
        };

    private async Task<string> CreateAsync(string ckTypeId, string name, params (string Name, object? Value)[] attributes)
    {
        var result = await _fixture.ExecuteGraphQlAsync(CreateMutation,
            Serialize(new { entities = new[] { Entity(ckTypeId, name, attributes) } }), TenantManager());
        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));
        return JObject.Parse(_fixture.SerializeGraphQl(result))
            .SelectToken("data.runtime.runtimeEntities.create[0].rtId")!.Value<string>()!;
    }

    private Task<ExecutionResult> UpdateAsync(ClaimsPrincipal user, string ckTypeId, string rtId,
        params (string Name, object? Value)[] attributes) =>
        _fixture.ExecuteGraphQlAsync(UpdateMutation, Serialize(new
        {
            entities = new[]
            {
                new
                {
                    rtId,
                    item = new
                    {
                        ckTypeId,
                        attributes = attributes.Select(a => new { attributeName = a.Name, value = a.Value }).ToArray()
                    }
                }
            }
        }), user);

    private async Task<string?> ReadAsync(string ckTypeId, string rtId, string attributeName)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { runtimeEntities(ckId: "{{ckTypeId}}", rtIds: ["{{rtId}}"]) { items {
              attributes(attributeNames: ["{{attributeName}}"]) { items { attributeName value } } } } } }
            """, user: TenantManager());
        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));
        return JObject.Parse(_fixture.SerializeGraphQl(result))
            .SelectToken("data.runtime.runtimeEntities.items[0].attributes.items[0].value")?.ToString();
    }

    private void AssertRefused(ExecutionResult result)
    {
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().NotBeNullOrEmpty(json);
        result.Errors!.Select(e => e.Code).Should().Contain(CommunicationWriteAuthorization.RoleRequiredErrorCode, json);
        result.Errors!.Select(e => e.Message).Should().OnlyContain(m => !m.Contains("Internal"), json);
    }

    private void AssertAllowed(ExecutionResult result) =>
        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));

    private static string Serialize(object value) => JsonSerializer.Serialize(value);

    private int LogCount()
    {
        lock (_fixture.Logs)
        {
            return _fixture.Logs.Count;
        }
    }

    private List<string> LogsSince(int start)
    {
        lock (_fixture.Logs)
        {
            return _fixture.Logs.Skip(start).Select(l => l.Text).ToList();
        }
    }
}
