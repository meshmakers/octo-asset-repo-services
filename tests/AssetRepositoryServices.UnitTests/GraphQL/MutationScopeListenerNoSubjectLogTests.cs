using System.Security.Claims;
using FakeItEasy;
using FluentAssertions;
using GraphQL.Execution;
using GraphQLParser.AST;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     AB#10636: the log-first line of a mutation without the full-access scope names the caller's client, never its
///     subject - for a user token and for a client-credentials token.
/// </summary>
public class MutationScopeListenerNoSubjectLogTests
{
    private const string Subject = "6600000000000000000000ff";

    private static IExecutionContext Mutation(params Claim[] claims)
    {
        var context = A.Fake<IExecutionContext>();
        A.CallTo(() => context.Operation).Returns(new GraphQLOperationDefinition(new GraphQLSelectionSet([]))
        {
            Operation = OperationType.Mutation
        });
        A.CallTo(() => context.UserContext).Returns(new GraphQlUserContext(
            new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")), A.Fake<ITenantContext>()));
        return context;
    }

    private static (MutationScopeListener Listener, CapturingLogger Logger) Create()
    {
        var logger = new CapturingLogger();
        return (new MutationScopeListener(logger, Options.Create(new GraphQlSecurityOptions())), logger);
    }

    [Fact]
    public async Task UserToken_WithoutTheScope_LogsTheClient_NeverTheSubject()
    {
        var (listener, logger) = Create();

        await listener.BeforeExecutionAsync(Mutation(new Claim("sub", Subject), new Claim("client_id", "octo-studio")));

        logger.Lines.Should().ContainSingle().Which.Should().Contain("client 'octo-studio'").And.NotContain(Subject)
            .And.NotContain("subject");
    }

    [Fact]
    public async Task ClientCredentialsToken_WithoutTheScope_LogsTheClient()
    {
        var (listener, logger) = Create();

        await listener.BeforeExecutionAsync(Mutation(new Claim("client_id", "billing-service")));

        logger.Lines.Should().ContainSingle().Which.Should().Contain("client 'billing-service'");
    }

    [Fact]
    public async Task UserTokenWithoutClientId_IsNamedNone_NeverTheSubject()
    {
        var (listener, logger) = Create();

        await listener.BeforeExecutionAsync(Mutation(new Claim("sub", Subject)));

        logger.Lines.Should().ContainSingle().Which.Should().Contain("client 'none'").And.NotContain(Subject);
    }

    private sealed class CapturingLogger : ILogger<MutationScopeListener>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }
}
