using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Runtime.Contracts;
using Xunit;
using Helpers = Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Helpers;

namespace AssetRepositoryServices.UnitTests.Security;

/// <summary>
///     The client id the session security context carries for the engine's default writer rule log lines
///     (<c>RtSecurityContext.ClientId</c>). Invariant: it is the value of the validated token's <c>client_id</c> claim and
///     nothing else — never the user's <c>sub</c>, never another claim name — and <c>null</c> (logged as <c>none</c>)
///     when the token has no single such value. It feeds only log lines; no decision reads it.
/// </summary>
public class SecurityContextClientIdTests
{
    private static ClaimsPrincipal Authenticated(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "Bearer"));

    [Fact]
    public void ClientCredentialsToken_CarriesItsClientId()
    {
        var context = Helpers.GetSecurityContext(Authenticated(("client_id", "probe-noroles"), ("scope", "octo_api")));

        context.ClientId.Should().Be("probe-noroles");
    }

    [Fact]
    public void DelegatedToken_CarriesTheActingClient_NeverTheUsersSub()
    {
        var context = Helpers.GetSecurityContext(Authenticated(("sub", "65f0c0ffee65f0c0ffee1046"),
            ("act", "pipeline-sa"), ("amr", "delegation"), ("client_id", "pipeline-sa")));

        context.SubjectId.Should().Be("65f0c0ffee65f0c0ffee1046");
        context.ClientId.Should().Be("pipeline-sa");
    }

    [Fact]
    public void UserToken_CarriesTheApplicationTheUserSignedInWith_NeverTheSub()
    {
        var context = Helpers.GetSecurityContext(Authenticated(("sub", "65f0c0ffee65f0c0ffee1046"), ("amr", "pwd"),
            ("client_id", "octo-studio")));

        context.ClientId.Should().Be("octo-studio");
    }

    [Fact]
    public void UserTokenWithoutClientId_CarriesNone()
    {
        var context = Helpers.GetSecurityContext(Authenticated(("sub", "65f0c0ffee65f0c0ffee1046"), ("amr", "pwd")));

        context.SubjectId.Should().Be("65f0c0ffee65f0c0ffee1046");
        context.ClientId.Should().BeNull("the subject is never logged as the client");
    }

    public static TheoryData<string> OtherClaimNames => new()
    {
        "azp", "clientid", "ClientId", "client-id", "Client_Id", "CLIENT_ID", "cid", "appid", ClaimTypes.Name, ClaimTypes.NameIdentifier, "sub"
    };

    [Theory]
    [MemberData(nameof(OtherClaimNames))]
    public void AnotherClaimName_IsNeverTakenAsTheClientId(string claimType)
    {
        var context = Helpers.GetSecurityContext(Authenticated((claimType, "spoofed-client"), ("scope", "octo_api")));

        context.ClientId.Should().BeNull();
    }

    [Fact]
    public void CaseVariantNextToTheRealClaim_IsIgnored()
    {
        var context = Helpers.GetSecurityContext(Authenticated(("client_id", "real-client"),
            ("Client_Id", "injected-client")));

        context.ClientId.Should().Be("real-client");
    }

    [Fact]
    public void BlankClientId_CarriesNone()
    {
        Helpers.GetSecurityContext(Authenticated(("client_id", " "))).ClientId.Should().BeNull();
    }

    [Fact]
    public void TwoDifferentClientIds_CarryNone()
    {
        var context = Helpers.GetSecurityContext(Authenticated(("client_id", "real-client"),
            ("client_id", "injected-client")));

        context.ClientId.Should().BeNull("an ambiguous token names no client");
    }

    [Fact]
    public void RepeatedSameClientId_CarriesIt()
    {
        Helpers.GetSecurityContext(Authenticated(("client_id", "svc"), ("client_id", "svc"))).ClientId.Should()
            .Be("svc");
    }

    [Fact]
    public void ClientIdOfAnAdditionalUnauthenticatedIdentity_IsIgnored()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "65f0c0ffee65f0c0ffee1046")], "Bearer"));
        principal.AddIdentity(new ClaimsIdentity([new Claim("client_id", "unvalidated-client")]));

        Helpers.GetSecurityContext(principal).ClientId.Should().BeNull();
    }

    [Fact]
    public void ClientIdOfAnAdditionalUnauthenticatedIdentity_DoesNotMakeTheRealOneAmbiguous()
    {
        var principal = Authenticated(("client_id", "real-client"));
        principal.AddIdentity(new ClaimsIdentity([new Claim("client_id", "unvalidated-client")]));

        Helpers.GetSecurityContext(principal).ClientId.Should().Be("real-client");
    }

    public static TheoryData<string> UnloggableClientIds => new()
    {
        "probe\r\nDefault writer rule (AuditOnly, not blocked): client 'admin'",
        "probe\nforged",
        "probe\u0000nul",
        "tab\tclient",
        "probe\u001b[31mred",
        "probe\u2028forged",
        "probe\u2029forged",
        "probe\u202Edesrever",
        "probe\u200Bzero-width",
        "svc' (Client, roles: TenantManagement) operation 'read",
        "svc)",
        "two words",
        "quote\"d",
        "probe\uD800lone-surrogate",
        "probe\uD83D\uDE00emoji",
        "caf\u00E9",
        "svc;drop",
        new string('a', RtLoggableCaller.MaxLength + 1)
    };

    [Theory]
    [MemberData(nameof(UnloggableClientIds))]
    public void ClientIdThatCouldForgeOrFloodALogLine_CarriesNone(string clientId)
    {
        Helpers.GetSecurityContext(Authenticated(("client_id", clientId))).ClientId.Should().BeNull();
    }

    [Theory]
    [InlineData("octo-studio")]
    [InlineData("pipeline_sa.test-1")]
    [InlineData("urn:octo:client/adapter@tenant")]
    public void ClientIdOfTheAllowedCharacters_IsCarried(string clientId)
    {
        Helpers.GetSecurityContext(Authenticated(("client_id", clientId))).ClientId.Should().Be(clientId);
    }

    [Fact]
    public void ClientIdOfTheMaximumLength_IsCarried()
    {
        var clientId = new string('a', RtLoggableCaller.MaxLength);

        Helpers.GetSecurityContext(Authenticated(("client_id", clientId))).ClientId.Should().Be(clientId);
    }

    [Fact]
    public void UnauthenticatedCaller_CarriesNone()
    {
        var anonymous = new ClaimsPrincipal(new ClaimsIdentity([new Claim("client_id", "svc")]));

        Helpers.GetSecurityContext(anonymous).ClientId.Should().BeNull();
    }
}
