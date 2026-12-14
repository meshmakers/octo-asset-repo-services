using System.IO.Compression;
using System.Text;
using FakeItEasy;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AssetRepositoryServices.UnitTests.Services.CkModelValidation;

/// <summary>
///     AB#8492: the pure parts of <see cref="CkModelDraftValidator" />: element path and draft-relative file of a message,
///     finding the source folder in a zip and the safe extraction (no path outside the folder).
/// </summary>
public class CkModelDraftValidatorTests
{
    [Fact]
    public void ElementPath_IsTheContainerAndTheMember()
    {
        CkModelDraftValidator.ElementPath(new Dictionary<string, string>
                { ["ckTypeId"] = "Demo/Pump-1", ["ckAttributeId"] = "Demo/FlowRate-1" })
            .Should().Be("Demo/Pump-1.Demo/FlowRate-1");
        CkModelDraftValidator.ElementPath(new Dictionary<string, string> { ["modelId"] = "Basic-[2.0,3.0)" })
            .Should().Be("Basic-[2.0,3.0)");
        CkModelDraftValidator.ElementPath(new Dictionary<string, string> { ["attributeName"] = "FlowRate" })
            .Should().Be("FlowRate");
        CkModelDraftValidator.ElementPath(new Dictionary<string, string> { ["reason"] = "x" }).Should().BeNull();
    }

    [Fact]
    public void RefusalNumbers_AreTheEngineCatalogNumbers()
    {
        // CkModelDraftUnreadable and CkModelDependencyNotResolvable of the engine's MessageCodes.json - a tool
        // branches on these numbers, so they never change and never fall back to a work item id.
        CkModelDraftValidator.UnreadableDraftNumber.Should().Be(147);
        CkModelDraftValidator.DependencyNotResolvableNumber.Should().Be(146);
        CkModelDraftValidator.DetailParameter.Should().Be("detail");
    }

