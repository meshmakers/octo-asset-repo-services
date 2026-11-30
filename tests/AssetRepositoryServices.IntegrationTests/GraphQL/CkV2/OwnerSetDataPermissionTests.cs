using System.Security.Claims;
using FluentAssertions;
using GraphQL;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Services.Contracts.DistributionEventHub.Methods;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.GraphQL.CkV2;

/// <summary>
///     AB#9436: a record with an owner set (StringArray owner attribute, <c>SharedCaseFile</c>) through the real GraphQL
///     schema, the real method gateway (<c>CkMethodTargetAccessChecker</c> after loading the target), the real engine
///     and MongoDB. Each listed owner reads, writes and calls a method on the record; another owner-scoped caller gets
///     not found; a full-scope role sees all; an owner-scoped caller cannot create a record listing someone else nor edit
///     the owner list of its own record.
/// </summary>
[Collection(MethodDataPermissionCollection.Name)]
public class OwnerSetDataPermissionTests
{
    private const string Field = "assetRepositoryIntegrationTestSharedCaseFiles";
    private const string QueryField = "assetRepositoryIntegrationTestSharedCaseFile";
    private const string Admin = "AccessTestAdmin";
    private const string T1 = "therapist-1";
    private const string T2 = "therapist-2";
    private const string T3 = "therapist-3";

    private readonly MethodDataPermissionGraphQlTestFixture _fixture;

    public OwnerSetDataPermissionTests(MethodDataPermissionGraphQlTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
        _fixture.Dispatcher.Reset();
    }

    private ClaimsPrincipal Therapist(string sub) => User(sub, Admin, MethodDataPermissionGraphQlTestFixture.CaseOwnRole);

    private ClaimsPrincipal FrontDesk => User("front-desk", Admin, MethodDataPermissionGraphQlTestFixture.CaseAllRole);

