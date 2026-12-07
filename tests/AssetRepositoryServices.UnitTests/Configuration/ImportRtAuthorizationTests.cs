using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Services.Infrastructure;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using TenantModelsController = Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers.ModelsController;

namespace AssetRepositoryServices.UnitTests.Configuration;

/// <summary>
///     Abuse case 7 (REST part): <c>Models/ImportRt</c> writes entities of any type, so in Enforce of the default writer
///     rule a role-less client, or one with an unrelated role, gets <c>403</c> with code <c>ImportRtRoleRequired</c> and
///     no job is created. A caller with <c>DataModelManagement</c> or <c>TenantManagement</c> passes (the import job then
///     applies the engine's write rules on top). AuditOnly (the default of this release) and Off let the call pass, so
///     the role check rolls out with the rule; the scope is always required. Evaluated with the production policy
///     registration.
/// </summary>
public class ImportRtAuthorizationTests
{
    private const string ErrorCode = "ImportRtRoleRequired";

    private static ClaimsPrincipal Caller(string? scope, params string[] roles)
    {
        var claims = new List<Claim> { new("tenant_id", "t"), new("sub", "s"), new("client_id", "studio-client") };
        if (scope != null)
        {
            claims.Add(new Claim(InfrastructureCommon.ClaimScope, scope));
        }

        claims.AddRange(roles.Select(r => new Claim("role", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", "name", "role"));
    }

    private sealed class ModeResolver(RtDefaultWriteMode? mode) : IDataPermissionResolver
    {
        public Task<RtDataPolicyTable> GetPolicyTableAsync(
            Meshmakers.Octo.Runtime.Contracts.Repositories.IRuntimeRepository runtimeRepository) =>
            Task.FromResult(RtDataPolicyTable.Empty);

        public void Invalidate(string tenantId)
        {
        }

        public RtDefaultWritePolicy? DefaultWritePolicy => mode == null
            ? null
            : new RtDefaultWritePolicy(mode.Value, RtDefaultWritePolicy.DefaultRoles);
    }

    private static void AddPolicies(IServiceCollection services, RtDefaultWriteMode? mode)
    {
        services.AddSingleton<IDataPermissionResolver>(new ModeResolver(mode));
        services.AddAuthorization(o => o.AddAssetRepositoryPolicies());
        services.AddOctoTenantRoleAuthorization();
        AnyTenantRoleAuthorizationHandler.Register(services);
    }

    private static async Task<bool> Allows(ClaimsPrincipal user, RtDefaultWriteMode? mode = RtDefaultWriteMode.Enforce)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        AddPolicies(services, mode);
        await using var provider = services.BuildServiceProvider();
        var result = await provider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(user, AssetRepositoryServiceConstants.ImportRtPolicy);
        return result.Succeeded;
    }

    [Fact]
    public void ImportRt_CarriesTheImportRtPolicy()
    {
        var attributes = typeof(TenantModelsController).GetMethod(nameof(TenantModelsController.ImportRt))!
            .GetCustomAttributes<AuthorizeAttribute>().ToList();

        attributes.Should().ContainSingle().Which.Policy.Should().Be(AssetRepositoryServiceConstants.ImportRtPolicy);
    }

    [Fact]
    public async Task RoleLessClient_IsRefused()
    {
        (await Allows(Caller(CommonConstants.OctoApiFullAccess))).Should().BeFalse();
    }

    [Fact]
    public async Task UnrelatedRoles_AreRefused()
    {
        var user = Caller(CommonConstants.OctoApiFullAccess, CommonConstants.UserManagementRole,
            CommonConstants.AdminPanelManagementRole, "FileViewer", "CommunicationManagement");

        (await Allows(user)).Should().BeFalse();
    }

    [Theory]
    [InlineData(CommonConstants.DataModelManagementRole)]
    [InlineData(CommonConstants.TenantManagementRole)]
    public async Task DataModelOrTenantManagement_IsAllowed(string role)
    {
        (await Allows(Caller(CommonConstants.OctoApiFullAccess, role))).Should().BeTrue();
    }

    [Theory]
    [InlineData(RtDefaultWriteMode.Enforce)]
    [InlineData(RtDefaultWriteMode.AuditOnly)]
    [InlineData(RtDefaultWriteMode.Off)]
    public async Task RoleWithoutFullAccessScope_IsRefused_InEveryMode(RtDefaultWriteMode mode)
    {
        (await Allows(Caller(CommonConstants.OctoApiReadOnly, CommonConstants.TenantManagementRole), mode))
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(RtDefaultWriteMode.AuditOnly)]
    [InlineData(RtDefaultWriteMode.Off)]
    [InlineData(null)]
    public async Task RoleLessClient_PassesUntilEnforce_UnconfiguredIsAuditOnly(RtDefaultWriteMode? mode)
    {
        (await Allows(Caller(CommonConstants.OctoApiFullAccess), mode)).Should().BeTrue();
    }

    [Fact]
    public async Task RoleLessClient_InAuditOnly_IsLoggedWithClientKindAndRoles()
    {
        // The AuditOnly survey before Enforce: every ImportRt call Enforce would refuse is one warning line with the
        // caller's client id, principal kind and roles, never the subject (a user's sub) or a token.
        var capture = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture));
        AddPolicies(services, RtDefaultWriteMode.AuditOnly);
        await using var provider = services.BuildServiceProvider();
        var user = Caller(CommonConstants.OctoApiFullAccess, "FileViewer");

        var result = await provider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(user, AssetRepositoryServiceConstants.ImportRtPolicy);

        result.Succeeded.Should().BeTrue();
        var line = capture.Warnings.Should().ContainSingle().Subject;
        line.Should().StartWith("Default writer rule (AuditOnly, not blocked)").And.Contain("client 'studio-client'")
            .And.Contain("principal kind Interactive").And.Contain("FileViewer").And.Contain("ImportRt")
            .And.Contain(CommonConstants.DataModelManagementRole).And.Contain(ErrorCode).And.NotContain("'s'");
    }

