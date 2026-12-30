using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Configuration;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Communication.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Services.Infrastructure.Authorization;
using Meshmakers.Octo.Services.Infrastructure.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

/// <summary>
///     Who reaches the blueprint snapshots, driven through the real controller, the production policies and the real tenant
///     gate in its <c>LogOnly</c> code default; only the authentication handler and the reader behind the controller are
///     stand-ins.
/// </summary>
public class BlueprintSnapshotsControllerTests
{
    private const string TenantA = "tenant-a";
    private const string TenantB = "tenant-b";
    private const string SnapshotId = "6a4300000000000000000001";
    private const string Marker = "MARKER-4711";

    private readonly IBlueprintSnapshotReader _reader = A.Fake<IBlueprintSnapshotReader>();
    private readonly LogSink _logs = new();

    public static TheoryData<string> Paths => new() { "", $"/{SnapshotId}" };

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task WithoutTheDataModelRole_Is403_AndNothingIsRead(string path)
    {
        var response = await GetAsync(TenantA, path, TenantA, CommonConstants.TenantManagementRole);

        await AssertRefusedAsync(response, "DataModelManagementRequired");
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task WithoutTheFullAccessScope_Is403_AndNothingIsRead(string path)
    {
        var response = await GetAsync(TenantA, path, TenantA, CommonConstants.DataModelManagementRole,
            scope: CommonConstants.OctoApiReadOnly);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        A.CallTo(_reader).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("", false)]
    [InlineData($"/{SnapshotId}", false)]
    [InlineData("", true)]
    [InlineData($"/{SnapshotId}", true)]
    public async Task ATokenOfAnotherTenant_Is403_AlthoughTheTenantGateOnlyLogs(string path, bool serviceToken)
    {
        var response = await GetAsync(TenantB, path, TenantA, CommonConstants.DataModelManagementRole, serviceToken);

        await AssertRefusedAsync(response, "TenantMismatch");
    }

    [Fact]
    public async Task ATokenWithoutATenant_Is403() =>
        await AssertRefusedAsync(await GetAsync(TenantB, "", null, CommonConstants.DataModelManagementRole), "TenantMismatch");

    /// <summary>
    ///     An operator of a parent tenant works on a child with a token exchanged into the child: its <c>tenant_id</c> is
    ///     the child, whatever tenant the user came from.
    /// </summary>
    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AnOperatorWithATokenExchangedIntoTheChildTenant_GetsIn(string path)
    {
        GivenASnapshot(TenantB);

        var response = await GetAsync(TenantB, path, "Tenant-B", CommonConstants.DataModelManagementRole, homeTenant: TenantA);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await BodyAsync(response)).Should().Contain(SnapshotId);
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
    }

    [Theory]
    [InlineData(SnapshotId)]
    [InlineData("not-an-id")]
    public async Task ASnapshotTheTenantDoesNotHave_Is404(string id)
    {
        A.CallTo(() => _reader.GetAsync(TenantA, A<string>._, A<RtSecurityContext>._, A<int>._, A<int>._, A<CancellationToken>._))
            .Returns((BlueprintSnapshotDetailsDto?)null);

        var response = await GetAsync(TenantA, "/" + id, TenantA, CommonConstants.DataModelManagementRole);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("?skip=-1")]
    [InlineData("?take=0")]
    [InlineData("?take=1001")]
    public async Task AnInvalidPage_Is400(string query)
    {
        var response = await GetAsync(TenantA, $"/{SnapshotId}{query}", TenantA, CommonConstants.DataModelManagementRole);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        A.CallTo(_reader).MustNotHaveHappened();
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task AFailure_ShowsNoSavedContent_NeitherInTheAnswerNorInTheLog(string path)
    {
        var failure = new InvalidOperationException($"cannot convert '{Marker}'", new JsonException(Marker));
        A.CallTo(() => _reader.ListAsync(A<string>._, A<string?>._, A<RtSecurityContext>._, A<CancellationToken>._)).Throws(failure);
        A.CallTo(() => _reader.GetAsync(A<string>._, A<string>._, A<RtSecurityContext>._, A<int>._, A<int>._, A<CancellationToken>._))
            .Throws(failure);

        var response = await GetAsync(TenantA, path, TenantA, CommonConstants.DataModelManagementRole);

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await BodyAsync(response)).Should().NotContain(Marker);
        _logs.Lines.Should().Contain(l => l.Contains(nameof(InvalidOperationException)), "the failure is logged");
        _logs.Lines.Should().NotContain(l => l.Contains(Marker));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task ASnapshotCannotBeWrittenOrDeleted(string method)
    {
        var response = await SendAsync(new HttpMethod(method), TenantA, $"/{SnapshotId}", TenantA,
            CommonConstants.DataModelManagementRole);

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        A.CallTo(_reader).MustNotHaveHappened();
    }

    private void GivenASnapshot(string tenantId)
    {
        A.CallTo(() => _reader.ListAsync(tenantId, null, A<RtSecurityContext>._, A<CancellationToken>._))
            .Returns(new List<BlueprintSnapshotDto> { new() { SnapshotId = SnapshotId } });
        A.CallTo(() => _reader.GetAsync(tenantId, SnapshotId, A<RtSecurityContext>._, 0, 100, A<CancellationToken>._))
            .Returns(new BlueprintSnapshotDetailsDto { SnapshotId = SnapshotId });
    }

    private async Task AssertRefusedAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var json = JsonDocument.Parse(await BodyAsync(response));
        json.RootElement.GetProperty("code").GetString().Should().Be(code);
        A.CallTo(_reader).MustNotHaveHappened();
    }