    [Fact]
    public void RelativeFile_NeverReturnsAServerPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "octo-ck-validate-x");
        CkModelDraftValidator.RelativeFile(Path.Combine(root, "types", "pump.yaml"), root).Should().Be("types/pump.yaml");
        CkModelDraftValidator.RelativeFile("/elsewhere/secret/ck.yaml", root).Should().Be("ck.yaml");
        CkModelDraftValidator.RelativeFile("/srv/x/model.json", null).Should().Be("model.json");
        CkModelDraftValidator.RelativeFile("-", root).Should().BeNull();
        CkModelDraftValidator.RelativeFile(null, root).Should().BeNull();
    }

    [Fact]
    public void RelativeFile_TheDraftFolderItself_IsNoFile_AndNeverTheTempFolderName()
    {
        // Message 1 (unknown dependency of a source draft) names the draft folder itself as its location.
        var root = Path.Combine(Path.GetTempPath(), "octo-ck-validate-x");
        CkModelDraftValidator.RelativeFile(root, root).Should().BeNull();
        CkModelDraftValidator.RelativeFile(root + Path.DirectorySeparatorChar, root).Should().BeNull();
    }

    [Fact]
    public void RelativeFile_TheDraftFolderUnderAnotherSpelling_IsStillRelative()
    {
        // macOS: the temp folder is /var/... but a resolved path reads /private/var/...
        var root = Path.Combine(Path.GetTempPath(), "octo-ck-validate-x");
        var aliased = "/private" + root.Replace('\\', '/');
        CkModelDraftValidator.RelativeFile(aliased, root).Should().BeNull();
        CkModelDraftValidator.RelativeFile(aliased + "/types/pump.yaml", root).Should().Be("types/pump.yaml");
    }

    [Fact]
    public void StripRoot_RemovesTheTempFolderUnderAnotherSpelling()
    {
        var root = Path.Combine(Path.GetTempPath(), "octo-ck-validate-x");
        var aliased = "/private" + root.Replace('\\', '/');

        var text = CkModelDraftValidator.StripRoot($"Cannot read '{aliased}/types/pump.yaml' in {aliased}", root);

        text.Should().NotContain("octo-ck-validate-").And.NotContain("/private");
        text.Should().Contain("types/pump.yaml");
    }

    [Fact]
    public void AModelValidationException_AfterUnknownCkModel_IsADependencyResolutionFailure()
    {
        var withMessage1 = new OperationResult();
        withMessage1.AddMessage(new OperationMessage(MessageLevel.FatalError, null,
            CkModelDraftValidator.UnknownCkModelNumber, "'X-[1.0,2.0)' is not a known construction kit model."));

        CkModelDraftValidator.IsDependencyResolutionFailure(new ModelValidationException("unknown"), withMessage1)
            .Should().BeTrue();
        CkModelDraftValidator.IsDependencyResolutionFailure(new ModelValidationException("other"), new OperationResult())
            .Should().BeFalse();
        CkModelDraftValidator.IsDependencyResolutionFailure(new InvalidOperationException("yaml"), withMessage1)
            .Should().BeFalse();
    }

    [Fact]
    public void ToDto_KeepsNumberLevelAndParameters()
    {
        var dto = CkModelDraftValidator.ToDto(new OperationMessage(MessageLevel.Error, null, 91, "text",
            new Dictionary<string, string> { ["modelId"] = "Demo-1.0.0" }), null);

        dto.MessageNumber.Should().Be(91);
        dto.Level.Should().Be("Error");
        dto.ElementPath.Should().Be("Demo-1.0.0");
        dto.Parameters.Should().ContainKey("modelId");
    }

    [Fact]
    public void ToDto_Message110_LeaksNoServerPathInParameters()
    {
        var root = Path.Combine(Path.GetTempPath(), "octo-ck-validate-x");
        var file = Path.Combine(root, "pumps.yaml");
        var message = new OperationMessage(MessageLevel.Warning, file, 110,
            $"File '{file}' declares 'types', which is only read from files in the 'types/' folder.",
            new Dictionary<string, string>
            {
                ["file"] = file, ["key"] = "types", ["expectedFolder"] = "types", ["note"] = $"see {file}"
            });

        var dto = CkModelDraftValidator.ToDto(message, root);

        dto.MessageNumber.Should().Be(110);
        dto.File.Should().Be("pumps.yaml");
        dto.Parameters["file"].Should().Be("pumps.yaml");
        dto.Parameters["key"].Should().Be("types");
        dto.Parameters["expectedFolder"].Should().Be("types");
        dto.Parameters.Values.Should().NotContain(v => v.Contains(root));
        dto.Message.Should().NotContain(root);
    }

    [Fact]
    public void RelativeParameter_APathOutsideTheDraft_KeepsOnlyTheFileName()
    {
        var root = Path.Combine(Path.GetTempPath(), "octo-ck-validate-x");
        CkModelDraftValidator.RelativeParameter("/srv/secret/other.yaml", root).Should().Be("other.yaml");
        CkModelDraftValidator.RelativeParameter("Demo/Pump-1", root).Should().Be("Demo/Pump-1");
        CkModelDraftValidator.RelativeParameter(string.Empty, root).Should().BeEmpty();
    }

    [Fact]
    public void TryFindSourceRoot_TakesTheShallowestCkModelYaml()
    {
        using var zip = Zip(("x/ConstructionKit/ckModel.yaml", "a"), ("x/ConstructionKit/deps/y/ckModel.yaml", "b"),
            ("x/ConstructionKit/types/t.yaml", "c"));

        CkModelDraftValidator.TryFindSourceRoot(zip, out var prefix).Should().BeTrue();
        prefix.Should().Be("x/ConstructionKit/");
    }

    [Fact]
    public void TryFindSourceRoot_ACompiledZip_IsNoSource()
    {
        using var zip = Zip(("ck-demo-1.json", "{}"));

        CkModelDraftValidator.TryFindSourceRoot(zip, out _).Should().BeFalse();
    }

    [Fact]
    public void ExtractSource_WritesOnlyBelowTheFolder()
    {
        var target = Path.Combine(Path.GetTempPath(), $"ckv-unit-{Guid.NewGuid():N}");
        try
        {
            using var zip = Zip(("CK/ckModel.yaml", "a"), ("CK/types/t.yaml", "b"), ("other/ignored.yaml", "c"));

            CkModelDraftValidator.ExtractSource(zip, "CK/", target);

            File.Exists(Path.Combine(target, "ckModel.yaml")).Should().BeTrue();
            File.Exists(Path.Combine(target, "types", "t.yaml")).Should().BeTrue();
            Directory.GetFiles(target, "*", SearchOption.AllDirectories).Should().HaveCount(2);
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, true);
            }
        }
    }

    [Theory]
    [InlineData("../evil.yaml")]
    [InlineData("types/../../evil.yaml")]
    public void ExtractSource_RefusesAPathOutsideTheFolder(string entry)
    {
        var target = Path.Combine(Path.GetTempPath(), $"ckv-unit-{Guid.NewGuid():N}");
        try
        {
            using var zip = Zip(("ckModel.yaml", "a"), (entry, "x"));

            var act = () => CkModelDraftValidator.ExtractSource(zip, string.Empty, target);

            act.Should().Throw<InvalidOperationException>().WithMessage("*not allowed*");
            File.Exists(Path.Combine(Path.GetTempPath(), "evil.yaml")).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(target))
            {
                Directory.Delete(target, true);
            }
        }
    }

    [Fact]
    public void ExtractSource_RefusesTooManyEntries()
    {
        var entries = Enumerable.Range(0, CkModelDraftValidator.MaxZipEntries + 1)
            .Select(i => ($"types/t{i}.yaml", "x")).ToArray();
        using var zip = Zip(entries);

        var act = () => CkModelDraftValidator.ExtractSource(zip, string.Empty,
            Path.Combine(Path.GetTempPath(), $"ckv-unit-{Guid.NewGuid():N}"));

        act.Should().Throw<InvalidOperationException>().WithMessage("*entries*");
    }

    // ---- A source draft whose elements the compiler never reads -------------------------------------------

    [Fact]
    public void EmptyDraftNumbers_AreTheEngineCatalogNumbers()
    {
        // CkModelDraftDeclaresNoElements and CkModelDraftFileNotRead of the engine's MessageCodes.json.
        CkModelDraftValidator.DeclaresNoElementsNumber.Should().Be(176);
        CkModelDraftValidator.FileNotReadNumber.Should().Be(177);
    }

    [Theory]
    [InlineData("ckModel.yaml")]
    [InlineData("types/room.yaml")]
    [InlineData("types/room.yml")]
    [InlineData("records/reading.yaml")]
    [InlineData("records/reading.yml")]
    [InlineData("enums/roomKind.yaml")]
    [InlineData("attributes/temperature.yaml")]
    [InlineData("associations/roles.yaml")]
    [InlineData("interfaces/sensor.yaml")]
    [InlineData("interfaces/sensor.yml")]
    [InlineData("migrations/migration-meta.yaml")]
    [InlineData("migrations/scripts/1.0-to-2.0.yml")]
    [InlineData("ck-system.sdk.yaml")]
    [InlineData("ck-greenhouse-1.0.0.yml")]
    // macOS Finder "Compress" adds __MACOSX/ and AppleDouble files next to the real ones.
    [InlineData("__MACOSX/types/._room.yaml")]
    [InlineData("__MACOSX/._ckModel.yaml")]
    [InlineData("._room.yaml")]
    public void UnreadReason_AFileTheCompilerReadsOrMaySkip_IsNoFinding(string relative)
    {
        CkModelDraftValidator.UnreadReason(relative).Should().BeNull();
    }

    [Theory]
    [InlineData("types/room.YAML", "rename it to 'types/room.yaml'")]
    [InlineData("types/room.YML", "rename it to 'types/room.yaml'")]
    [InlineData("types/sub/room.yaml", "move it to 'types/room.yaml'")]
    [InlineData("Types/room.yaml", "use 'types/'")]
    [InlineData("Migrations/migration-meta.yaml", "use 'migrations/'")]
    [InlineData("type/room.yaml", "the folder 'type/' is not read")]
    [InlineData("room.yaml", "files at the top of ConstructionKit/ are not read")]
    [InlineData("model.yml", "files at the top of ConstructionKit/ are not read")]
    // Only a compiled model at the TOP of the folder is exempt, never one inside a folder.
    [InlineData("types/ck-room.YML", "rename it to 'types/ck-room.yaml'")]
    [InlineData("types/sub/ck-room.yaml", "move it to 'types/ck-room.yaml'")]
    [InlineData("other/ck-room.yaml", "the folder 'other/' is not read")]
    public void UnreadReason_AFileTheCompilerSkips_SaysWhereItBelongs(string relative, string expected)
    {
        CkModelDraftValidator.UnreadReason(relative).Should().Contain(expected);
    }

    [Fact]
    public void FindUnreadYamlFiles_ListsOnlyYamlTheCompilerSkips_AndMarksFilesOutsideTheFolder()
    {
        using var zip = Zip(("ConstructionKit/ckModel.yaml", "m"), ("ConstructionKit/types/room.yaml", "t"),
            ("ConstructionKit/types/sub/sensor.yml", "t"), ("ConstructionKit/CHANGELOG.md", "c"),
            ("ConstructionKit/ck-greenhouse.yaml", "compiled"), ("types/outside.yaml", "t"),
            ("__MACOSX/ConstructionKit/types/._room.yaml", "appledouble"));

        var unread = CkModelDraftValidator.FindUnreadYamlFiles(zip, "ConstructionKit/");

        unread.Should().HaveCount(2);
        unread.Should().ContainSingle(f => f.File == "types/sub/sensor.yml" && f.InsideRoot);
        unread.Should().ContainSingle(f => f.File == "types/outside.yaml" && !f.InsideRoot);
    }

    [Fact]
    public async Task TryCompileSource_AModelWithoutElements_IsRefused_AndNamesTheMissingTypesAndTheSkippedFile()
    {
        // The draft of the counted run: ckModel.yaml plus a type file the compiler skips (in a subfolder) - it compiles to an
        // empty model, which validate_ck_model passed and import_ck_model imported before this check.
        var validator = Validator(new CkCompiledModelRoot { ModelId = new CkModelId("Greenhouse", "1.0.0") });
        var upload = ZipBytes(("ckModel.yaml", "m"), ("types/sub/room.yaml", "t"));

        var result = await validator.TryCompileSourceAsync(upload, "draft.zip", "application/zip", CancellationToken.None);

        result.Should().NotBeNull();
        result!.Model.Should().BeNull("import_ck_model must refuse it before anything is cached or queued");
        result.Findings.IsValid.Should().BeFalse();
        var fileNotRead = result.Findings.Errors.Should()
            .ContainSingle(e => e.MessageNumber == CkModelDraftValidator.FileNotReadNumber).Subject;
        fileNotRead.File.Should().Be("types/sub/room.yaml");
        fileNotRead.Message.Should().Contain("move it to 'types/room.yaml'");
        var empty = result.Findings.Errors.Should()
            .ContainSingle(e => e.MessageNumber == CkModelDraftValidator.DeclaresNoElementsNumber).Subject;
        empty.Message.Should().Contain("Greenhouse-1.0.0").And.Contain("declares no type").And.Contain("types/sub/room.yaml");
        empty.Parameters["modelId"].Should().Be("Greenhouse-1.0.0");
    }

    [Fact]
    public async Task TryCompileSource_AnEmptyModelWithoutAnyOtherFile_IsRefused()
    {
        var validator = Validator(new CkCompiledModelRoot { ModelId = new CkModelId("Greenhouse", "1.0.0") });

        var result = await validator.TryCompileSourceAsync(ZipBytes(("ckModel.yaml", "m")), "draft.zip", null,
            CancellationToken.None);

        result!.Model.Should().BeNull();
        result.Findings.Errors.Should().ContainSingle()
            .Which.MessageNumber.Should().Be(CkModelDraftValidator.DeclaresNoElementsNumber);
    }

    public static TheoryData<string, CkCompiledModelRoot> ValidEdgeCases => new()
    {
        { "types only", Model(m => m.Types = [new CkCompiledTypeDto { TypeId = new CkTypeId("Room") }]) },
        { "enums only", Model(m => m.Enums = [new CkEnumDto { EnumId = new CkEnumId("RoomKind") }]) },
        { "records only", Model(m => m.Records = [new CkRecordDto { RecordId = new CkRecordId("Reading") }]) },
        { "interfaces only", Model(m => m.Interfaces = [new CkInterfaceDto { InterfaceId = new CkInterfaceId("Sensor") }]) }
    };

    [Theory]
    [MemberData(nameof(ValidEdgeCases))]
    public async Task TryCompileSource_AModelWithOneKindOfElement_IsValid(string _, CkCompiledModelRoot model)
    {
        var validator = Validator(model);

        var result = await validator.TryCompileSourceAsync(
            ZipBytes(("ckModel.yaml", "m"), ("types/room.yaml", "t"), ("migrations/migration-meta.yaml", "x"),
                ("CHANGELOG.md", "c"), ("ck-greenhouse-1.0.0.yaml", "compiled output")),
            "draft.zip", null, CancellationToken.None);

        result!.Findings.Errors.Should().BeEmpty();
        result.Model.Should().BeSameAs(model);
    }

    [Fact]
    public async Task Validate_AModelWithoutElements_IsInvalid_WithTheSameFinding()
    {
        // validate_ck_model goes through ValidateAsync: the same refusal, before the builder imports anything.
        var model = new CkCompiledModelRoot { ModelId = new CkModelId("Greenhouse", "1.0.0") };
        var tenantContext = A.Fake<ITenantContext>();
        A.CallTo(() => tenantContext.ValidateCkModelAsync(model)).Returns(new OperationResult());
        var systemContext = A.Fake<ISystemContext>();
        A.CallTo(() => systemContext.FindTenantContextAsync("t1")).Returns(tenantContext);
        var libraryStatus = A.Fake<ICkModelLibraryStatusService>();
        var validator = Validator(model, systemContext, libraryStatus);

        await using var upload = new MemoryStream(ZipBytes(("ckModel.yaml", "m"), ("Types/room.yaml", "t")));
        var result = await validator.ValidateAsync("t1", upload, "draft.zip", "application/zip", CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Errors.Select(e => e.MessageNumber).Should().BeEquivalentTo(
            [CkModelDraftValidator.FileNotReadNumber, CkModelDraftValidator.DeclaresNoElementsNumber]);
        result.Errors[0].Message.Should().Contain("use 'types/'");
        A.CallTo(() => libraryStatus.EvaluateFileImportBlockersAsync(A<string>._,
            A<IReadOnlyList<CkCompiledModelRoot>>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    private static CkCompiledModelRoot Model(Action<CkCompiledModelRoot> set)
    {
        var model = new CkCompiledModelRoot { ModelId = new CkModelId("Greenhouse", "1.0.0") };
        set(model);
        return model;
    }

    private static CkModelDraftValidator Validator(CkCompiledModelRoot compiled, ISystemContext? systemContext = null,
        ICkModelLibraryStatusService? libraryStatus = null)
    {
        var compiler = A.Fake<ICompilerService>();
        A.CallTo(() => compiler.CompileInMemoryAsync(A<string>._, A<OperationResult>._)).Returns(compiled);
        return new CkModelDraftValidator(compiler, A.Fake<ICkSerializer>(), systemContext ?? A.Fake<ISystemContext>(),
            libraryStatus ?? A.Fake<ICkModelLibraryStatusService>(), NullLogger<CkModelDraftValidator>.Instance);
    }

    private static byte[] ZipBytes(params (string Path, string Content)[] files)
    {
        using var zip = Zip(files);
        return zip.ToArray();
    }

    private static MemoryStream Zip(params (string Path, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(path).Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }

        stream.Position = 0;
        return stream;
    }
}
