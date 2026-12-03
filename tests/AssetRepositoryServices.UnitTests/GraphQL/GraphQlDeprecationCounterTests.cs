using System.Diagnostics.Metrics;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using GraphQL;
using GraphQL.SystemTextJson;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Observability;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL;

/// <summary>
///     <c>octo.graphql.deprecated.calls</c> on a small schema with the same registration the asset repository
///     uses (<see cref="DeprecatedFieldSchemaVisitor" /> + <see cref="DeprecatedFieldUsageListener" />): labels, one
///     increment per executed selection, outcome, and what never counts or never becomes a label value.
/// </summary>
public sealed class GraphQlDeprecationCounterTests : IDisposable
{
    private const string TenantId = "meshtest-tenant-deprecation";
    private const string UserName = "alice@example.com";
    private const string Subject = "sub-5f1c2a9e";
    private const string ArgumentValue = "argument-value-deprecation";

    private readonly ServiceProvider _provider;
    private readonly MeterListener _listener = new();
    private readonly List<Dictionary<string, object?>> _measurements = [];

    public GraphQlDeprecationCounterTests()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton<GraphQlDeprecationMetrics>();
        services.AddSingleton<DeprecatedFieldUsageTracker>();
        services.AddTransient<ProbeItem>();
        services.AddGraphQL(b => b
            .AddSchema<ProbeSchema>()
            .AddSystemTextJson()
            .AddDocumentListener<DeprecatedFieldUsageListener>()
            .AddSchemaVisitor<DeprecatedFieldSchemaVisitor>());
        _provider = services.BuildServiceProvider();

