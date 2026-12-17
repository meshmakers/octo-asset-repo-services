using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.Files;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Collections;
using Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.Backend.AssetRepositoryServices.TenantApi.v1.Controllers;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Xunit;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Files;

/// <summary>
///     AB#6171 S2b/S2c: the REST bytes API (<see cref="FilesController" />) and the download headers of
///     <see cref="LargeBinariesController" />, called directly against the test tenant.
/// </summary>
[Collection(FilesCollection.Name)]
public class FilesControllerTests
{
    private readonly FilesTestFixture _fixture;
    private readonly FileSystemServiceTests _helpers;

    public FilesControllerTests(FilesTestFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _fixture.OutputHelper = output;
        _helpers = new FileSystemServiceTests(fixture, output);
    }

    private ITenantRepository Repository => _fixture.GetSystemContext().GetTenantRepository();

    [Fact]
    public async Task Capabilities_AdvertiseTheLimits()
    {
        var (controller, _) = Create(FilesTestFixture.PlainUser);
        var result = (await controller.GetCapabilities()).Should().BeOfType<OkObjectResult>().Subject;
        var caps = result.Value.Should().BeOfType<FilesCapabilitiesDto>().Subject;
        caps.Available.Should().BeTrue();
        caps.MaxDeleteEntries.Should().Be(2000);
        caps.MaxUploadBytes.Should().Be(100L * 1024 * 1024);
        caps.ZipMaxFiles.Should().Be(1000);
        caps.ZipMaxBytes.Should().Be(500L * 1024 * 1024);
        caps.PreviewMaxBytes.Should().Be(20L * 1024 * 1024);
        caps.ReservedRootNames.Should().Contain(["capabilities", "zip", "items", "stats"]);
    }

    [Fact]
    public async Task Capabilities_TenantWithoutSystemFiles_IsNotAvailable()
    {
        var (controller, http) = Create(FilesTestFixture.PlainUser);
        http.Request.RouteValues["tenantId"] = _fixture.TestTenantId; // child tenant without System.Files
        var caps = (FilesCapabilitiesDto)((OkObjectResult)await controller.GetCapabilities()).Value!;
        caps.Available.Should().BeFalse();
        caps.Reason.Should().Be("SYSTEM_FILES_MISSING");
    }

    [Fact]
    public async Task LinkedCounts_CountEveryAssociationExceptTheFolderTree()
    {
        var root = await _helpers.CreateRootAsync();
        var linked = await _helpers.UploadAsync(root, "linked.pdf", "x", FileConflictMode.Fail);
        var plain = await _helpers.UploadAsync(root, "plain.pdf", "y", FileConflictMode.Fail);
        var other = await _helpers.UploadAsync(root, "other.pdf", "z", FileConflictMode.Fail);

        // Any non-ParentChild association counts, whatever the role (here System/Related between two files).
        using (var session = Repository.GetSession())
        {
            session.StartTransaction();
            var op = new Meshmakers.Octo.ConstructionKit.Contracts.OperationResult();
            await Repository.ApplyChangesAsync(session,
                [Meshmakers.Octo.Runtime.Contracts.AssociationUpdateInfo.CreateInsert(other.Id, linked.Id,
                    new Meshmakers.Octo.ConstructionKit.Contracts.RtCkId<Meshmakers.Octo.ConstructionKit.Contracts.CkAssociationRoleId>("System/Related"))],
                op);
            await session.CommitTransactionAsync();
            op.HasErrors.Should().BeFalse(op.GetMessages());
        }

        var (controller, _) = Create(FilesTestFixture.PlainUser);
        var counts = (LinkedCountsDto)((OkObjectResult)await controller.GetLinkedCounts(new LinkedCountsRequestDto
        {
            RtIds = [linked.Id.RtId.ToString(), plain.Id.RtId.ToString()]
        })).Value!;
        counts.Counts[linked.Id.RtId.ToString()].Should().Be(1);
        counts.Counts[plain.Id.RtId.ToString()].Should().Be(0);
    }

