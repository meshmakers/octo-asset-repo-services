using System.Text.Json;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Blueprints;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.BlueprintBackup;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Services.BlueprintBackup;

/// <summary>
///     What a caller sees of a snapshot: never a value it could not read before. Every value is judged by the CK model
///     installed at the time of the read and by the read filter of the caller; what cannot be judged is withheld.
/// </summary>
public class BlueprintSnapshotReaderTests
{
    private const string TenantId = "t";
    private const string Marker = "MARKER-4711";
    private const string Shown = "Shown Street 1";
    private const string Type = "Test/Station";
    private const string OtherType = "Test/Contract";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly IBlueprintSnapshotStore _store = A.Fake<IBlueprintSnapshotStore>();
    private readonly IDataSecurityFilterFactory _filters = A.Fake<IDataSecurityFilterFactory>();
    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly List<CkTypeAttributeGraph> _attributes =
    [
        Attribute("Street", AttributeValueTypesDto.String), Attribute("Number", AttributeValueTypesDto.Int)
    ];

    public BlueprintSnapshotReaderTests()
    {
        A.CallTo(() => _filters.CreateAsync(A<IRuntimeRepository>._, A<RtSecurityContext>._))
            .Returns((RtDataSecurityQueryFilter?)null);
    }

    private BlueprintSnapshotReader CreateReader()
    {
        var repositories = A.Fake<IRuntimeRepositoryProvider>();
        A.CallTo(() => repositories.GetRepositoryAsync(TenantId, A<CancellationToken>._)).Returns(A.Fake<IRuntimeRepository>());
        foreach (var name in new[] { Type, OtherType })
        {
            var id = new CkId<CkTypeId>(name);
            var graph = new CkTypeGraph(id, false, false, false, [], null, null, [], [],
                _attributes.ToDictionary(a => a.CkAttributeId), [], new CkGraphDirectedAssociations([]), string.Empty, false);

            CkTypeGraph? ignored;
            A.CallTo(() => _cache.TryGetRtCkType(TenantId, new RtCkId<CkTypeId>(name), out ignored))
                .Returns(true).AssignsOutAndRefParameters(graph);
        }

        return new BlueprintSnapshotReader(_store, repositories, _filters, _cache);
    }

    private static CkTypeAttributeGraph Attribute(string name, AttributeValueTypesDto valueType,
        CkAttributeAccessDto access = CkAttributeAccessDto.ReadWrite) =>
        new(new CkId<CkAttributeId>("Test/" + name), name, null, valueType, null, null, null, null, null, true, null)
        {
            Access = access
        };