        // Only this provider's instrument: other test classes run in parallel with their own factories.
        var meterFactory = _provider.GetRequiredService<IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (ReferenceEquals(instrument.Meter.Scope, meterFactory) &&
                instrument.Name == GraphQlDeprecationMetrics.CallsName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            value.Should().Be(1);
            lock (_measurements)
            {
                _measurements.Add(tags.ToArray().ToDictionary(t => t.Key, t => t.Value));
            }
        });
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _provider.Dispose();
    }

    [Fact]
    public async Task DeprecatedQueryField_CountsOnce_WithLabels()
    {
        var result = await ExecuteAsync("{ oldName }", Client("octo-studio"));

        result.Errors.Should().BeNullOrEmpty();
        _measurements.Should().ContainSingle().Which.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["field"] = "ProbeQuery.oldName",
            ["operation_type"] = "query",
            ["client_id"] = "octo-studio",
            ["outcome"] = "ok"
        });
    }

    [Fact]
    public async Task DeprecatedMutation_CountsOnce_WithLabels()
    {
        var result = await ExecuteAsync("mutation { oldMutate(input: \"x\") }", Client("octo-cli"));

        result.Errors.Should().BeNullOrEmpty();
        _measurements.Should().ContainSingle().Which.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["field"] = "ProbeMutation.oldMutate",
            ["operation_type"] = "mutation",
            ["client_id"] = "octo-cli",
            ["outcome"] = "ok"
        });
    }

    [Fact]
    public async Task DeprecatedField_ThatFails_CountsWithOutcomeError()
    {
        var result = await ExecuteAsync("{ name oldFailing }", Client("octo-studio"));

        result.Errors.Should().NotBeNullOrEmpty();
        _measurements.Should().ContainSingle().Which["outcome"].Should().Be("error");
        _measurements[0]["field"].Should().Be("ProbeQuery.oldFailing");
    }

    [Fact]
    public async Task ErrorOfAnotherField_DoesNotMakeTheDeprecatedFieldAnError()
    {
        // 'failing' is not deprecated; its error must not mark 'oldName', and a prefix-alike name must not match.
        var result = await ExecuteAsync("{ oldName oldNameFailing: failing }", Client("octo-studio"));

        result.Errors.Should().NotBeNullOrEmpty();
        _measurements.Should().ContainSingle().Which["outcome"].Should().Be("ok");
    }

    [Fact]
    public async Task AliasedSelections_CountOncePerSelection()
    {
        await ExecuteAsync("{ a: oldName b: oldName }", Client("octo-studio"));

        _measurements.Should().HaveCount(2)
            .And.OnlyContain(m => (string?)m["field"] == "ProbeQuery.oldName");
    }

    [Fact]
    public async Task RepeatedSelection_IsOneExecution_AndCountsOnce()
    {
        await ExecuteAsync("{ oldName oldName ...F } fragment F on ProbeQuery { oldName }", Client("octo-studio"));

        _measurements.Should().ContainSingle();
    }

    [Fact]
    public async Task DeprecatedFieldInAList_CountsOncePerSelection_NotPerItem()
    {
        var result = await ExecuteAsync("{ items { value legacy } }", Client("octo-studio"));

        result.Errors.Should().BeNullOrEmpty();
        // the field without its own resolver still reads the source property behind the wrapper
        var items = JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement
            .GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("legacy").GetString()).ToList();
        items.Should().Equal("l", "l");
        _measurements.Should().ContainSingle().Which["field"].Should().Be("ProbeItem.legacy");
    }

    [Fact]
    public async Task ErrorInOneListItem_MarksTheSelectionError()
    {
        var result = await ExecuteAsync("{ items { oldFailingItem } }", Client("octo-studio"));

        result.Errors.Should().NotBeNullOrEmpty();
        _measurements.Should().ContainSingle().Which["outcome"].Should().Be("error");
    }

    [Fact]
    public async Task NotDeprecatedFields_AreNeverCounted()
    {
        var result = await ExecuteAsync("{ name items { value } } ", Client("octo-studio"));
        var mutation = await ExecuteAsync("mutation { newMutate(input: \"x\") }", Client("octo-studio"));

        result.Errors.Should().BeNullOrEmpty();
        mutation.Errors.Should().BeNullOrEmpty();
        _measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task Introspection_WithIncludeDeprecated_IsNeverCounted()
    {
        var result = await ExecuteAsync("""
            {
              __schema { types { name fields(includeDeprecated: true) { name isDeprecated deprecationReason } } }
              __type(name: "ProbeQuery") { fields(includeDeprecated: true) { name isDeprecated } }
            }
            """, Client("octo-studio"));

        result.Errors.Should().BeNullOrEmpty();
        result.Data.Should().NotBeNull();
        _measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task ValidationFailure_IsNotCounted()
    {
        var unknownField = await ExecuteAsync("{ oldName doesNotExist }", Client("octo-studio"));
        var badVariables = await ExecuteAsync("mutation($v: String!) { oldMutate(input: $v) }", Client("octo-studio"));

        unknownField.Errors.Should().NotBeNullOrEmpty();
        badVariables.Errors.Should().NotBeNullOrEmpty();
        _measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task SkippedSelection_IsNotExecuted_AndNotCounted()
    {
        await ExecuteAsync("{ name oldName @skip(if: true) }", Client("octo-studio"));

        _measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task ClientId_FollowsTheRestRules()
    {
        await ExecuteAsync("{ oldName }", null);
        await ExecuteAsync("{ oldName }", Client("octo-pipeline-sa-65f1c2a9e4b0d3a1c8e7f210"));
        await ExecuteAsync("{ oldName }", Client(new string('c', 201)));

        _measurements.Select(m => m["client_id"]).Should()
            .BeEquivalentTo(["anonymous", "octo-pipeline-sa", "other"]);
    }

    [Fact]
    public async Task Counter_NeverCarriesTenantUserSubjectOrArgument()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("client_id", "octo-studio"),
            new Claim("tenant_id", TenantId),
            new Claim("sub", Subject),
            new Claim("name", UserName),
            new Claim("preferred_username", UserName)
        ], "Bearer"));

        await ExecuteAsync($$"""mutation { oldMutate(input: "{{ArgumentValue}}") }""", principal);
        await ExecuteAsync($$"""query Op($v: String) { aliasWith{{Subject.Replace("-", "")}}: oldName  echo: oldEcho(value: $v) }""",
            principal, new Inputs(new Dictionary<string, object?> { ["v"] = ArgumentValue }));

        _measurements.Should().HaveCount(3);
        var values = _measurements.SelectMany(m => m.Values).Select(v => v?.ToString() ?? "").ToList();
        values.Should().NotContain(v => v.Contains(TenantId) || v.Contains(UserName) || v.Contains(Subject) ||
                                        v.Contains(Subject.Replace("-", "")) || v.Contains(ArgumentValue));
        _measurements.Select(m => m.Keys.OrderBy(k => k)).Should()
            .AllSatisfy(k => k.Should().Equal("client_id", "field", "operation_type", "outcome"));
    }

    [Fact]
    public void FieldLabel_IsCappedPerProcess()
    {
        var metrics = new GraphQlDeprecationMetrics(_provider.GetRequiredService<IMeterFactory>());
        for (var i = 0; i < GraphQlDeprecationMetrics.MaxFields; i++)
        {
            metrics.FieldLabel("T.f" + i).Should().Be("T.f" + i);
        }

        metrics.FieldLabel("T.oneTooMany").Should().Be("other");
        metrics.FieldLabel("T.f3").Should().Be("T.f3");
    }

    private static ClaimsPrincipal Client(string clientId) =>
        new(new ClaimsIdentity([new Claim("client_id", clientId)], "Bearer"));

    private Task<ExecutionResult> ExecuteAsync(string query, ClaimsPrincipal? user, Inputs? variables = null) =>
        _provider.GetRequiredService<IDocumentExecuter<ProbeSchema>>().ExecuteAsync(options =>
        {
            options.Query = query;
            options.Variables = variables;
            options.User = user;
            options.RequestServices = _provider;
        });

    private sealed class ProbeSchema : Schema
    {
        public ProbeSchema(IServiceProvider provider) : base(provider)
        {
            Query = new ProbeQuery();
            Mutation = new ProbeMutation();
        }
    }

    private sealed class ProbeQuery : ObjectGraphType
    {
        public ProbeQuery()
        {
            Name = "ProbeQuery";
            Field<StringGraphType>("name").Resolve(_ => "n");
            Field<StringGraphType>("oldName").Resolve(_ => "o").DeprecationReason("Use name.");
            Field<StringGraphType>("failing").Resolve(_ => throw new ExecutionError("not deprecated, fails"));
            Field<StringGraphType>("oldFailing").Resolve(_ => throw new ExecutionError("deprecated, fails"))
                .DeprecationReason("Gone soon.");
            Field<StringGraphType>("oldEcho").Argument<StringGraphType>("value")
                .Resolve(ctx => ctx.GetArgument<string>("value")).DeprecationReason("Echo elsewhere.");
            Field<ListGraphType<ProbeItem>>("items").Resolve(_ => new[] { new ItemSource(0), new ItemSource(1) });
        }
    }

    private sealed class ProbeItem : ObjectGraphType<ItemSource>
    {
        public ProbeItem()
        {
            Name = "ProbeItem";
            Field<StringGraphType>("value").Resolve(_ => "v");
            // no own resolver: the default name resolver reads ItemSource.Legacy
            Field<StringGraphType>("legacy").DeprecationReason("Use value.");
            Field<StringGraphType>("oldFailingItem")
                .Resolve(ctx => ctx.Source.Index == 1 ? throw new ExecutionError("item fails") : "ok")
                .DeprecationReason("Gone soon.");
        }
    }

    private sealed class ItemSource(int index)
    {
        public int Index { get; } = index;

        public string Legacy { get; } = "l";
    }

    private sealed class ProbeMutation : ObjectGraphType
    {
        public ProbeMutation()
        {
            Name = "ProbeMutation";
            Field<StringGraphType>("newMutate").Argument<StringGraphType>("input").Resolve(_ => "n");
            Field<StringGraphType>("oldMutate").Argument<StringGraphType>("input").Resolve(_ => "o")
                .DeprecationReason("Use the method Archive.Activate.");
        }
    }
}
