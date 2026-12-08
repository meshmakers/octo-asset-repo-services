using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.UpgradeGuard;
using Xunit;

namespace AssetRepositoryServices.UnitTests.TenantApi;

/// <summary>
///     The caller of the forced-breaking-update and service-managed-refusal lines: the token kind and the client id,
///     never the subject or the user's name.
/// </summary>
public class CallerDescriptionTests
{
    private const string Subject = "6600000000000000000000ff";

    private static ClaimsPrincipal Token(params Claim[] claims) => new(new ClaimsIdentity(claims, "Bearer"));

    [Fact]
    public void UserToken_IsNamedByItsClient_NeverByTheSubjectOrName()
    {
        var text = CallerDescription.From(Token(new Claim("sub", Subject), new Claim("name", "Ada Admin"),
            new Claim("client_id", "octo-studio")));

        text.Should().Be("user token of client 'octo-studio'");
        text.Should().NotContain(Subject).And.NotContain("Ada Admin");
    }

    [Fact]
    public void TokenWithoutSubject_IsAServiceTokenOfItsClient()
    {
        CallerDescription.From(Token(new Claim("client_id", "billing-service")))
            .Should().Be("service token of client 'billing-service'");
    }

    [Fact]
    public void NameIdentifierWithoutSub_StillCountsAsAUser_AndIsNotLogged()
    {
        var text = CallerDescription.From(Token(new Claim(ClaimTypes.NameIdentifier, Subject),
            new Claim("client_id", "octo-cli")));

        text.Should().Be("user token of client 'octo-cli'");
        text.Should().NotContain(Subject);
    }

    [Fact]
    public void UserTokenWithoutClientId_IsNamedNone_NeverTheSubject()
    {
        var text = CallerDescription.From(Token(new Claim("sub", Subject)));

        text.Should().Be("user token of client 'none'");
        text.Should().NotContain(Subject);
    }

    [Fact]
    public void UnloggableClientId_IsNamedNone()
    {
        CallerDescription.From(Token(new Claim("client_id", "evil' by admin\nforged")))
            .Should().Be("service token of client 'none'");
    }
}