    private ClaimsPrincipal User(string sub, params string[] roles)
    {
        var claims = new List<Claim>
        {
            new("sub", sub), new("scope", "octo_api openid"), new("tenant_id", _fixture.SystemTenantId)
        };
        claims.AddRange(roles.Select(r => new Claim("role", r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static string List(params string[] owners) => "[" + string.Join(", ", owners.Select(o => $"\"{o}\"")) + "]";

    private Task<ExecutionResult> CreateAsync(ClaimsPrincipal user, params string[] owners) =>
        _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { {{Field}} {
              create(entities: [{ name: "case-{{Guid.NewGuid():N}}", ownerUserIds: {{List(owners)}} }]) { rtId }
            } } }
            """, user: user);

    private async Task<string> CreateCaseFileAsync(params string[] owners)
    {
        var result = await CreateAsync(FrontDesk, owners);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        return JObject.Parse(json).SelectToken($"data.runtime.{Field}.create[0].rtId")!.Value<string>()!;
    }

    private async Task<IReadOnlyList<string>> VisibleIdsAsync(ClaimsPrincipal user, IEnumerable<string> candidates)
    {
        var result = await _fixture.ExecuteGraphQlAsync($$"""
            query { runtime { {{QueryField}}(rtIds: [{{string.Join(", ", candidates.Select(c => $"\"{c}\""))}}]) {
              totalCount items { rtId }
            } } }
            """, user: user);
        var json = _fixture.SerializeGraphQl(result);
        result.Errors.Should().BeNullOrEmpty(json);
        var root = JObject.Parse(json).SelectToken($"data.runtime.{QueryField}")!;
        var ids = root.SelectTokens("items[*].rtId").Select(t => t.Value<string>()!).ToList();
        root.Value<int>("totalCount").Should().Be(ids.Count, "the count follows the same filter as the items");
        return ids;
    }

    private Task<ExecutionResult> UpdateOwnersAsync(string rtId, ClaimsPrincipal user, params string[] owners) =>
        _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { {{Field}} {
              update(entities: [{ rtId: "{{rtId}}", item: { ownerUserIds: {{List(owners)}} } }]) { rtId }
            } } }
            """, user: user);

    private Task<ExecutionResult> ReviewAsync(string rtId, ClaimsPrincipal user) =>
        _fixture.ExecuteGraphQlAsync($$"""
            mutation { runtime { {{Field}} { review(rtId: "{{rtId}}") { invocationId } } } }
            """, user: user);

    // ---- Abuse cases 1, 2, 7: GraphQL query (items and count) ----

    [Fact]
    public async Task Query_EachOwnerSeesTheSharedRecord_AnotherTherapistDoesNot_TheFrontDeskSeesAll()
    {
        var shared = await CreateCaseFileAsync(T1, T2);
        var onlyT3 = await CreateCaseFileAsync(T3);
        var ids = new[] { shared, onlyT3 };

        (await VisibleIdsAsync(Therapist(T1), ids)).Should().BeEquivalentTo(shared);
        (await VisibleIdsAsync(Therapist(T2), ids)).Should().BeEquivalentTo(shared);
        (await VisibleIdsAsync(Therapist(T3), ids)).Should().BeEquivalentTo(onlyT3);
        (await VisibleIdsAsync(FrontDesk, ids)).Should().BeEquivalentTo(ids);
    }

    // ---- Abuse case 3 and 4: direct writes of the owner list ----

    [Fact]
    public async Task Create_ByATherapist_ListingAnotherOwner_IsRefused_ListingOnlyItself_Passes()
    {
        (await CreateAsync(Therapist(T1), T1, T2)).Errors.Should().NotBeNullOrEmpty();
        var own = await CreateAsync(Therapist(T1), T1);
        own.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(own));
    }

    [Fact]
    public async Task Update_ByAnOwner_EditingTheOwnerList_IsRefused_AndTheListStaysUnchanged()
    {
        var shared = await CreateCaseFileAsync(T1, T2);

        (await UpdateOwnersAsync(shared, Therapist(T1), T1, T2, T3)).Errors.Should().NotBeNullOrEmpty();
        (await UpdateOwnersAsync(shared, Therapist(T1), T1)).Errors.Should().NotBeNullOrEmpty();

        (await VisibleIdsAsync(Therapist(T2), [shared])).Should().BeEquivalentTo(shared);
        (await VisibleIdsAsync(Therapist(T3), [shared])).Should().BeEmpty();
    }

    [Fact]
    public async Task Update_ByTheFrontDesk_ChangesTheOwnerList_AndVisibilityFollows()
    {
        // The maintenance path: a full-scope writer (or a method handler with service rights) rewrites the list.
        var shared = await CreateCaseFileAsync(T1, T2);

        var result = await UpdateOwnersAsync(shared, FrontDesk, T1, T3);
        result.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(result));

        (await VisibleIdsAsync(Therapist(T2), [shared])).Should().BeEmpty();
        (await VisibleIdsAsync(Therapist(T3), [shared])).Should().BeEquivalentTo(shared);
    }

    // ---- Abuse case 6: CK method path, the gateway checks the loaded target against the owner set ----

    [Fact]
    public async Task Method_OnASharedRecord_PassesForACoOwner_AndIsNotFoundForAnotherTherapist()
    {
        var shared = await CreateCaseFileAsync(T1, T2);

        var stranger = await ReviewAsync(shared, Therapist(T3));
        stranger.Errors!.Should().ContainSingle().Subject.Code.Should().Be(CkMethodErrorCodes.MethodTargetNotFound);
        _fixture.Dispatcher.Requests.Should().BeEmpty();

        var coOwner = await ReviewAsync(shared, Therapist(T2));
        coOwner.Errors.Should().BeNullOrEmpty(_fixture.SerializeGraphQl(coOwner));
        _fixture.Dispatcher.Requests.Should().ContainSingle().Which.TargetRtId.Should().Be(shared);
    }
}