    [Fact]
    public async Task UploadByPath_ThenDownloadByPath_KeepsBytesAndRealFileName()
    {
        var root = await _helpers.CreateRootAsync();
        await _helpers.CreateFolderAsync(root, "Belege");
        var bytes = Encoding.UTF8.GetBytes("%PDF-1.4 Rechnung");

        var (upload, _) = Create(FilesTestFixture.PlainUser, bytes, "application/pdf");
        var created = await upload.UploadByPath(root.Entity.RtWellKnownName!, "Belege/Rechnung Ä.pdf");
        var dto = created.Should().BeOfType<ObjectResult>().Subject;
        dto.StatusCode.Should().Be(StatusCodes.Status201Created);
        var entry = dto.Value.Should().BeOfType<FileEntryDto>().Subject;
        entry.Name.Should().Be("Rechnung Ä.pdf");
        entry.Path.Should().Be("Belege/Rechnung Ä.pdf");
        entry.Size.Should().Be(bytes.Length);
        entry.ContentType.Should().Be("application/pdf");

        var (download, http) = Create(FilesTestFixture.PlainUser);
        var file = (await download.DownloadByPath(root.Entity.RtWellKnownName!, "Belege/Rechnung Ä.pdf"))
            .Should().BeOfType<FileStreamResult>().Subject;
        (await ReadAllAsync(file.FileStream)).Should().Equal(bytes);
        file.ContentType.Should().Be("application/pdf");
        var disposition = http.Response.Headers.ContentDisposition.ToString();
        disposition.Should().StartWith("attachment;");
        disposition.Should().Contain("filename=\"Rechnung A.pdf\"");
        disposition.Should().Contain("filename*=UTF-8''Rechnung%20%C3%84.pdf");
        http.Response.Headers.AccessControlExposeHeaders.ToString().Should().Contain("Content-Disposition");
        http.Response.Headers.XContentTypeOptions.ToString().Should().Be("nosniff");
    }

    [Fact]
    public async Task UploadByPath_ConflictModes()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;

        (await Upload(wkn, "x.txt", "one")).StatusCode.Should().Be(StatusCodes.Status201Created);

        var conflict = await Upload(wkn, "X.txt", "two");
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        Code(conflict).Should().Be(FileSystemErrorCodes.NameConflict);

        var replaced = await Upload(wkn, "x.txt", "three", "replace");
        replaced.StatusCode.Should().Be(StatusCodes.Status200OK);
        ((FileEntryDto)replaced.Value!).Replaced.Should().BeTrue();

        var kept = await Upload(wkn, "x.txt", "four", "keepBoth");
        ((FileEntryDto)kept.Value!).Name.Should().Be("x (1).txt");

