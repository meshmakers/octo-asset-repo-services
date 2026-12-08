using System.Security.Claims;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Files.Generated.System.Files.v1;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.IntegrationTests.Fixtures;

/// <summary>
///     Fixture of the platform file system tests (AB#6171): the GraphQL fixture plus System.Files installed into
///     the system tenant and the default root "Files" created - what platform-services does in production
///     (AB#6480: the asset repository itself installs nothing and creates no root). The embedded model is
///     registered here only because the fixture plays the installer.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class FilesTestFixture : GraphQlTestFixture
{
    public FilesTestFixture()
    {
        // The fixture plays platform-services (AB#6480): the asset repository does not register the embedded model.
        Services.AddCkModelSystemFilesV1();

        // Last registration wins over the engine's TryAddSingleton: tests switch data policies on and off.
        Services.AddSingleton<Meshmakers.Octo.Runtime.Contracts.DataPermissions.IDataPermissionResolver>(Permissions);
    }

    /// <summary>
    ///     Data-policy table of the tenant; tests set it and reset it to empty in a finally block.
    /// </summary>
    public TestDataPermissionResolver Permissions { get; } = new();

    /// <summary>
    ///     A user principal with the role FileManagement.
    /// </summary>
    public static ClaimsPrincipal FileManager { get; } = CreateUser("file-manager", "FileManagement");

    /// <summary>
    ///     A user principal without file roles.
    /// </summary>
    public static ClaimsPrincipal PlainUser { get; } = CreateUser("plain-user");

    public static ClaimsPrincipal CreateUser(string subject, params string[] roles) =>
        CreateUserOfClient(subject, null, roles);

    /// <summary>A user token issued to the OAuth client <paramref name="clientId" /> (claim <c>client_id</c>).</summary>
    public static ClaimsPrincipal CreateUserOfClient(string subject, string? clientId, params string[] roles)
    {
        var claims = new List<Claim> { new("sub", subject), new(ClaimTypes.Name, subject) };
        if (clientId != null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "IntegrationTests"));
    }

    public FileSystemService FileSystem => GetService<FileSystemService>();

    protected override async Task InitializeServicesAsync()
    {
        await base.InitializeServicesAsync();

        var systemContext = GetSystemContext();
        var operationResult = new OperationResult();
        await systemContext.ImportCkModelAsync(SystemFilesCkIds.CkModelId, operationResult);
        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            throw new InvalidOperationException("Failed to import System.Files: " +
                                                operationResult.GetMessages());
        }

        await SeedDefaultRootAsync();
    }

    /// <summary>
    ///     Number of GridFS files with the given id in the system tenant database.
    /// </summary>
    public async Task<long> CountGridFsFilesAsync(string binaryId)
    {
        var database = new MongoDB.Driver.MongoClient(GetConnectionString()).GetDatabase(SystemDatabaseName);
        return await database.GetCollection<MongoDB.Bson.BsonDocument>("fs.files")
            .CountDocumentsAsync(new MongoDB.Bson.BsonDocument("_id", MongoDB.Bson.ObjectId.Parse(binaryId)));
    }

    /// <summary>
    ///     Deletes a GridFS file behind the engine's back (orphaned binary reference).
    /// </summary>
    public async Task DeleteGridFsFileAsync(string binaryId)
    {
        var database = new MongoDB.Driver.MongoClient(GetConnectionString()).GetDatabase(SystemDatabaseName);
        var id = MongoDB.Bson.ObjectId.Parse(binaryId);
        await database.GetCollection<MongoDB.Bson.BsonDocument>("fs.files").DeleteOneAsync(new MongoDB.Bson.BsonDocument("_id", id));
        await database.GetCollection<MongoDB.Bson.BsonDocument>("fs.chunks").DeleteManyAsync(new MongoDB.Bson.BsonDocument("files_id", id));
    }

    /// <summary>
    ///     Ensures the default root "Files" in the system tenant, as platform-services' tenant setup does
    ///     (idempotent): a <c>System.Files/FolderRoot</c> named and well-known-named "Files".
    /// </summary>
    public async Task SeedDefaultRootAsync()
    {
        var repository = GetSystemContext().GetTenantRepository();
        using var session = repository.GetSession();
        if (await FileSystem.FindRootAsync(repository, session, FileSystemConstants.DefaultRootWellKnownName) != null)
        {
            return;
        }

        var root = await repository.CreateTransientRtEntityAsync<RtFolderRoot>();
        root.Name = FileSystemConstants.DefaultRootName;
        root.RtWellKnownName = FileSystemConstants.DefaultRootWellKnownName;
        session.StartTransaction();
        await repository.InsertOneRtEntityAsync(session, root);
        await session.CommitTransactionAsync();
    }
}

/// <summary>
///     Resolver stub with a mutable policy table (same approach as the engine's DataPermissionTestFixture).
/// </summary>
public sealed class TestDataPermissionResolver : Meshmakers.Octo.Runtime.Contracts.DataPermissions.IDataPermissionResolver
{
    public Meshmakers.Octo.Runtime.Contracts.DataPermissions.RtDataPolicyTable Table { get; set; } =
        Meshmakers.Octo.Runtime.Contracts.DataPermissions.RtDataPolicyTable.Empty;

    /// <summary>
    ///     True adds the built-in file system baseline (AB#6467) to <see cref="Table" />, like the production
    ///     resolver does for a tenant with System.Files. Tests reset it in a finally block.
    /// </summary>
    public bool Baseline { get; set; }

    public Task<Meshmakers.Octo.Runtime.Contracts.DataPermissions.RtDataPolicyTable> GetPolicyTableAsync(
        Meshmakers.Octo.Runtime.Contracts.Repositories.IRuntimeRepository runtimeRepository) =>
        Task.FromResult(Baseline
            ? Meshmakers.Octo.Backend.AssetRepositoryServices.Services.Files.FileSystemPermissionBaseline.Apply(Table)
            : Table);

    public void Invalidate(string tenantId)
    {
    }
}