    private static Task<string> BodyAsync(HttpResponseMessage response) =>
        response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

    private Task<HttpResponseMessage> GetAsync(string routeTenant, string path, string? tokenTenant, string role,
        bool serviceToken = false, string scope = CommonConstants.OctoApiFullAccess, string? homeTenant = null) =>
        SendAsync(HttpMethod.Get, routeTenant, path, tokenTenant, role, serviceToken, scope, homeTenant);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string routeTenant, string path, string? tokenTenant,
        string role, bool serviceToken = false, string scope = CommonConstants.OctoApiFullAccess, string? homeTenant = null)
    {
        var claims = new List<Claim> { new("client_id", "octo-cli"), new("scope", scope), new("role", role) };
        if (!serviceToken)
        {
            claims.Add(new Claim("sub", "user-1"));
        }

        if (tokenTenant != null)
        {
            claims.Add(new Claim("tenant_id", tokenTenant));
        }

        if (homeTenant != null)
        {
            claims.Add(new Claim("home_tenant_id", homeTenant));
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(_logs);
        builder.Services.AddSingleton(_reader);
        builder.Services.AddSingleton(new Caller(claims));
        // The tenant gate only logs, for user and service tokens: what refuses a foreign token here is the endpoint itself.
        builder.Services.AddOctoTenantAuthorization(o =>
        {
            o.UserTokenEnforcement = UserTokenTenantEnforcementMode.LogOnly;
            o.ServiceTokenEnforcement = ServiceTokenTenantEnforcementMode.LogOnly;
        });
        builder.Services.AddOctoTenantIdRouteConstraint();
        builder.Services.AddApiVersioning().AddMvc();
        builder.Services.AddControllers().ConfigureApplicationPartManager(m =>
        {
            m.ApplicationParts.Clear();
            m.ApplicationParts.Add(new ControllerPart());
        });
        builder.Services.AddAuthentication("Bearer").AddScheme<AuthenticationSchemeOptions, CallerHandler>("Bearer", null);
        builder.Services.AddAuthorization(o => o.AddAssetRepositoryPolicies());
        builder.Services.AddOctoTenantRoleAuthorization();

        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseOctoTenantAuthorization();
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var client = app.GetTestClient();
        var request = new HttpRequestMessage(method, $"/{routeTenant}/v1/blueprints/snapshots{path}");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer not-a-real-token");
        // Reads the whole body, so the answer outlives the host.
        return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, TestContext.Current.CancellationToken);
    }

    private sealed record Caller(IReadOnlyList<Claim> Claims);

    private sealed class CallerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        Caller caller) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(caller.Claims, "Bearer", "name", "role")), "Bearer")));
    }

    private sealed class ControllerPart : ApplicationPart, IApplicationPartTypeProvider
    {
        public override string Name => nameof(ControllerPart);
        public IEnumerable<TypeInfo> Types => [typeof(BlueprintSnapshotsController).GetTypeInfo()];
    }

    private sealed class LogSink : ILoggerProvider, ILogger
    {
        private readonly List<string> _lines = [];

        public IReadOnlyList<string> Lines
        {
            get
            {
                lock (_lines)
                {
                    return _lines.ToList();
                }
            }
        }

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add($"{formatter(state, exception)} {exception}");
            }
        }

        public void Dispose()
        {
        }
    }
}