    [Fact]
    public async Task RoleLessUser_InEnforce_IsRefusedAndLogged_WithoutTheSub()
    {
        // The Enforce refusal is logged too, in the engine's words; the line names the client, never the user's sub.
        var capture = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture));
        AddPolicies(services, RtDefaultWriteMode.Enforce);
        await using var provider = services.BuildServiceProvider();
        var user = new ClaimsPrincipal(new ClaimsIdentity(new List<Claim>
        {
            new("tenant_id", "t"), new("sub", "5b1e8c2a-user-subject-0815"), new("client_id", "studio-client"),
            new(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess), new("role", "FileViewer")
        }, "Bearer", "name", "role"));

        var result = await provider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(user, AssetRepositoryServiceConstants.ImportRtPolicy);

        result.Succeeded.Should().BeFalse();
        var line = capture.Warnings.Should().ContainSingle().Subject;
        line.Should().StartWith("Default writer rule (Enforce, refused)").And.Contain("client 'studio-client'")
            .And.Contain("ImportRt").And.Contain(ErrorCode).And.NotContain("5b1e8c2a-user-subject-0815");
    }

    [Theory]
    [InlineData(null, "none")]
    [InlineData("ci-deploy", "ci-deploy")]
    [InlineData("bad\nclient", "bad_client")]
    public void LoggableClientId_IsOneLineOrNone(string? clientId, string expected)
    {
        AnyTenantRoleAuthorizationHandler.LoggableClientId(clientId).Should().Be(expected);
    }

    [Fact]
    public async Task CallerWithTheRole_InAuditOnly_IsNotLogged()
    {
        var capture = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture));
        AddPolicies(services, RtDefaultWriteMode.AuditOnly);
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IAuthorizationService>().AuthorizeAsync(
            Caller(CommonConstants.OctoApiFullAccess, CommonConstants.TenantManagementRole),
            AssetRepositoryServiceConstants.ImportRtPolicy);

        result.Succeeded.Should().BeTrue();
        capture.Warnings.Should().BeEmpty();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return _warnings.ToList();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) =>
            categoryName == typeof(AnyTenantRoleAuthorizationHandler).FullName ? new Logger(this) : NullLogger;

        public void Dispose()
        {
        }

        private static readonly ILogger NullLogger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

        private sealed class Logger(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel != LogLevel.Warning)
                {
                    return;
                }

                lock (owner._warnings)
                {
                    owner._warnings.Add(formatter(state, exception));
                }
            }
        }
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(42)]
    public async Task RoleLessClient_UndefinedMode_IsRefused_FailClosed(int undefinedMode)
    {
        // A mode outside the enum (a numeric environment variable set outside the chart) never turns the check off,
        // and the refusal is logged like an Enforce refusal.
        var capture = new CapturingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(capture));
        AddPolicies(services, (RtDefaultWriteMode)undefinedMode);
        await using var provider = services.BuildServiceProvider();

        var result = await provider.GetRequiredService<IAuthorizationService>()
            .AuthorizeAsync(Caller(CommonConstants.OctoApiFullAccess), AssetRepositoryServiceConstants.ImportRtPolicy);

        result.Succeeded.Should().BeFalse();
        capture.Warnings.Should().ContainSingle().Which.Should().StartWith("Default writer rule (Enforce, refused)");
    }

    [Fact]
    public async Task WithoutTheHandler_NothingSucceeds_FailClosed()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddAssetRepositoryPolicies());
        services.AddOctoTenantRoleAuthorization();
        await using var provider = services.BuildServiceProvider();
        var result = await provider.GetRequiredService<IAuthorizationService>().AuthorizeAsync(
            Caller(CommonConstants.OctoApiFullAccess, CommonConstants.TenantManagementRole),
            AssetRepositoryServiceConstants.ImportRtPolicy);

        result.Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task RoleAsInboundMappedRoleClaim_IsRecognised()
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(InfrastructureCommon.ClaimScope, CommonConstants.OctoApiFullAccess),
            new Claim(ClaimTypes.Role, CommonConstants.DataModelManagementRole)
        ], "Bearer", "name", "role"));

        (await Allows(user)).Should().BeTrue();
    }

    [Fact]
    public async Task RoleLessClient_Is403WithMessageAndCode_AndTheActionNeverRuns()
    {
        await using var host = await GateHost.StartAsync();

        var response = await host.PostAsync(roles: "");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        json.RootElement.GetProperty("code").GetString().Should().Be(ErrorCode);
        json.RootElement.GetProperty("message").GetString().Should().Contain(CommonConstants.DataModelManagementRole);
        host.Executions.Should().Be(0);
    }

    [Fact]
    public async Task WithTheRole_PassesAuthorization()
    {
        await using var host = await GateHost.StartAsync();

        var response = await host.PostAsync(roles: CommonConstants.TenantManagementRole);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        host.Executions.Should().Be(1);
    }

    private sealed class TestBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "TestBearer";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var claims = new List<Claim> { new("sub", "client-1"), new("scope", CommonConstants.OctoApiFullAccess) };
            claims.AddRange(Request.Headers["X-Roles"].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => new Claim("role", r)));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", "name", "role")), SchemeName)));
        }
    }

    private sealed class GateHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private HttpClient? _client;
        private int _executions;

        private GateHost(WebApplication app)
        {
            _app = app;
        }

        public int Executions => _executions;

        public static async Task<GateHost> StartAsync()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddAuthentication(TestBearerHandler.SchemeName)
                .AddScheme<AuthenticationSchemeOptions, TestBearerHandler>(TestBearerHandler.SchemeName, null);
            AddPolicies(builder.Services, RtDefaultWriteMode.Enforce);

            var app = builder.Build();
            var host = new GateHost(app);
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapPost("/probe", () =>
            {
                Interlocked.Increment(ref host._executions);
                return Results.Ok();
            }).RequireAuthorization(AssetRepositoryServiceConstants.ImportRtPolicy);

            await app.StartAsync();
            host._client = app.GetTestClient();
            return host;
        }

        public Task<HttpResponseMessage> PostAsync(string roles)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/probe");
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer not-a-real-token");
            request.Headers.TryAddWithoutValidation("X-Roles", roles);
            return _client!.SendAsync(request, TestContext.Current.CancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            _client?.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