    private void GivenRecord(params CkTypeAttributeGraph[] members)
    {
        var record = new CkRecordGraph(new CkId<CkRecordId>("Test/Login"), false, false, [], null, [], [],
            members.ToDictionary(m => m.CkAttributeId), "login");
        CkRecordGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkRecord(TenantId, new RtCkId<CkRecordId>("Test/Login"), out ignored))
            .Returns(true).AssignsOutAndRefParameters(record);
    }

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static BlueprintSnapshotAttribute Saved(string name, string before, string? written = null,
        bool isProtected = false, bool isOmitted = false) => new()
    {
        Name = name, HadValue = true, Before = Json(before), IsWritten = written != null,
        Written = written == null ? null : Json(written), IsProtected = isProtected, IsOmitted = isOmitted
    };

    private static BlueprintSnapshotEntity Entity(string type, string rtId, params BlueprintSnapshotAttribute[] attributes) => new()
    {
        CkTypeId = type, RtId = rtId, WellKnownName = "name-" + rtId, Action = BlueprintSnapshotAction.Changed,
        Attributes = attributes.ToList()
    };

    private Task<BlueprintSnapshotDetailsDto> ReadAsync(params BlueprintSnapshotEntity[] entities) =>
        ReadPageAsync(0, 100, entities);

    private async Task<BlueprintSnapshotDetailsDto> ReadPageAsync(int skip, int take, params BlueprintSnapshotEntity[] entities)
    {
        A.CallTo(() => _store.GetAsync(TenantId, "s1", A<CancellationToken>._)).Returns(new BlueprintSnapshot
        {
            Id = "s1", BlueprintName = "Shop", FromVersion = "1.0.0", ToVersion = "2.0.0", Mode = "Full",
            State = BlueprintSnapshotState.Completed, EntityCount = entities.Length, Entities = entities.ToList(),
            Reversibility = new BlueprintReversibility
            {
                Reasons =
                [
                    new BlueprintIrreversibleReason { Cause = BlueprintIrreversibleCause.CkMigration, Subject = "Test", Message = "m" }
                ]
            }
        });
        return (await CreateReader().GetAsync(TenantId, "s1", RtSecurityContext.ForUser("u", []), skip, take, Ct))!;
    }

    private void GivenTheCallerMayNotRead(string type) =>
        A.CallTo(() => _filters.CreateAsync(A<IRuntimeRepository>._, A<RtSecurityContext>._))
            .Returns(new RtDataSecurityQueryFilter([new RtCkId<CkTypeId>(type).SemanticVersionedFullName], [], [], null, []));

    [Fact]
    public async Task ReadableValues_AreShown_WithTheMetadata()
    {
        var snapshot = await ReadAsync(Entity(Type, "1", Saved("Street", $"\"{Shown}\"", "\"new\""), Saved("Number", "4")));

        snapshot.SnapshotId.Should().Be("s1");
        snapshot.State.Should().Be("Completed");
        snapshot.Reversibility.IsReversible.Should().BeFalse();
        snapshot.Reversibility.Reasons.Should().ContainSingle().Which.Cause.Should().Be("CkMigration");
        snapshot.IsIncomplete.Should().BeFalse();
        var entity = snapshot.Entities.Should().ContainSingle().Subject;
        entity.WellKnownName.Should().Be("name-1");
        entity.Attributes[0].Should().BeEquivalentTo(new { Name = "Street", Before = Shown, Written = "new", IsWithheld = false });
        entity.Attributes[1].Before.Should().Be("4");
    }

    [Theory]
    [InlineData("""{"secretEnvelope":"MARKER-4711","setAt":"2026-01-01T00:00:00Z"}""", false)]
    [InlineData("null", true)]
    public async Task ASecret_IsOnlyNamed(string stored, bool isOmitted)
    {
        _attributes.Add(Attribute("Password", AttributeValueTypesDto.Secret));

        var snapshot = await ReadAsync(Entity(Type, "1", Saved("Password", stored, isProtected: true, isOmitted: isOmitted)));

        AssertWithheld(snapshot, "Password").IsOmitted.Should().Be(isOmitted);
    }

    [Theory]
    [InlineData(AttributeValueTypesDto.Secret, CkAttributeAccessDto.ReadWrite)]
    [InlineData(AttributeValueTypesDto.String, CkAttributeAccessDto.Hidden)]
    public async Task AnAttributeThatBecameSecretOrHiddenLater_IsWithheld(AttributeValueTypesDto type, CkAttributeAccessDto access)
    {
        // The snapshot was taken when the attribute was an ordinary text: it is not marked as protected.
        _attributes.Add(Attribute("Token", type, access));

        AssertWithheld(await ReadAsync(Entity(Type, "1", Saved("Token", $"\"{Marker}\"", $"\"{Marker}\""))), "Token");
    }

    [Fact]
    public async Task AnAttributeTheInstalledModelDoesNotKnow_IsWithheld() =>
        AssertWithheld(await ReadAsync(Entity(Type, "1", Saved("Gone", $"\"{Marker}\""))), "Gone");

    [Theory]
    [InlineData(AttributeValueTypesDto.Secret, CkAttributeAccessDto.ReadWrite, true)]
    [InlineData(AttributeValueTypesDto.String, CkAttributeAccessDto.Hidden, true)]
    [InlineData(AttributeValueTypesDto.String, CkAttributeAccessDto.ReadWrite, false)]
    public async Task ARecordWithAProtectedMember_IsWithheld(AttributeValueTypesDto type, CkAttributeAccessDto access, bool withheld)
    {
        _attributes.Add(Attribute("Logins", AttributeValueTypesDto.RecordArray));
        GivenRecord(Attribute("Key", type, access));
        var saved = Saved("Logins", """[{"ckRecordId":"Test/Login","attributes":{"Test/Key":"MARKER-4711"}}]""");

        var snapshot = await ReadAsync(Entity(Type, "1", saved));

        if (withheld)
        {
            AssertWithheld(snapshot, "Logins");
        }
        else
        {
            snapshot.Entities[0].Attributes[0].Before.Should().Contain(Marker);
        }
    }

    [Theory]
    [InlineData("""{"ckRecordId":"Test/Unknown","attributes":{"Test/Key":"MARKER-4711"}}""")]
    [InlineData("""{"ckRecordId":"Test/Login","attributes":{"Test/Other":"MARKER-4711"}}""")]
    [InlineData("""{"ckRecordId":"","attributes":{"Test/Key":"MARKER-4711"}}""")]
    [InlineData("""{"attributes":{"Test/Key":"MARKER-4711"}}""")]
    [InlineData("\"MARKER-4711\"")]
    public async Task ARecordThatCannotBeJudged_IsWithheld(string stored)
    {
        _attributes.Add(Attribute("Login", AttributeValueTypesDto.Record));
        GivenRecord(Attribute("Key", AttributeValueTypesDto.String));

        AssertWithheld(await ReadAsync(Entity(Type, "1", Saved("Login", stored))), "Login");
    }

    [Fact]
    public async Task ARecordWhoseAttributeIsNoRecordAnyMore_IsWithheld() =>
        AssertWithheld(await ReadAsync(Entity(Type, "1",
            Saved("Street", """{"ckRecordId":"Test/Login","attributes":{"Test/Key":"MARKER-4711"}}"""))), "Street");

    [Fact]
    public async Task EntitiesOfATypeTheCallerMayNotRead_AreHidden_AndTheSnapshotSaysSo()
    {
        GivenTheCallerMayNotRead(OtherType);
        var visible = Entity(Type, "1", Saved("Street", $"\"{Shown}\""));
        visible.Associations =
        [
            new BlueprintSnapshotAssociation
                { RoleId = "Test/Link", OriginCkTypeId = Type, OriginRtId = "1", TargetCkTypeId = OtherType, TargetRtId = "2" },
            new BlueprintSnapshotAssociation
                { RoleId = "Test/Link", OriginCkTypeId = Type, OriginRtId = "1", TargetCkTypeId = Type, TargetRtId = "3" }
        ];
        var hidden = Entity(OtherType, "2", Saved("Street", $"\"{Marker}\""));
        hidden.WellKnownName = Marker;
        hidden.Associations = [new BlueprintSnapshotAssociation { RoleId = Marker, OriginCkTypeId = Type, TargetCkTypeId = Type }];

        var snapshot = await ReadAsync(visible, hidden);

        JsonSerializer.Serialize(snapshot).Should().Contain(Shown).And.NotContain(Marker);
        snapshot.IsIncomplete.Should().BeTrue();
        snapshot.HiddenEntityCount.Should().Be(1);
        snapshot.Entities[1].Should().BeEquivalentTo(new { CkTypeId = OtherType, RtId = "2", Action = "Changed", IsHidden = true });
        snapshot.Entities[0].Associations.Should().ContainSingle().Which.TargetRtId.Should().Be("3");
        snapshot.Entities[0].HiddenAssociationCount.Should().Be(1);
    }

    [Fact]
    public async Task AHiddenEntityOnAnotherPage_StillMarksTheSnapshotAsIncomplete()
    {
        GivenTheCallerMayNotRead(OtherType);

        var snapshot = await ReadPageAsync(0, 1, Entity(Type, "1"), Entity(OtherType, "2"));

        snapshot.Entities.Should().ContainSingle().Which.IsHidden.Should().BeFalse();
        snapshot.EntityCount.Should().Be(2);
        snapshot.HiddenEntityCount.Should().Be(1);
        snapshot.IsIncomplete.Should().BeTrue();
    }

    [Fact]
    public async Task ATypeTheInstalledModelDoesNotKnow_IsHidden()
    {
        var snapshot = await ReadAsync(Entity("Test/Gone", "1", Saved("Street", $"\"{Marker}\"")));

        JsonSerializer.Serialize(snapshot).Should().NotContain(Marker);
        snapshot.IsIncomplete.Should().BeTrue();
    }

    [Fact]
    public async Task Paging_ReturnsThePageInStoredOrder()
    {
        var snapshot = await ReadPageAsync(1, 1, Entity(Type, "1"), Entity(Type, "2"), Entity(Type, "3"));

        snapshot.Entities.Should().ContainSingle().Which.RtId.Should().Be("2");
        snapshot.EntityCount.Should().Be(3);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(OtherType, true)]
    [InlineData("System.StreamData/RawArchive", false)]
    public async Task AVerdict_NamesAnArchiveOnlyToACallerWhoMayReadArchives(string? denied, bool named)
    {
        GivenArchiveTypes("Archive", "RawArchive");
        if (denied != null)
        {
            GivenTheCallerMayNotRead(denied);
        }

        await AssertArchiveNamedAsync(named);
    }

    [Fact]
    public async Task AVerdict_DoesNotNameAnArchive_WhenNoArchiveTypeIsKnown()
    {
        GivenTheCallerMayNotRead(OtherType);

        await AssertArchiveNamedAsync(false);
    }

    private async Task AssertArchiveNamedAsync(bool named)
    {
        var stored = new BlueprintSnapshot
        {
            Id = "s1", BlueprintName = "Shop",
            Reversibility = new BlueprintReversibility
            {
                Reasons =
                [
                    new BlueprintIrreversibleReason
                        { Cause = BlueprintIrreversibleCause.ArchiveChange, Subject = Marker, Message = $"archive '{Marker}'" },
                    new BlueprintIrreversibleReason { Cause = BlueprintIrreversibleCause.CkMigration, Subject = "Test", Message = "m" }
                ]
            }
        };
        A.CallTo(() => _store.GetAsync(TenantId, "s1", A<CancellationToken>._)).Returns(stored);
        A.CallTo(() => _store.ListAsync(TenantId, null, A<CancellationToken>._)).Returns(new List<BlueprintSnapshot> { stored });
        var caller = RtSecurityContext.ForUser("u", []);

        var reader = CreateReader();
        var listed = (await reader.ListAsync(TenantId, null, caller, Ct)).Should().ContainSingle().Subject;
        BlueprintSnapshotDto read = (await reader.GetAsync(TenantId, "s1", caller, 0, 100, Ct))!;

        foreach (var snapshot in new[] { listed, read })
        {
            snapshot.Reversibility.Reasons.Select(r => r.Cause).Should().Equal("ArchiveChange", "CkMigration");
            snapshot.Reversibility.Reasons[1].Should().BeEquivalentTo(new { Subject = "Test", Message = "m" });
            JsonSerializer.Serialize(snapshot, snapshot.GetType()).Contains(Marker).Should().Be(named);
        }
    }

    private void GivenArchiveTypes(string baseName, params string[] derived)
    {
        var baseId = new CkId<CkTypeId>("System.StreamData/" + baseName);
        A.CallTo(() => _cache.GetCkTypes(TenantId)).Returns(derived.Select(d => new CkTypeGraph(
            new CkId<CkTypeId>("System.StreamData/" + d), false, false, false,
            [new CkGraphTypeInheritance(new CkId<CkTypeId>("System.StreamData/" + d), baseId, 0)], null, null, [], [],
            new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), [], new CkGraphDirectedAssociations([]), string.Empty,
            false)).ToList());
    }

    private static BlueprintSnapshotAttributeDto AssertWithheld(BlueprintSnapshotDetailsDto snapshot, string attribute)
    {
        JsonSerializer.Serialize(snapshot).Should().NotContain(Marker);
        var dto = snapshot.Entities[0].Attributes.Should().ContainSingle().Subject;
        dto.Should().BeEquivalentTo(new
        {
            Name = attribute, HadValue = true, IsWithheld = true, Before = (string?)null, Written = (string?)null
        });
        return dto;
    }
}