        var badMode = await Upload(wkn, "y.txt", "five", "overwrite");
        badMode.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Upload_AboveTheLimit_Answers413_WithAndWithoutContentLength()
    {
        var root = await _helpers.CreateRootAsync();
        var limits = new FilesOptions { MaxUploadBytes = 10 };

        var (declared, _) = Create(FilesTestFixture.PlainUser, new byte[11], "text/plain", limits);
        var r1 = (ObjectResult)await declared.UploadByPath(root.Entity.RtWellKnownName!, "big.txt");
        r1.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        Code(r1).Should().Be(FileSystemErrorCodes.LimitExceeded);

        var (chunked, http) = Create(FilesTestFixture.PlainUser, new byte[11], "text/plain", limits);
        http.Request.ContentLength = null;
        var r2 = (ObjectResult)await chunked.UploadByPath(root.Entity.RtWellKnownName!, "big.txt");
        r2.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        using var session = Repository.GetSession();
        (await _fixture.FileSystem.GetChildrenAsync(Repository, session, root.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task UploadByPath_MissingFolders_404OrCreatedOnRequest()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;

        var (c1, _) = Create(FilesTestFixture.PlainUser, "a"u8.ToArray(), "text/plain");
        var missing = (ObjectResult)await c1.UploadByPath(wkn, "2026/Q4/a.txt");
        missing.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        Code(missing).Should().Be(FileSystemErrorCodes.PathNotFound);

        var (c2, _) = Create(FilesTestFixture.PlainUser, "a"u8.ToArray(), "text/plain");
        var created = (ObjectResult)await c2.UploadByPath(wkn, "2026/Q4/a.txt", createFolders: true);
        created.StatusCode.Should().Be(StatusCodes.Status201Created);

        using var session = Repository.GetSession();
        (await _fixture.FileSystem.ResolveAsync(Repository, session, wkn, "2026/Q4/a.txt")).Kind
            .Should().Be(FileSystemEntryKind.File);
    }

    [Fact]
    public async Task UploadByPath_ParallelIntoANewFolder_CreatesExactlyOneFolder()
    {
        // AB#6477: 40 PUTs with createFolders into a folder that does not exist yet, 8 workers, 20 rounds.
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;

        for (var round = 0; round < 20; round++)
        {
            var folder = $"New{round}/Sub";
            var statuses = new global::System.Collections.Concurrent.ConcurrentBag<int?>();
            await Parallel.ForEachAsync(Enumerable.Range(0, 40), new ParallelOptions { MaxDegreeOfParallelism = 8 },
                async (i, _) =>
                {
                    var (controller, _) = Create(FilesTestFixture.PlainUser, "x"u8.ToArray(), "text/plain");
                    var result = (ObjectResult)await controller.UploadByPath(wkn, $"{folder}/d{i}.txt",
                        createFolders: true);
                    statuses.Add(result.StatusCode);
                });

            statuses.Should().OnlyContain(s => s == StatusCodes.Status201Created, $"round {round}");
            using var session = Repository.GetSession();
            var top = await _fixture.FileSystem.GetChildrenByNameAsync(Repository, session, root.Id, $"New{round}");
            top.Should().ContainSingle($"round {round}");
            var sub = await _fixture.FileSystem.GetChildrenByNameAsync(Repository, session, top[0].Id, "Sub");
            sub.Should().ContainSingle($"round {round}");
            (await _fixture.FileSystem.GetChildrenAsync(Repository, session, sub[0].Id)).Should().HaveCount(40);
        }
    }

    [Fact]
    public async Task ExistingDuplicateFolders_AnswerAmbiguousPath_WithWarning_AndRefuseUploads()
    {
        // AB#6477: duplicates created before the name locks (seeded past the guard through the repository)
        // must keep answering AMBIGUOUS_PATH with a warning - no automatic merge, no crash.
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        var first = await _helpers.CreateFolderAsync(root, "Dup");
        var second = await _helpers.CreateFolderAsync(root, "Dup");
        first.Id.Should().NotBe(second.Id);

        // Path resolution (download) -> 409 AMBIGUOUS_PATH + warning
        var log = new ListLogger();
        var (download, _) = Create(FilesTestFixture.PlainUser, logger: log);
        var resolved = (ObjectResult)await download.DownloadByPath(wkn, "Dup/a.txt");
        resolved.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        Code(resolved).Should().Be(FileSystemErrorCodes.AmbiguousPath);
        log.Warnings.Should().ContainSingle(w => w.Contains("Duplicate sibling names") && w.Contains("Dup"));

        // New upload into that path (also with createFolders) -> refused, nothing created or merged
        foreach (var createFolders in new[] { false, true })
        {
            var uploadLog = new ListLogger();
            var (upload, _) = Create(FilesTestFixture.PlainUser, "x"u8.ToArray(), "text/plain", logger: uploadLog);
            var refused = (ObjectResult)await upload.UploadByPath(wkn, "Dup/new.txt", createFolders: createFolders);
            refused.StatusCode.Should().Be(StatusCodes.Status409Conflict);
            Code(refused).Should().Be(FileSystemErrorCodes.AmbiguousPath);
            uploadLog.Warnings.Should().ContainSingle(w => w.Contains("Duplicate sibling names"));
        }

        using var session = Repository.GetSession();
        (await _fixture.FileSystem.GetChildrenByNameAsync(Repository, session, root.Id, "Dup")).Should().HaveCount(2);
        (await _fixture.FileSystem.GetChildrenAsync(Repository, session, first.Id)).Should().BeEmpty();
        (await _fixture.FileSystem.GetChildrenAsync(Repository, session, second.Id)).Should().BeEmpty();
    }

    [Fact]
    public async Task UploadByPath_ParallelSameFileNameWithConflictFail_OneWins()
    {
        var root = await _helpers.CreateRootAsync();
        var folder = await _helpers.CreateFolderAsync(root, "F");
        var statuses = new global::System.Collections.Concurrent.ConcurrentBag<int?>();
        await Parallel.ForEachAsync(Enumerable.Range(0, 8), new ParallelOptions { MaxDegreeOfParallelism = 8 },
            async (_, _) =>
            {
                var (controller, _) = Create(FilesTestFixture.PlainUser, "x"u8.ToArray(), "text/plain");
                statuses.Add(((ObjectResult)await controller.UploadByPath(root.Entity.RtWellKnownName!, "F/same.txt"))
                    .StatusCode);
            });

        statuses.Count(s => s == StatusCodes.Status201Created).Should().Be(1);
        statuses.Count(s => s == StatusCodes.Status409Conflict).Should().Be(7);
        using var session = Repository.GetSession();
        (await _fixture.FileSystem.GetChildrenByNameAsync(Repository, session, folder.Id, "same.txt"))
            .Should().ContainSingle();
    }

    [Fact]
    public async Task ByRtId_UploadIntoFolder_Download_Replace()
    {
        var root = await _helpers.CreateRootAsync();
        var folder = await _helpers.CreateFolderAsync(root, "F");

        var (c1, _) = Create(FilesTestFixture.PlainUser, "first"u8.ToArray(), "text/plain");
        var created = (ObjectResult)await c1.UploadIntoFolderById(folder.Id.RtId.ToString(), "doc.txt");
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        var rtId = ((FileEntryDto)created.Value!).RtId;

        var (c2, _) = Create(FilesTestFixture.PlainUser, "second!"u8.ToArray(), "text/plain");
        var replaced = (ObjectResult)await c2.ReplaceById(rtId);
        replaced.StatusCode.Should().Be(StatusCodes.Status200OK);
        ((FileEntryDto)replaced.Value!).RtId.Should().Be(rtId);

        var (c3, _) = Create(FilesTestFixture.PlainUser);
        var file = (FileStreamResult)await c3.DownloadById(rtId);
        Encoding.UTF8.GetString(await ReadAllAsync(file.FileStream)).Should().Be("second!");

        var (c4, _) = Create(FilesTestFixture.PlainUser);
        var notAFile = (ObjectResult)await c4.DownloadById(folder.Id.RtId.ToString());
        Code(notAFile).Should().Be(FileSystemErrorCodes.NotAFile);
    }

    [Fact]
    public async Task Download_ActiveContentIsNeverInline_PassiveContentMayBe()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        await Upload(wkn, "evil.svg", "<svg onload=\"alert(1)\"/>", contentType: "image/svg+xml");
        await Upload(wkn, "doc.pdf", "%PDF-1.4", contentType: "application/pdf");

        var (c1, svgHttp) = Create(FilesTestFixture.PlainUser);
        await c1.DownloadByPath(wkn, "evil.svg", inline: true);
        svgHttp.Response.Headers.ContentDisposition.ToString().Should().StartWith("attachment;");
        svgHttp.Response.Headers.ContentSecurityPolicy.ToString().Should().StartWith("sandbox");

        var (c2, pdfHttp) = Create(FilesTestFixture.PlainUser);
        await c2.DownloadByPath(wkn, "doc.pdf", inline: true);
        pdfHttp.Response.Headers.ContentDisposition.ToString().Should().StartWith("inline;");
        pdfHttp.Response.Headers.ContentSecurityPolicy.ToString().Should().BeEmpty();
    }

    [Fact]
    public async Task DataPermissions_HiddenFilesAre404_AndCountAsHiddenInStats()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        var folder = await _helpers.CreateFolderAsync(root, "Shared");
        var alice = FilesTestFixture.CreateUser("alice", "FileUser");
        var bob = FilesTestFixture.CreateUser("bob", "FileUser");

        _fixture.Permissions.Table = FileSystemMutationGuardTests.OwnedFilesTable();
        try
        {
            var (a1, _) = Create(alice, "secret"u8.ToArray(), "text/plain");
            ((ObjectResult)await a1.UploadByPath(wkn, "Shared/alice.txt")).StatusCode.Should().Be(201);
            var (b0, _) = Create(bob, "mine"u8.ToArray(), "text/plain");
            ((ObjectResult)await b0.UploadByPath(wkn, "Shared/bob.txt")).StatusCode.Should().Be(201);

            var (b1, _) = Create(bob);
            var hidden = (ObjectResult)await b1.DownloadByPath(wkn, "Shared/alice.txt");
            hidden.StatusCode.Should().Be(StatusCodes.Status404NotFound);

            var (b2, _) = Create(bob, "x"u8.ToArray(), "text/plain");
            var nameTaken = (ObjectResult)await b2.UploadByPath(wkn, "Shared/alice.txt");
            nameTaken.StatusCode.Should().Be(StatusCodes.Status409Conflict, "hidden entries still block their name");

            var (b3, _) = Create(bob);
            var stats = (FolderStatsDto)((OkObjectResult)await b3.GetStatsById(folder.Id.RtId.ToString())).Value!;
            stats.Files.Should().Be(1);
            stats.HiddenEntries.Should().Be(1);
            stats.Complete.Should().BeTrue();

            var (a2, _) = Create(alice);
            var aliceStats = (FolderStatsDto)((OkObjectResult)await a2.GetStatsByPath(wkn, "Shared")).Value!;
            aliceStats.Files.Should().Be(1);
            aliceStats.Bytes.Should().Be(6);
        }
        finally
        {
            _fixture.Permissions.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Stats_CountTheWholeTree()
    {
        var root = await _helpers.CreateRootAsync();
        var a = await _helpers.CreateFolderAsync(root, "A");
        await _helpers.CreateFolderAsync(a, "B");
        await _helpers.UploadAsync(root, "1.txt", "12", FileConflictMode.Fail);
        await _helpers.UploadAsync(a, "2.txt", "345", FileConflictMode.Fail);

        var (controller, _) = Create(FilesTestFixture.PlainUser);
        var stats = (FolderStatsDto)((OkObjectResult)await controller.GetStatsByPath(root.Entity.RtWellKnownName!, null)).Value!;
        stats.Folders.Should().Be(2);
        stats.Files.Should().Be(2);
        stats.Bytes.Should().Be(5);
        stats.HiddenEntries.Should().Be(0);
        stats.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task LargeBinaries_SendTheStoredFileName()
    {
        var root = await _helpers.CreateRootAsync();
        var item = await _helpers.UploadAsync(root, "Übersicht.txt", "hello", FileConflictMode.Fail);

        var http = NewHttpContext(FilesTestFixture.PlainUser);
        var controller = new LargeBinariesController(_fixture.GetService<IOctoService>(),
            _fixture.GetService<IDataPermissionResolver>(),
            _fixture.GetService<Meshmakers.Octo.Runtime.Contracts.DataPermissions.IDataSecurityFilterFactory>(),
            _fixture.GetService<Meshmakers.Octo.ConstructionKit.Contracts.Services.ICkCacheService>(),
            Microsoft.Extensions.Options.Options.Create(new FilesOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LargeBinariesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };

        var result = await controller.Get(item.Content!.BinaryId!.Value.ToString());
        result.Should().BeOfType<FileStreamResult>();
        var disposition = http.Response.Headers.ContentDisposition.ToString();
        disposition.Should().StartWith("inline;", "the default stays inline for passive content");
        disposition.Should().Contain("filename*=UTF-8''%C3%9Cbersicht.txt");
        http.Response.Headers.AccessControlExposeHeaders.ToString().Should().Contain("Content-Disposition");
    }

    [Fact]
    public async Task Zip_FoldersAndFiles_ByPathAndRtId_StreamsAValidArchive()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        var a = await _helpers.CreateFolderAsync(root, "A");
        await _helpers.CreateFolderAsync(a, "Empty");
        await _helpers.UploadAsync(a, "in-a.txt", "aaa", FileConflictMode.Fail);
        var top = await _helpers.UploadAsync(root, "top.txt", "top", FileConflictMode.Fail);
        var other = await _helpers.CreateFolderAsync(root, "B");
        await _helpers.UploadAsync(other, "top.txt", "other top", FileConflictMode.Fail);

        var (controller, http) = Create(FilesTestFixture.PlainUser);
        var body = new MemoryStream();
        var bodyControl = new KestrelLikeBodyControl();
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>(bodyControl);
        http.Response.Body = new KestrelLikeResponseBody(body, bodyControl);
        var result = await controller.DownloadZip(new ZipRequestDto
        {
            Items = [new FileRefDto { Root = wkn, Path = "A" }, new FileRefDto { Root = wkn, Path = "B/top.txt" }],
            RtIds = [top.Id.RtId.ToString()],
            FileName = "Auswahl Ä"
        });

        result.Should().BeOfType<EmptyResult>();
        http.Response.ContentType.Should().Be("application/zip");
        http.Response.Headers.ContentDisposition.ToString().Should().Contain("filename*=UTF-8''Auswahl%20%C3%84.zip");

        body.Position = 0;
        using var zip = new global::System.IO.Compression.ZipArchive(body, global::System.IO.Compression.ZipArchiveMode.Read);
        zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo(
            "A/", "A/Empty/", "A/in-a.txt", "top.txt", "top (1).txt");
        using var reader = new StreamReader(zip.GetEntry("A/in-a.txt")!.Open());
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("aaa");
    }

    [Fact]
    public async Task Zip_Limits_AreCheckedBeforeTheFirstByte()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        await _helpers.UploadAsync(root, "1.txt", "11111", FileConflictMode.Fail);
        await _helpers.UploadAsync(root, "2.txt", "22222", FileConflictMode.Fail);

        var (tooMany, http1) = Create(FilesTestFixture.PlainUser, limits: new FilesOptions { ZipMaxFiles = 1 });
        var r1 = (ObjectResult)await tooMany.DownloadZip(new ZipRequestDto { Items = [new FileRefDto { Root = wkn }] });
        r1.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        Code(r1).Should().Be(FileSystemErrorCodes.LimitExceeded);
        http1.Response.HasStarted.Should().BeFalse();

        var (tooBig, _) = Create(FilesTestFixture.PlainUser, limits: new FilesOptions { ZipMaxBytes = 9 });
        var r2 = (ObjectResult)await tooBig.DownloadZip(new ZipRequestDto { Items = [new FileRefDto { Root = wkn }] });
        r2.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        var (missing, _) = Create(FilesTestFixture.PlainUser);
        var r3 = (ObjectResult)await missing.DownloadZip(new ZipRequestDto { Items = [new FileRefDto { Root = wkn, Path = "nope.txt" }] });
        r3.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var (empty, _) = Create(FilesTestFixture.PlainUser);
        var r4 = (ObjectResult)await empty.DownloadZip(new ZipRequestDto());
        r4.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task Zip_LeavesOutFilesHiddenByDataPermissions()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        await _helpers.CreateFolderAsync(root, "Shared");
        var alice = FilesTestFixture.CreateUser("alice", "FileUser");
        var bob = FilesTestFixture.CreateUser("bob", "FileUser");

        _fixture.Permissions.Table = FileSystemMutationGuardTests.OwnedFilesTable();
        try
        {
            var (a1, _) = Create(alice, "secret"u8.ToArray(), "text/plain");
            await a1.UploadByPath(wkn, "Shared/alice.txt");
            var (b1, _) = Create(bob, "mine"u8.ToArray(), "text/plain");
            await b1.UploadByPath(wkn, "Shared/bob.txt");

            var (zipper, http) = Create(bob);
            var body = new MemoryStream();
            http.Response.Body = body;
            await zipper.DownloadZip(new ZipRequestDto { Items = [new FileRefDto { Root = wkn, Path = "Shared" }] });
            body.Position = 0;
            using var zip = new global::System.IO.Compression.ZipArchive(body, global::System.IO.Compression.ZipArchiveMode.Read);
            zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo("Shared/", "Shared/bob.txt");
        }
        finally
        {
            _fixture.Permissions.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Replace_OfAFileTheCallerCanSeeButMayNotWrite_Answers403()
    {
        // AB#7213: "may not write" is only answered for a file the caller can see (AB#7126: visibility first),
        // so bob reads everything and writes only his own files here.
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        var alice = FilesTestFixture.CreateUser("alice", "FileUser");
        var bob = FilesTestFixture.CreateUser("bob", "FileUser");

        _fixture.Permissions.Table = FileSystemMutationGuardTests.ReadAllWriteOwnedFilesTable();
        try
        {
            var (a1, _) = Create(alice, "secret"u8.ToArray(), "text/plain");
            ((ObjectResult)await a1.UploadByPath(wkn, "alice.txt")).StatusCode.Should().Be(201);

            var (b1, _) = Create(bob, "overwrite"u8.ToArray(), "text/plain");
            var denied = (ObjectResult)await b1.UploadByPath(wkn, "alice.txt", "replace");
            denied.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
            Code(denied).Should().Be(FileSystemErrorCodes.Forbidden);
        }
        finally
        {
            _fixture.Permissions.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Replace_OfAHiddenFile_Answers404()
    {
        // AB#7213 (semantic change of AB#7126): a file hidden by owned-only Read does not exist for bob, so
        // replacing it is "not found" (not 403) and leaves the content untouched.
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        var alice = FilesTestFixture.CreateUser("alice", "FileUser");
        var bob = FilesTestFixture.CreateUser("bob", "FileUser");

        _fixture.Permissions.Table = FileSystemMutationGuardTests.OwnedFilesTable();
        try
        {
            var (a1, _) = Create(alice, "secret"u8.ToArray(), "text/plain");
            ((ObjectResult)await a1.UploadByPath(wkn, "alice.txt")).StatusCode.Should().Be(201);

            var (b1, _) = Create(bob, "overwrite"u8.ToArray(), "text/plain");
            var hidden = (ObjectResult)await b1.UploadByPath(wkn, "alice.txt", "replace");
            hidden.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        }
        finally
        {
            _fixture.Permissions.Table = RtDataPolicyTable.Empty;
        }
    }

    [Fact]
    public async Task Upload_StampsTheUserRtIdAsCreator_LikeGraphQl()
    {
        // F4 (S6 browser test): REST and GraphQL must stamp the same creator — the token's subject (user rtId),
        // never a user name, also when the token carries name / preferred_username claims.
        var root = await _helpers.CreateRootAsync();
        var user = new global::System.Security.Claims.ClaimsPrincipal(new global::System.Security.Claims.ClaimsIdentity(
        [
            new global::System.Security.Claims.Claim("sub", "6aa19643e21296d4d2f39a4c"),
            // A real user token carries the tenant it was issued for (the AB#6624 guard refuses one without).
            new global::System.Security.Claims.Claim("tenant_id", _fixture.GetSystemContext().TenantId),
            new global::System.Security.Claims.Claim("name", "xt_octosystem_someone@example.org"),
            new global::System.Security.Claims.Claim("preferred_username", "xt_octosystem_someone@example.org"),
            new global::System.Security.Claims.Claim(global::System.Security.Claims.ClaimTypes.Name, "xt_octosystem_someone@example.org")
        ], "Bearer"));

        var (rest, _) = Create(user, "x"u8.ToArray(), "text/plain");
        var uploaded = (FileEntryDto)((ObjectResult)await rest.UploadIntoFolderById(root.Id.RtId.ToString(), "rest.txt")).Value!;
        uploaded.CreatedBy.Should().Be("6aa19643e21296d4d2f39a4c");

        var created = await _fixture.ExecuteGraphQlAsync("""
            mutation ($p: OctoObjectId!) { runtime { systemFilesFolders { create(entities: [{name: "gql",
              parent: [{modOption: CREATE, target: {ckTypeId: "System.Files/FolderRoot", rtId: $p}}]}]) { rtCreatedBy } } } }
            """, global::System.Text.Json.JsonSerializer.Serialize(new { p = root.Id.RtId.ToString() }), user);
        created.Errors.Should().BeNullOrEmpty();
        Newtonsoft.Json.Linq.JObject.Parse(_fixture.SerializeGraphQl(created))
            .SelectToken("data.runtime.systemFilesFolders.create[0].rtCreatedBy")!.ToString()
            .Should().Be(uploaded.CreatedBy);
    }

    [Fact]
    public async Task Replace_KeepsTheCreationTime()
    {
        var root = await _helpers.CreateRootAsync();
        var original = await _helpers.UploadAsync(root, "c.txt", "1", FileConflictMode.Fail);
        var (c, _) = Create(FilesTestFixture.PlainUser, "22"u8.ToArray(), "text/plain");
        var replaced = (FileEntryDto)((ObjectResult)await c.ReplaceById(original.Id.RtId.ToString())).Value!;
        replaced.CreatedAt.Should().NotBeNull();
        replaced.CreatedAt!.Value.Should().BeCloseTo(original.Entity.RtCreationDateTime!.Value, TimeSpan.FromSeconds(1));
        replaced.Size.Should().Be(2);
    }

    [Fact]
    public async Task MissingBytes_DownloadIs404_ZipSkipsTheFile()
    {
        var root = await _helpers.CreateRootAsync();
        var wkn = root.Entity.RtWellKnownName!;
        var broken = await _helpers.UploadAsync(root, "broken.txt", "gone", FileConflictMode.Fail);
        await _helpers.UploadAsync(root, "ok.txt", "ok", FileConflictMode.Fail);
        await _fixture.DeleteGridFsFileAsync(broken.Content!.BinaryId!.Value.ToString());

        var (d, _) = Create(FilesTestFixture.PlainUser);
        var download = (ObjectResult)await d.DownloadByPath(wkn, "broken.txt");
        download.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var (z, http) = Create(FilesTestFixture.PlainUser);
        var body = new MemoryStream();
        http.Response.Body = body;
        await z.DownloadZip(new ZipRequestDto { Items = [new FileRefDto { Root = wkn }] });
        body.Position = 0;
        using var zip = new global::System.IO.Compression.ZipArchive(body, global::System.IO.Compression.ZipArchiveMode.Read);
        zip.Entries.Select(e => e.FullName).Should().Contain($"{root.Name}/ok.txt").And.NotContain($"{root.Name}/broken.txt");
    }

    [Theory]
    [InlineData("../evil.txt", ".._evil.txt")]
    [InlineData("..", "_")]
    [InlineData("a/b\\c:d", "a_b_c_d")]
    [InlineData("  ", "_")]
    public void ZipEntryNames_AreSanitized(string name, string expected)
    {
        FileZipService.SafeSegment(name).Should().Be(expected);
    }

    // ---------------------------------------------------------------------------------------------

    private async Task<ObjectResult> Upload(string root, string path, string content, string? conflict = null,
        string contentType = "text/plain")
    {
        var (controller, _) = Create(FilesTestFixture.PlainUser, Encoding.UTF8.GetBytes(content), contentType);
        return (ObjectResult)await controller.UploadByPath(root, path, conflict);
    }

    private (FilesController Controller, DefaultHttpContext Http) Create(ClaimsPrincipal user, byte[]? body = null,
        string? contentType = null, FilesOptions? limits = null,
        Microsoft.Extensions.Logging.ILogger<FilesController>? logger = null)
    {
        var http = NewHttpContext(user);
        if (body != null)
        {
            http.Request.Body = new MemoryStream(body);
            http.Request.ContentLength = body.Length;
            http.Request.ContentType = contentType;
        }

        var controller = new FilesController(_fixture.GetService<IOctoService>(), _fixture.FileSystem,
            _fixture.GetService<FileZipService>(), _fixture.GetService<FileSystemAccess>(),
            Options.Create(limits ?? new FilesOptions()),
            _fixture.GetService<Meshmakers.Octo.ConstructionKit.Contracts.Services.ICkCacheService>(),
            logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<FilesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        return (controller, http);
    }

    private DefaultHttpContext NewHttpContext(ClaimsPrincipal user)
    {
        var http = new DefaultHttpContext { User = user, RequestServices = _fixture.Provider! };
        http.Request.RouteValues["tenantId"] = _fixture.GetSystemContext().TenantId;
        return http;
    }

    private static string? Code(ObjectResult result) =>
        (result.Value as ProblemDetails)?.Extensions["code"] as string;

    private static async Task<byte[]> ReadAllAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory);
        return memory.ToArray();
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<FilesController>
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get { lock (_warnings) { return _warnings.ToList(); } }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                lock (_warnings) { _warnings.Add(formatter(state, exception)); }
            }
        }
    }

}

/// <summary>Kestrel's switch for synchronous IO (off by default).</summary>
internal sealed class KestrelLikeBodyControl : Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature
{
    public bool AllowSynchronousIO { get; set; }
}

/// <summary>A response body like Kestrel's: not seekable, synchronous writes fail unless allowed.</summary>
internal sealed class KestrelLikeResponseBody(Stream inner, KestrelLikeBodyControl control) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (!control.AllowSynchronousIO)
        {
            throw new InvalidOperationException("Synchronous operations are disallowed.");
        }

        inner.Write(buffer, offset, count);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.WriteAsync(buffer, cancellationToken);
}
