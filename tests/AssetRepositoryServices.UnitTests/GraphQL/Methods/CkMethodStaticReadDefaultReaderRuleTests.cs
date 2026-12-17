using FakeItEasy;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Methods;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Xunit;

namespace AssetRepositoryServices.UnitTests.GraphQL.Methods;

/// <summary>
///     AB#11227: the data check of a static method judged the declaring type with the engine's type check, which reads
///     the data policies only. A static read method now also asks the caller's read filter, so the default reader rule
///     applies in Enforce: a caller without a role of the type's reader set (role-less or an unrelated role) does not see
///     the type, a reader does. The fake factory answers like the engine's in Enforce; the factory is tested in the
///     engine.
/// </summary>
public class CkMethodStaticReadDefaultReaderRuleTests
{
    private const string ReaderRole = "TenantReader";
    private static readonly RtCkId<CkTypeId> CkTypeId = new("TestModel/Order");

    private readonly ITenantRepository _repository = A.Fake<ITenantRepository>();
    private readonly IRtDataPermissionEvaluator _evaluator = A.Fake<IRtDataPermissionEvaluator>();
    private readonly EnforcingReadFilterFactory _filterFactory = new();

    public CkMethodStaticReadDefaultReaderRuleTests()
    {
        // No data policy: the engine's type check lets every caller through.
        A.CallTo(() => _evaluator.EvaluateTypeAsync(A<IRuntimeRepository>._, A<RtSecurityContext>._,
                A<RtCkId<CkTypeId>>._, A<RtDataAction>._, A<bool>._, A<CancellationToken>._))
            .Returns(new RtDataPermissionVerdict(RtDataPermissionDecision.Allowed, RtDataPermissionReason.Open));
    }

    public static TheoryData<string[], CkMethodTargetAccessOutcome> Callers => new()
    {
        { Array.Empty<string>(), CkMethodTargetAccessOutcome.NotVisible },
        { new[] { "FilesRead" }, CkMethodTargetAccessOutcome.NotVisible },
        { new[] { ReaderRole }, CkMethodTargetAccessOutcome.Allowed }
    };

    private Task<CkMethodTargetAccess> CheckAsync(CkMethodDataAccessDto dataAccess, params string[] roles) =>
        CkMethodTargetAccessChecker.ForStatic(_repository, RtSecurityContext.ForUser("static-caller", roles),
            _evaluator, _filterFactory, CkTypeId)(dataAccess, CancellationToken.None);

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task StaticReadMethod_FollowsTheDefaultReaderRule(string[] roles,
        CkMethodTargetAccessOutcome expected)
    {
        var access = await CheckAsync(CkMethodDataAccessDto.Read, roles);

        Assert.Equal(expected, access.Outcome);
        var judged = Assert.Single(_filterFactory.Contexts);
        Assert.Equal("static-caller", judged.SubjectId);
        Assert.False(judged.IsSystem);
    }

    [Fact]
    public async Task StaticWriteMethod_IsNotJudgedByTheReadFilter()
    {
        var access = await CheckAsync(CkMethodDataAccessDto.Write);

        Assert.Equal(CkMethodTargetAccessOutcome.Allowed, access.Outcome);
        Assert.Empty(_filterFactory.Contexts);
    }

    [Fact]
    public async Task AuditOnlyFilter_LetsTheRoleLessCallerThrough()
    {
        _filterFactory.AuditOnly = true;

        var access = await CheckAsync(CkMethodDataAccessDto.Read);

        Assert.Equal(CkMethodTargetAccessOutcome.Allowed, access.Outcome);
    }

    [Fact]
    public async Task APolicyRefusal_StillRefuses_ForAReader()
    {
        A.CallTo(() => _evaluator.EvaluateTypeAsync(A<IRuntimeRepository>._, A<RtSecurityContext>._,
                A<RtCkId<CkTypeId>>._, A<RtDataAction>._, A<bool>._, A<CancellationToken>._))
            .Returns(new RtDataPermissionVerdict(RtDataPermissionDecision.NotVisible, RtDataPermissionReason.NoGrant));

        var access = await CheckAsync(CkMethodDataAccessDto.Read, ReaderRole);

        Assert.Equal(CkMethodTargetAccessOutcome.NotVisible, access.Outcome);
    }

    private sealed class EnforcingReadFilterFactory : IDataSecurityFilterFactory
    {
        public List<RtSecurityContext> Contexts { get; } = [];

        public bool AuditOnly { get; set; }

        public Task<RtDataSecurityQueryFilter?> CreateAsync(IRuntimeRepository runtimeRepository,
            RtSecurityContext securityContext)
        {
            Contexts.Add(securityContext);
            if (securityContext.Roles.Contains(ReaderRole))
            {
                return Task.FromResult<RtDataSecurityQueryFilter?>(null);
            }

            var filter = AuditOnly
                ? new RtDataSecurityQueryFilter([], [], [], securityContext.SubjectId, [],
                    DefaultReadAudit: new RtDefaultReadScope(true, new HashSet<string>(), new HashSet<string>(),
                        new HashSet<string>()))
                : new RtDataSecurityQueryFilter([], [], [], securityContext.SubjectId, [], DefaultDeny: true);
            return Task.FromResult<RtDataSecurityQueryFilter?>(filter);
        }
    }
}
