using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Asp.Versioning;
using FakeItEasy;
using FakeItEasy.Sdk;
using FluentAssertions;
using GraphQL;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Caches;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Common.DistributionEventHub.Services;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Commands;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Configuration;

/// <summary>
///     A route tenant that does not exist (never created, or deleted while the request is in flight) answers with the
///     error contract of the tenant gate - 404 for a caller of that tenant, 403 for any other caller - and never with a
///     500. Driven through the real <c>UseOctoTenantAuthorization()</c> pipeline, the real <c>{tenantId:tenantId}</c>
///     route constraint, the real GraphQL document executor and the real REST controllers. Stand-ins: the authentication
///     handler, the tenant registry (<see cref="ISystemContext" />) and the services behind the controllers.
/// </summary>
public class TenantNotFoundGatePipelineTests
{
    private const string Existing = "tenant-existing";
    private const string Deleted = "tenant-deleted";
    private const string Broken = "tenant-broken";
    private const string Other = "tenant-other";

    // ---- GraphQL ---------------------------------------------------------------------------------

    [Fact]
    public async Task GraphQl_OwnTokenOnADeletedTenant_Is404()
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.PostGraphQlAsync(Deleted, Deleted);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, await host.DescribeAsync(response));
    }

    [Fact]
    public async Task GraphQl_ForeignTokenOnADeletedTenant_Is403()
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.PostGraphQlAsync(Deleted, Other);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await host.DescribeAsync(response));
    }

    [Fact]
    public async Task GraphQl_TenantDeletedWhileItsSchemaIsBuilt_OwnToken_Is404()
    {
        await using var host = await NotFoundHost.StartAsync();
        host.TenantResolvesButSchemaBuildFindsItDeleted(Deleted);

        var response = await host.PostGraphQlAsync(Deleted, Deleted);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "the schema build wraps the not-found of the deleted tenant; the gate must still see it");
    }

    [Fact]
    public async Task GraphQl_TenantDeletedWhileItsSchemaIsBuilt_ForeignToken_Is403()
    {
        await using var host = await NotFoundHost.StartAsync();
        host.TenantResolvesButSchemaBuildFindsItDeleted(Deleted);

        var response = await host.PostGraphQlAsync(Deleted, Other);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await host.DescribeAsync(response));
    }

    [Fact]
    public async Task GraphQl_ExistingTenant_IsUnaffected()
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.PostGraphQlAsync(Existing, Existing);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Should().Contain("\"probe\"");
    }

    [Fact]
    public async Task GraphQl_OtherSchemaBuildFailure_KeepsItsBehaviour()
    {
        await using var host = await NotFoundHost.StartAsync();
        host.SchemaBuildFails(Existing, new InvalidOperationException("ck cache gone"));

        var response = await host.PostGraphQlAsync(Existing, Existing);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        host.LastUnhandled.Should().BeOfType<OctoGraphQLException>("a schema build failure is still reported as such");
    }

    [Fact]
    public async Task GraphQl_WrappedNotFoundOfARegisteredTenant_IsNotTurnedInto404()
    {
        // The gate answers 404/403 only when the registry confirms the route tenant is missing; a not-found from the
        // schema build of a tenant that is still registered stays an error.
        await using var host = await NotFoundHost.StartAsync();
        host.SchemaBuildFails(Existing, TenantException.TenantDoesNotExist(Existing));

        var response = await host.PostGraphQlAsync(Existing, Existing);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    // ---- REST ------------------------------------------------------------------------------------

    public static TheoryData<string, string> RestActions => new()
    {
        { "POST", "/{0}/v1/Models/ResolveDependenciesBatch" },
        { "POST", "/{0}/v1/Models/ResolveDependencies" },
        { "GET", "/{0}/v1/Models/LibraryStatus" },
        { "GET", "/{0}/v1/Models/IndexStates" },
        { "POST", "/{0}/v1/Models/ImportCk" },
        { "POST", "/{0}/v1/Models/ValidateCk" },
        { "POST", "/{0}/v1/Models/ImportFromCatalog" },
        { "POST", "/{0}/v1/Models/CheckUpgrade" },
        { "POST", "/{0}/v1/Models/ImportFromCatalogBatch" },
        { "GET", "/{0}/v1/Models/Model/MigrationHistory" },
        { "POST", "/{0}/v1/Models/ExportRtByQuery" },
        { "POST", "/{0}/v1/Models/ExportRtByDeepGraph" },
        { "POST", "/{0}/v1/Models/ImportRt?importStrategy=Upsert" },
        { "GET", "/{0}/v1/LargeBinaries?largeBinaryId=65a000000000000000000001" }
    };

    [Theory]
    [MemberData(nameof(RestActions))]
    public async Task Rest_OwnTokenOnADeletedTenant_Is404(string method, string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync(method, route, Deleted, Deleted);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound, await host.DescribeAsync(response));
    }

    [Theory]
    [MemberData(nameof(RestActions))]
    public async Task Rest_ForeignTokenOnADeletedTenant_Is403(string method, string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync(method, route, Deleted, Other);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await host.DescribeAsync(response));
    }

    [Theory]
    [MemberData(nameof(RestActions))]
    public async Task Rest_OtherFailure_StaysA500(string method, string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync(method, route, Broken, Broken);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Fact]
    public async Task Rest_ExistingTenant_IsUnaffected()
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync("POST", "/{0}/v1/Models/ResolveDependenciesBatch", Existing,
            Existing);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // Index states and their counts name collections, types and errors of a tenant: a token of another tenant gets
    // nothing, and the tenant is not even resolved.

    [Theory]
    [InlineData("/{0}/v1/Models/IndexStates")]
    [InlineData("/{0}/v1/Models/IndexStates?state=failed&state=missing")]
    [InlineData("/{0}/v1/Models/LibraryStatus")]
    public async Task Rest_IndexStatesOfAnotherTenant_Are403(string route)
    {
        await using var host = await NotFoundHost.StartAsync(UserTokenTenantEnforcementMode.Enforce);

        var foreign = await host.SendRestAsync("GET", route, Existing, Other);

        foreign.StatusCode.Should().Be(HttpStatusCode.Forbidden, await host.DescribeAsync(foreign));
        A.CallTo(() => host.SystemContext.FindTenantContextAsync(A<string>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Rest_IndexStatesOfTheOwnTenant_AreReadable()
    {
        await using var host = await NotFoundHost.StartAsync(UserTokenTenantEnforcementMode.Enforce);

        var own = await host.SendRestAsync("GET", "/{0}/v1/Models/IndexStates", Existing, Existing);

        own.StatusCode.Should().Be(HttpStatusCode.OK, await host.DescribeAsync(own));
    }

    [Fact]
    public async Task GraphQl_DeclaredIndexesOfAnotherTenant_Are403()
    {
        await using var host = await NotFoundHost.StartAsync(UserTokenTenantEnforcementMode.Enforce);

        var response = await host.PostGraphQlAsync(Existing, Other,
            "{ constructionKit { types { items { declaredIndexes { name errorText } } } } }");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, await host.DescribeAsync(response));
    }

    // The actions that only enqueue a job: the missing tenant is found before anything is cached or sent.

    public static TheoryData<string> JobRoutes =>
    [
        "/{0}/v1/Models/ExportRtByQuery",
        "/{0}/v1/Models/ExportRtByDeepGraph",
        "/{0}/v1/Models/ImportRt?importStrategy=Upsert"
    ];

    [Theory]
    [MemberData(nameof(JobRoutes))]
    public async Task Rest_JobActionOnADeletedTenant_CachesAndEnqueuesNothing(string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        await host.SendRestAsync("POST", route, Deleted, Deleted);
        await host.SendRestAsync("POST", route, Deleted, Other);

        host.EnqueuedJobs.Should().BeEmpty();
        A.CallTo(host.DistributedCache).MustNotHaveHappened();
    }

    [Theory]
    [MemberData(nameof(JobRoutes))]
    public async Task Rest_JobActionOnAnExistingTenant_EnqueuesTheJob(string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync("POST", route, Existing, Existing);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await host.DescribeAsync(response));
        host.EnqueuedJobs.Should().Equal(Existing);
    }

    // ---- host ------------------------------------------------------------------------------------

    private sealed class ProbeQuery : ObjectGraphType
    {
        public ProbeQuery()
        {
            Name = "Query";
            Field<StringGraphType>("probe").Resolve(_ => "ok");
        }
    }

    private sealed class ControllersPart : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => nameof(ControllersPart);

        public IEnumerable<TypeInfo> Types =>
            [typeof(ModelsController).GetTypeInfo(), typeof(LargeBinariesController).GetTypeInfo()];
    }

    /// <summary>A principal labelled <c>Bearer</c> from test headers, under every scheme name the controllers name.</summary>
    private sealed class TestBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string TenantHeader = "X-Test-Tenant";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = new List<Claim>
            {
                new("client_id", "test-client"), new("sub", "user-1"),
                new(InfrastructureCommon.ClaimScope, "octo_api"),
                // The model-changing actions (ImportCk, ImportRt, ImportFromCatalog, ImportFromCatalogBatch) need it.
                new("role", CommonConstants.DataModelManagementRole)
            };
            if (Request.Headers.TryGetValue(TenantHeader, out var tenant) && tenant.Count > 0)
            {
                claims.Add(new Claim("tenant_id", tenant.ToString()));
            }

            var identity = new ClaimsIdentity(claims, "Bearer");
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class NotFoundHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly HttpClient _client;
        private readonly Dictionary<string, Exception> _schemaFailures = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _registered = new(StringComparer.OrdinalIgnoreCase) { Existing, Broken };

        private NotFoundHost(WebApplication app, NotFoundHostState state)
        {
            _app = app;
            _client = app.GetTestClient();
            state.Host = this;
        }

        public Exception? LastUnhandled { get; private set; }

        /// <summary>The tenants a job was requested for, in order.</summary>
        public List<string> EnqueuedJobs { get; } = [];

        public ISystemContext SystemContext => _app.Services.GetRequiredService<ISystemContext>();

        public IDistributedCacheService DistributedCache => _app.Services.GetRequiredService<IDistributedCacheService>();

        /// <summary>
        ///     Stands in for the bot service. It fails for a missing tenant and for <see cref="Broken" />, so a request that
        ///     gets this far is visible as a 500; the real service accepts an export job for a missing tenant, and the job
        ///     then fails.
        /// </summary>
        private Task<JobCreatedResponse> EnqueueJob(string tenantId)
        {
            EnqueuedJobs.Add(tenantId);
            return _registered.Contains(tenantId) && !string.Equals(tenantId, Broken, StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(new JobCreatedResponse("job-1"))
                : Task.FromException<JobCreatedResponse>(new InvalidCastException("job creation failed"));
        }

        /// <summary>What the response was, for the failure message of an assertion.</summary>
        public async Task<string> DescribeAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            return $"the gate maps the not-found (body: {body}, unhandled: {LastUnhandled?.GetType().Name} {LastUnhandled?.Message})";
        }

        /// <summary>The user context still resolves the tenant; the registry and the schema build no longer find it.</summary>
        public void TenantResolvesButSchemaBuildFindsItDeleted(string tenantId)
        {
            _resolvable.Add(tenantId);
            SchemaBuildFails(tenantId, TenantException.TenantDoesNotExist(tenantId));
        }

        public void SchemaBuildFails(string tenantId, Exception inner) =>
            _schemaFailures[tenantId] = OctoGraphQLException.SchemaCreationFailed(tenantId, inner);

        private readonly HashSet<string> _resolvable = new(StringComparer.OrdinalIgnoreCase);

        private sealed class NotFoundHostState
        {
            public NotFoundHost? Host { get; set; }
        }

        private Exception? TenantFailure(string tenantId)
        {
            if (string.Equals(tenantId, Broken, StringComparison.OrdinalIgnoreCase))
            {
                return new InvalidCastException("registry read failed");
            }

            return _registered.Contains(tenantId) || _resolvable.Contains(tenantId)
                ? null
                : TenantException.TenantDoesNotExist(tenantId);
        }

        public static async Task<NotFoundHost> StartAsync(
            UserTokenTenantEnforcementMode enforcement = UserTokenTenantEnforcementMode.LogOnly)
        {
            var state = new NotFoundHostState();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

            // Same two calls in the same order as Program.cs; the code default (LogOnly) lets a foreign caller through
            // to the endpoint, so the 403 below is the gate's answer to the not-found, not its tenant refusal.
            builder.Services.AddOctoTenantAuthorization(o =>
                o.UserTokenEnforcement = enforcement);
            builder.Services.AddOctoTenantAuthorization(builder.Configuration);
            builder.Services.AddOctoTenantIdRouteConstraint();

            var systemContext = A.Fake<ISystemContext>();
            A.CallTo(() => systemContext.IsTenantRegisteredAsync(A<string>._))
                .ReturnsLazily((string id) => state.Host!._registered.Contains(id));
            A.CallTo(() => systemContext.FindTenantContextAsync(A<string>._)).ReturnsLazily((string id) =>
            {
                var failure = state.Host!.TenantFailure(id);
                if (failure != null)
                {
                    throw failure;
                }

                var tenantContext = A.Fake<ITenantContext>();
                A.CallTo(() => tenantContext.TenantId).Returns(id);
                return Task.FromResult(tenantContext);
            });
            A.CallTo(() => systemContext.FindTenantRepositoryAsync(A<string>._)).ReturnsLazily((string id) =>
            {
                var failure = state.Host!.TenantFailure(id);
                if (failure != null)
                {
                    throw failure;
                }

                return Task.FromResult(A.Fake<ITenantRepository>());
            });
            builder.Services.AddSingleton(systemContext);
            var octoService = A.Fake<IOctoService>();
            A.CallTo(() => octoService.SystemContext).Returns(systemContext);
            builder.Services.AddSingleton(octoService);

            var libraryStatus = A.Fake<ICkModelLibraryStatusService>();
            A.CallTo(() => libraryStatus.GetLibraryStatusAsync(A<string>._, A<CancellationToken>._))
                .ReturnsLazily(async call =>
                {
                    // Like the real service: the tenant is resolved first.
                    await systemContext.FindTenantContextAsync(call.GetArgument<string>(0)!);
                    throw new InvalidOperationException("not reached in these tests");
                });
            // Like the real service: the upgrade guard resolves the tenant first (CheckUpgrade).
            A.CallTo(() => libraryStatus.EvaluateExplicitUpgradeBlockersAsync(A<string>._, A<CkModelId>._,
                    A<CancellationToken>._))
                .ReturnsLazily(async call =>
                {
                    await systemContext.FindTenantContextAsync(call.GetArgument<string>(0)!);
                    throw new NotSupportedException("not reached in these tests");
                });
            // Like the real service: the file import guard resolves the tenant first. ImportCk, ImportFromCatalog and
            // ImportFromCatalogBatch run the real CkImportPreCheckService (the controller builds it), which reaches the
            // tenant through this guard or FindTenantContextAsync and does not catch the not-found.
            A.CallTo(() => libraryStatus.EvaluateFileImportBlockersAsync(A<string>._,
                    A<IReadOnlyList<Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkCompiledModelRoot>>._,
                    A<CancellationToken>._))
                .ReturnsLazily(async call =>
                {
                    await systemContext.FindTenantContextAsync(call.GetArgument<string>(0)!);
                    throw new NotSupportedException("not reached in these tests");
                });
            builder.Services.AddSingleton(libraryStatus);
            builder.Services.AddSingleton<ICkIndexStateService, CkIndexStateService>();

            // ValidateCk: the real validator resolves the tenant of a readable draft outside its own catch.
            var draftValidator = A.Fake<ICkModelDraftValidator>();
            A.CallTo(() => draftValidator.ValidateAsync(A<string>._, A<Stream>._, A<string>._, A<string?>._,
                    A<CancellationToken>._))
                .ReturnsLazily(async call =>
                {
                    await systemContext.FindTenantContextAsync(call.GetArgument<string>(0)!);
                    throw new NotSupportedException("not reached in these tests");
                });
            builder.Services.AddSingleton(draftValidator);

            // CheckUpgrade: the real upgrade check swallows every failure into ErrorMessage, a missing tenant too.
            var upgradeService = A.Fake<ICkModelUpgradeService>();
            A.CallTo(() => upgradeService.CheckUpgradeNeededAsync(A<string>._, A<string>._, A<string>._,
                    A<CancellationToken>._))
                .ReturnsLazily((string _, string name, string version, CancellationToken _) =>
                    new CkModelUpgradeInfo { CkModelName = name, TargetVersion = version, ErrorMessage = "swallowed" });
            builder.Services.AddSingleton(upgradeService);

            // MigrationHistory: the real migration service answers an empty history for a tenant it cannot find.
            var migrationService = A.Fake<ICkModelMigrationService>();
            A.CallTo(() => migrationService.GetHistoryAsync(A<string>._, A<string>._, A<CancellationToken>._))
                .Returns(Task.FromResult<IReadOnlyList<CkMigrationHistoryEntry>>([]));
            builder.Services.AddSingleton(migrationService);

            // The catalog finds the requested model, so ResolveDependencies goes on to resolve the tenant.
            var catalog = A.Fake<Meshmakers.Octo.ConstructionKit.Contracts.Services.ICatalogService>();
            A.CallTo(catalog).Where(call => call.Method.Name == "GetAsync")
                .WithReturnType<Task<Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkCompiledModelRoot?>>()
                .Returns(new Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkCompiledModelRoot());
            A.CallTo(() => catalog.IsExistingAsync(A<CkModelId>._, A<object?>._)).Returns(true);
            builder.Services.AddSingleton(catalog);

            // ExportRtByQuery, ExportRtByDeepGraph, ImportRt: the bus commands that create the job.
            var exportByQuery = A.Fake<ICommandClient<ExportRtByQueryCommandRequest>>();
            A.CallTo(() => exportByQuery.GetResponse<JobCreatedResponse>(A<ExportRtByQueryCommandRequest>._))
                .ReturnsLazily(call => state.Host!.EnqueueJob(call.GetArgument<ExportRtByQueryCommandRequest>(0)!.TenantId));
            builder.Services.AddSingleton(exportByQuery);
            var exportByDeepGraph = A.Fake<ICommandClient<ExportRtByDeepGraphCommandRequest>>();
            A.CallTo(() => exportByDeepGraph.GetResponse<JobCreatedResponse>(A<ExportRtByDeepGraphCommandRequest>._))
                .ReturnsLazily(call =>
                    state.Host!.EnqueueJob(call.GetArgument<ExportRtByDeepGraphCommandRequest>(0)!.TenantId));
            builder.Services.AddSingleton(exportByDeepGraph);
            var importRt = A.Fake<ICommandClient<ImportRtCommandRequest>>();
            A.CallTo(() => importRt.GetResponse<JobCreatedResponse>(A<ImportRtCommandRequest>._))
                .ReturnsLazily(call => state.Host!.EnqueueJob(call.GetArgument<ImportRtCommandRequest>(0)!.TenantId));
            builder.Services.AddSingleton(importRt);

            // GraphQL: the real executor in front of a schema context stand-in.
            var schemaContext = A.Fake<ISchemaContext>();
            A.CallTo(() => schemaContext.GetOrCreateAsync(A<string>._)).ReturnsLazily((string id) =>
                state.Host!._schemaFailures.TryGetValue(id, out var failure)
                    ? Task.FromException<ISchema>(failure)
                    : Task.FromResult<ISchema>(new Schema { Query = new ProbeQuery() }));
            builder.Services.AddGraphQL(b => b
                .AddSystemTextJson()
                .AddUserContextBuilder<TenantUserContextBuilder>());
            builder.Services.AddSingleton<IDocumentExecuter<OctoSchema>>(sp =>
                new TenantDocumentExecutor(schemaContext, sp.GetRequiredService<IDocumentExecuter>()));

            builder.Services.AddControllers()
                .ConfigureApplicationPartManager(m =>
                {
                    m.ApplicationParts.Clear();
                    m.ApplicationParts.Add(new ControllersPart());
                });
            builder.Services.AddApiVersioning(o =>
            {
                o.AssumeDefaultVersionWhenUnspecified = true;
                o.DefaultApiVersion = new ApiVersion(1);
                o.ApiVersionReader = new UrlSegmentApiVersionReader();
            }).AddMvc();
            AddFakesForTheRest(builder.Services, typeof(ModelsController), typeof(LargeBinariesController));

            builder.Services.AddAuthentication("Bearer")
                .AddScheme<AuthenticationSchemeOptions, TestBearerHandler>("Bearer", null)
                .AddScheme<AuthenticationSchemeOptions, TestBearerHandler>(
                    InfrastructureCommon.OidcAuthenticationScheme, null);
            builder.Services.AddAuthorization(o => o.AddAssetRepositoryPolicies());
            builder.Services.AddOctoTenantRoleAuthorization();
            // ImportRtPolicy: without its handler every ImportRt call is a 403 before the action runs.
            AnyTenantRoleAuthorizationHandler.Register(builder.Services);

            var app = builder.Build();

            // What the server does with an exception that leaves the pipeline: a bare 500.
            app.Use(async (context, next) =>
            {
                try
                {
                    await next(context);
                }
                catch (Exception e) when (!context.Response.HasStarted)
                {
                    state.Host!.LastUnhandled = e;
                    context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                }
            });

            // Same order as OctoApplicationBuilderExtensions.ConfigureOcto.
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseOctoTenantAuthorization();
            app.MapControllers().RequireAuthorization();
            app.MapGraphQL<OctoSchema>("tenants/{tenantId:tenantId}/graphQl").RequireAuthorization();

            await app.StartAsync();
            return new NotFoundHost(app, state);
        }

        /// <summary>Every constructor dependency of the controllers that is not set up above gets a fake.</summary>
        private static void AddFakesForTheRest(IServiceCollection services, params Type[] controllers)
        {
            foreach (var parameter in controllers.SelectMany(c => c.GetConstructors().Single().GetParameters()))
            {
                var type = parameter.ParameterType;
                if (services.Any(d => d.ServiceType == type) || !type.IsInterface)
                {
                    continue;
                }

                services.AddSingleton(type, Create.Fake(type));
            }
        }

        public Task<HttpResponseMessage> PostGraphQlAsync(string routeTenant, string tokenTenant,
            string query = "{ probe }")
        {
            var request = Request(HttpMethod.Post, $"/tenants/{routeTenant}/graphQl", tokenTenant);
            request.Content = new StringContent($"{{\"query\":\"{query}\"}}", Encoding.UTF8, "application/json");
            return _client.SendAsync(request);
        }

        public Task<HttpResponseMessage> SendRestAsync(string method, string route, string routeTenant,
            string tokenTenant)
        {
            var request = Request(new HttpMethod(method), string.Format(route, routeTenant), tokenTenant);
            if (method == "POST")
            {
                request.Content = route[(route.LastIndexOf('/') + 1)..].Split('?')[0] switch
                {
                    "ImportCk" or "ValidateCk" or "ImportRt" => ModelFile(),
                    "ExportRtByQuery" => Json("{\"queryId\":\"65a000000000000000000001\"}"),
                    "ExportRtByDeepGraph" => Json(
                        "{\"originCkTypeId\":\"Test/Customer\",\"originRtIds\":[\"65a000000000000000000001\"]}"),
                    "ResolveDependenciesBatch" => Json("[]"),
                    "ImportFromCatalogBatch" => Json("{\"catalogName\":\"catalog\",\"modelIds\":[\"Model-1.0.0\"]}"),
                    _ => Json("{\"catalogName\":\"catalog\",\"modelId\":\"Model-1.0.0\"}")
                };
            }

            return _client.SendAsync(request);
        }

        private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

        private static MultipartFormDataContent ModelFile()
        {
            var file = new ByteArrayContent("modelId: Model-1.0.0"u8.ToArray());
            file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-yaml");
            return new MultipartFormDataContent { { file, "file", "ckModel.yaml" } };
        }

        private static HttpRequestMessage Request(HttpMethod method, string path, string tokenTenant)
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer not-a-real-token");
            request.Headers.TryAddWithoutValidation(TestBearerHandler.TenantHeader, tokenTenant);
            return request;
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
