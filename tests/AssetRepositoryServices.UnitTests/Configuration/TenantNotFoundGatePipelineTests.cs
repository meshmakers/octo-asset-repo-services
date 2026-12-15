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
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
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

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GraphQl_ForeignTokenOnADeletedTenant_Is403()
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.PostGraphQlAsync(Deleted, Other);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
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

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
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
        { "GET", "/{0}/v1/LargeBinaries?largeBinaryId=65a000000000000000000001" }
    };

    [Theory]
    [MemberData(nameof(RestActions))]
    public async Task Rest_OwnTokenOnADeletedTenant_Is404(string method, string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync(method, route, Deleted, Deleted);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(RestActions))]
    public async Task Rest_ForeignTokenOnADeletedTenant_Is403(string method, string route)
    {
        await using var host = await NotFoundHost.StartAsync();

        var response = await host.SendRestAsync(method, route, Deleted, Other);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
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
                new(InfrastructureCommon.ClaimScope, "octo_api")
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

        public static async Task<NotFoundHost> StartAsync()
        {
            var state = new NotFoundHostState();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();

            // Same two calls in the same order as Program.cs; the code default (LogOnly) lets a foreign caller through
            // to the endpoint, so the 403 below is the gate's answer to the not-found, not its tenant refusal.
            builder.Services.AddOctoTenantAuthorization(o =>
                o.UserTokenEnforcement = UserTokenTenantEnforcementMode.LogOnly);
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
            builder.Services.AddSingleton(libraryStatus);

            // The catalog finds the requested model, so ResolveDependencies goes on to resolve the tenant.
            var catalog = A.Fake<Meshmakers.Octo.ConstructionKit.Contracts.Services.ICatalogService>();
            A.CallTo(catalog).Where(call => call.Method.Name == "GetAsync")
                .WithReturnType<Task<Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkCompiledModelRoot?>>()
                .Returns(new Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.CkCompiledModelRoot());
            builder.Services.AddSingleton(catalog);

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

        public Task<HttpResponseMessage> PostGraphQlAsync(string routeTenant, string tokenTenant)
        {
            var request = Request(HttpMethod.Post, $"/tenants/{routeTenant}/graphQl", tokenTenant);
            request.Content = new StringContent("{\"query\":\"{ probe }\"}", Encoding.UTF8, "application/json");
            return _client.SendAsync(request);
        }

        public Task<HttpResponseMessage> SendRestAsync(string method, string route, string routeTenant,
            string tokenTenant)
        {
            var request = Request(new HttpMethod(method), string.Format(route, routeTenant), tokenTenant);
            if (method == "POST")
            {
                request.Content = new StringContent(
                    route.EndsWith("Batch", StringComparison.Ordinal)
                        ? "[]"
                        : "{\"catalogName\":\"catalog\",\"modelId\":\"Model-1.0.0\"}",
                    Encoding.UTF8, "application/json");
            }

            return _client.SendAsync(request);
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
