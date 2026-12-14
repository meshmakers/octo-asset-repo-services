using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.AssetRepositoryServices.DataTransferObjects.CkModelCatalog;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.Services.CkModelValidation;

/// <summary>
///     Validates a CK model draft against the models installed in a tenant without importing it (AB#8492).
/// </summary>
public interface ICkModelDraftValidator
{
    /// <summary>
    ///     Validates the uploaded draft: a zip of the source <c>ConstructionKit/</c> folder (compiled here with the engine's
    ///     compiler, dependencies from the configured catalogs) or a compiled model (json, yaml or a zip of one, read like
    ///     <c>ImportCk</c> reads it). The compiled model is then checked against the tenant with the import's own checks
    ///     (<see cref="ITenantContext.ValidateCkModelAsync" />) and, when it has no error, with the tenant upgrade guard.
    ///     Nothing is imported, cached, queued or written. Never throws for a bad draft: every finding is in the result.
    /// </summary>
    Task<CkModelValidationResponseDto> ValidateAsync(string tenantId, Stream upload, string fileName,
        string? contentType, CancellationToken cancellationToken);

    /// <summary>
    ///     Compiles the upload when it is a source draft: a zip (by content type, <c>.zip</c> name or zip header) that holds
    ///     <c>ckModel.yaml</c>. Same extraction (entry, size and path limits) and the same compiler call as
    ///     <see cref="ValidateAsync" />, so <c>Models/ImportCk</c> imports exactly the model <c>Models/ValidateCk</c> judged.
    ///     Returns <c>null</c> when the upload is no source draft (a compiled model, or not a readable zip): the caller reads
    ///     it as a compiled model. Otherwise the compiled model, or no model with the compile findings in
    ///     <see cref="CkModelSourceCompilation.Findings" /> (file relative to <c>ConstructionKit/</c>, no server path).
    ///     The tenant checks and the upgrade guard are not part of it.
    /// </summary>
    Task<CkModelSourceCompilation?> TryCompileSourceAsync(byte[] upload, string fileName, string? contentType,
        CancellationToken cancellationToken);
}

/// <summary>
///     Result of <see cref="ICkModelDraftValidator.TryCompileSourceAsync" />: the compiled model (<c>null</c> when the
///     draft has compile errors) and the findings in the shape <c>Models/ValidateCk</c> reports them.
/// </summary>
public sealed record CkModelSourceCompilation(CkCompiledModelRoot? Model, CkModelValidationResponseDto Findings);

/// <inheritdoc />
public sealed class CkModelDraftValidator(
    ICompilerService compilerService,
    ICkSerializer ckSerializer,
    ISystemContext systemContext,
    ICkModelLibraryStatusService libraryStatusService,
    ILogger<CkModelDraftValidator> logger) : ICkModelDraftValidator
{
    /// <summary>Name of the model file that marks the root of a source <c>ConstructionKit/</c> folder.</summary>
    public const string CkModelFileName = "ckModel.yaml";

    /// <summary>Most entries a source zip may have.</summary>
    public const int MaxZipEntries = 2_000;

    /// <summary>Most bytes a source zip may unpack to.</summary>
    public const long MaxUnpackedBytes = 50L * 1024 * 1024;

    /// <summary>
    ///     Message number of a draft that cannot be read at all (not a zip, unsafe entry, too large, no model):
    ///     CkModelDraftUnreadable of the construction kit engine message catalog.
    /// </summary>
    public const int UnreadableDraftNumber = 147;

    /// <summary>
    ///     Message number of a draft whose dependencies cannot be resolved: CkModelDependencyNotResolvable of the
    ///     construction kit engine message catalog, the same number the engine's tenant validation uses.
    /// </summary>
    public const int DependencyNotResolvableNumber = 146;

    /// <summary>The parameter that carries the text of an unreadable-draft or dependency refusal.</summary>
    public const string DetailParameter = "detail";

    /// <summary>
    ///     Message number of a source draft that compiles to no type, record, enum or interface:
    ///     CkModelDraftDeclaresNoElements of the construction kit engine message catalog. Parameters <c>modelId</c> and
    ///     <c>detail</c>.
    /// </summary>
    public const int DeclaresNoElementsNumber = 176;

    /// <summary>
    ///     Message number of a YAML file of a source draft that the compiler does not read:
    ///     CkModelDraftFileNotRead of the construction kit engine message catalog. Parameters <c>file</c> (relative to
    ///     <c>ConstructionKit/</c>) and <c>detail</c>.
    /// </summary>
    public const int FileNotReadNumber = 177;

    /// <summary>
    ///     The folders the compiler reads element files from: <c>*.yaml</c> and <c>*.yml</c> directly inside,
    ///     case-sensitive.
    /// </summary>
    internal static readonly string[] ElementFolders =
        ["types", "records", "enums", "attributes", "associations", "interfaces"];

    private const string ElementFolderList =
        "types/, records/, enums/, attributes/, associations/ or interfaces/";

    /// <inheritdoc />
    public async Task<CkModelValidationResponseDto> ValidateAsync(string tenantId, Stream upload, string fileName,
        string? contentType, CancellationToken cancellationToken)
    {
        var response = new CkModelValidationResponseDto();

        // The upload is read more than once (zip probe, then source or compiled), so it is buffered.
        await using var buffer = new MemoryStream();
        await upload.CopyToAsync(buffer, cancellationToken);
        buffer.Position = 0;

        var isZip = CkModelFileReader.IsZip(contentType) ||
                    fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

        var mayBeSource = MayBeSourceZip(contentType, fileName, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));

        CkCompiledModelRoot? compiled;
        try
        {
            if (mayBeSource && TryFindSourceRoot(buffer, out var prefix))
            {
                response.SourceKind = CkModelValidationResponseDto.SourceKindSource;
                compiled = await CompileSourceZipAsync(buffer, prefix, fileName, response);
            }
            else
            {
                buffer.Position = 0;
                compiled = await CkModelFileReader.ReadCompiledModelAsync(ckSerializer, buffer, fileName, isZip);
                response.SourceKind = CkModelValidationResponseDto.SourceKindCompiled;
            }
        }
        catch (InvalidOperationException e)
        {
            response.Errors.Add(Unreadable(e.Message));
            compiled = null;
        }
        catch (InvalidDataException e)
        {
            response.Errors.Add(Unreadable($"The file '{fileName}' is not a readable zip archive: {e.Message}"));
            compiled = null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // e.g. a YAML syntax error in a compiled model: a finding about the draft, not a server error.
            response.Errors.Add(Unreadable($"The file '{fileName}' cannot be read as a CK model: {e.Message}"));
            compiled = null;
        }

        if (compiled != null)
        {
            response.ModelId = compiled.ModelId.FullName;

            // AB#8492: the tenant half - the same checks the import runs before it writes, read-only.
            var tenantContext = await systemContext.FindTenantContextAsync(tenantId);
            var tenantResult = await tenantContext.ValidateCkModelAsync(compiled);
            AddMessages(response, tenantResult, sourceRoot: null);

            if (response.Errors.Count == 0)
            {
                // Same guard the import applies (AB#6966): which installed models the draft would break.
                var blockers = await libraryStatusService.EvaluateFileImportBlockersAsync(tenantId, [compiled],
                    cancellationToken);
                response.Blockers = blockers.ToList();
                response.IsBlocked = response.Blockers.Count > 0;
            }
        }

        response.IsValid = response.Errors.Count == 0;
        logger.LogInformation(
            "CK model draft '{FileName}' ({SourceKind}, model {ModelId}) validated for tenant {TenantId}: {ErrorCount} error(s), {WarningCount} warning(s), {BlockerCount} blocker(s)",
            fileName, response.SourceKind ?? "unreadable", response.ModelId ?? "-", tenantId, response.Errors.Count,
            response.Warnings.Count, response.Blockers.Count);
        return response;
    }

    /// <inheritdoc />
    public async Task<CkModelSourceCompilation?> TryCompileSourceAsync(byte[] upload, string fileName,
        string? contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(upload);
        if (!MayBeSourceZip(contentType, fileName, upload))
        {
            return null;
        }

        using var buffer = new MemoryStream(upload, writable: false);
        string prefix;
        try
        {
            if (!TryFindSourceRoot(buffer, out prefix))
            {
                return null;
            }
        }
        catch (InvalidDataException)
        {
            // Not a readable zip: the compiled read reports it, exactly as it did before source drafts were accepted.
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var findings = new CkModelValidationResponseDto { SourceKind = CkModelValidationResponseDto.SourceKindSource };
        var compiled = await CompileSourceZipAsync(buffer, prefix, fileName, findings);
        findings.IsValid = compiled != null && findings.Errors.Count == 0;
        if (findings.IsValid)
        {
            findings.ModelId = compiled!.ModelId.FullName;
        }

        logger.LogInformation(
            "CK model source draft '{FileName}' compiled (model {ModelId}): {ErrorCount} error(s), {WarningCount} warning(s)",
            fileName, findings.ModelId ?? "-", findings.Errors.Count, findings.Warnings.Count);
        return new CkModelSourceCompilation(findings.IsValid ? compiled : null, findings);
    }

    /// <summary>
    ///     Extracts the source folder below <paramref name="prefix" /> into a fresh temp folder, compiles it and deletes the
    ///     folder again. Every finding (also an unreadable or unsafe zip) lands in <paramref name="response" /> without the
    ///     temp folder; returns the compiled model, or <c>null</c> when it did not compile. A compiled model can still
    ///     carry draft errors (<see cref="FileNotReadNumber" />, <see cref="DeclaresNoElementsNumber" />): the callers
    ///     judge by <see cref="CkModelValidationResponseDto.Errors" />. The one source path of
    ///     <see cref="ValidateAsync" /> and <see cref="TryCompileSourceAsync" />.
    /// </summary>
    private async Task<CkCompiledModelRoot?> CompileSourceZipAsync(Stream zip, string prefix, string fileName,
        CkModelValidationResponseDto response)
    {
        var sourceRoot = Path.Combine(Path.GetTempPath(), $"octo-ck-validate-{Guid.NewGuid():N}");
        try
        {
            ExtractSource(zip, prefix, sourceRoot);

            // The compiler skips every file it does not look for without a word, so a draft whose element
            // files are misplaced compiles to an empty model. Name each of them before the compile.
            var unread = FindUnreadYamlFiles(zip, prefix);
            foreach (var file in unread.Where(f => f.InsideRoot))
            {
                response.Errors.Add(FileNotRead(file));
            }

            var compiled = await CompileSourceAsync(sourceRoot, response);
            if (compiled != null && DeclaresNoElements(compiled))
            {
                response.Errors.Add(NoElements(compiled.ModelId.FullName, unread));
            }

            // The callers decide by the errors: TryCompileSourceAsync passes no model on, ValidateAsync still runs the
            // tenant checks so the draft's author sees every finding in one round.
            return compiled;
        }
        catch (InvalidOperationException e)
        {
            response.Errors.Add(Unreadable(StripRoot(e.Message, sourceRoot)));
        }
        catch (InvalidDataException e)
        {
            // Thrown while extracting (corrupt entry data), so the text may name the temp folder: strip it.
            response.Errors.Add(Unreadable(
                $"The file '{fileName}' is not a readable zip archive: {StripRoot(e.Message, sourceRoot)}"));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // An I/O failure while extracting (e.g. a duplicate zip entry) names the temp path: strip it.
            response.Errors.Add(Unreadable(
                $"The file '{fileName}' cannot be read as a CK model: {StripRoot(e.Message, sourceRoot)}"));
        }
        finally
        {
            TryDelete(sourceRoot);
        }

        return null;
    }

    private async Task<CkCompiledModelRoot?> CompileSourceAsync(string sourceRoot, CkModelValidationResponseDto response)
    {
        var operationResult = new OperationResult();
        CkCompiledModelRoot? compiled = null;
        try
        {
            compiled = await compilerService.CompileInMemoryAsync(sourceRoot, operationResult);
        }
        catch (CompilerException e)
        {
            // The messages are in the operation result; the exception only says that there were errors.
            if (!operationResult.HasErrors && !operationResult.HasFatalErrors)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, UnreadableDraftNumber,
                    e.Message, new Dictionary<string, string> { [DetailParameter] = e.Message }));
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A draft that the compiler cannot even parse (YAML syntax, wrong shape) is a finding, not a server error.
            // An unknown dependency is reported by the resolver as message 1 and then thrown: that is a dependency
            // finding, not an unreadable draft.
            var number = IsDependencyResolutionFailure(e, operationResult)
                ? DependencyNotResolvableNumber
                : UnreadableDraftNumber;
            var text = StripRoot(e.Message, sourceRoot);
            operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, number, text,
                new Dictionary<string, string> { [DetailParameter] = text }));
        }

        AddMessages(response, operationResult, sourceRoot);
        return operationResult.HasErrors || operationResult.HasFatalErrors ? null : compiled;
    }

    /// <summary>
    ///     The compiler's dependency resolver adds message <see cref="UnknownCkModelNumber" /> for every unknown dependency and
    ///     then throws a <see cref="ModelValidationException" /> that lists them.
    /// </summary>
    internal static bool IsDependencyResolutionFailure(Exception exception, OperationResult operationResult) =>
        exception is ModelValidationException &&
        operationResult.Messages.Any(m => m.MessageNumber == UnknownCkModelNumber);

    /// <summary>
    ///     True when the upload may be a source draft and is probed for <c>ckModel.yaml</c>: a zip by content type, by a
    ///     <c>.zip</c> name or by its zip header. The one rule of <see cref="ValidateAsync" /> and
    ///     <see cref="TryCompileSourceAsync" />; whether it is a source draft is decided by <c>ckModel.yaml</c> alone.
    /// </summary>
    internal static bool MayBeSourceZip(string? contentType, string fileName, ReadOnlySpan<byte> upload) =>
        CkModelFileReader.IsZip(contentType) ||
        fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
        CkModelFileReader.LooksLikeZip(upload);

    /// <summary>The folder inside the zip that holds <c>ckModel.yaml</c> (shallowest one), as an entry prefix.</summary>
    internal static bool TryFindSourceRoot(Stream zip, out string prefix)
    {
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var model = archive.Entries
            .Where(e => string.Equals(e.Name, CkModelFileName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.FullName.Count(c => c is '/' or '\\'))
            .FirstOrDefault();
        prefix = model == null ? string.Empty : model.FullName[..^model.Name.Length];
        return model != null;
    }

    /// <summary>
    ///     Extracts the entries below <paramref name="prefix" /> into <paramref name="targetRoot" />. Refuses absolute
    ///     paths, <c>..</c> segments, more than <see cref="MaxZipEntries" /> entries and more than
    ///     <see cref="MaxUnpackedBytes" /> bytes, so a draft can neither write outside the folder nor fill the disk.
    /// </summary>
    internal static void ExtractSource(Stream zip, string prefix, string targetRoot)
    {
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        if (archive.Entries.Count > MaxZipEntries)
        {
            throw new InvalidOperationException(
                $"The zip archive has {archive.Entries.Count} entries; at most {MaxZipEntries} are allowed.");
        }

        var root = Path.GetFullPath(targetRoot) + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(prefix.Replace('\\', '/'), StringComparison.Ordinal) || string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var relative = name[prefix.Length..];
            if (Path.IsPathRooted(relative) || relative.Split('/').Any(s => s == ".."))
            {
                throw new InvalidOperationException($"The zip entry '{entry.FullName}' is not allowed (path outside the folder).");
            }

            var target = Path.GetFullPath(Path.Combine(root, relative));
            if (!target.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"The zip entry '{entry.FullName}' is not allowed (path outside the folder).");
            }

            total += entry.Length;
            if (total > MaxUnpackedBytes)
            {
                throw new InvalidOperationException(
                    $"The CK model folder unpacks to more than {MaxUnpackedBytes / (1024 * 1024)} MB.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: false);
        }
    }

    private static void AddMessages(CkModelValidationResponseDto response, OperationResult result, string? sourceRoot)
    {
        foreach (var message in result.Messages)
        {
            var dto = ToDto(message, sourceRoot);
            var isError = message.MessageLevel is MessageLevel.Error or MessageLevel.FatalError;
            var list = isError ? response.Errors : response.Warnings;
            if (!list.Any(m => m.MessageNumber == dto.MessageNumber && m.Message == dto.Message && m.File == dto.File))
            {
                list.Add(dto);
            }
        }
    }

    internal static CkModelValidationMessageDto ToDto(OperationMessage message, string? sourceRoot) =>
        new()
        {
            MessageNumber = message.MessageNumber,
            Level = message.MessageLevel.ToString(),
            File = RelativeFile(message.Location, sourceRoot),
            ElementPath = ElementPath(message.Parameters),
            Message = sourceRoot == null ? message.MessageText : StripRoot(message.MessageText, sourceRoot),
            Parameters = message.Parameters.ToDictionary(p => p.Key,
                p => sourceRoot == null ? p.Value : RelativeParameter(p.Value, sourceRoot))
        };

    /// <summary>
    ///     A placeholder value without the server's temp folder: a path (e.g. <c>file</c> of message 110) becomes
    ///     relative to the draft's <c>ConstructionKit/</c> folder, any other text loses the temp root.
    /// </summary>
    internal static string RelativeParameter(string value, string sourceRoot)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return Path.IsPathRooted(value)
            ? RelativeFile(value, sourceRoot) ?? value
            : StripRoot(value, sourceRoot);
    }

    /// <summary>The draft-relative file of a message location; a server path never leaves the service.</summary>
    internal static string? RelativeFile(string? location, string? sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(location) || location == "-")
        {
            return null;
        }

        if (sourceRoot == null)
        {
            return Path.IsPathRooted(location) ? Path.GetFileName(location) : location;
        }

        var full = Path.GetFullPath(sourceRoot);
        var normalized = location.Replace('\\', '/').TrimEnd('/');
        var root = full.Replace('\\', '/').TrimEnd('/');
        if (normalized == root)
        {
            // The draft folder itself (e.g. message 1, unknown dependency): no file, and never the temp folder name.
            return null;
        }

        if (normalized.StartsWith(root + "/", StringComparison.Ordinal))
        {
            return normalized[(root.Length + 1)..];
        }

        // The same folder under another spelling (e.g. /private/var vs. /var on macOS): cut at the temp folder segment.
        var segment = "/" + Path.GetFileName(root);
        var index = normalized.IndexOf(segment, StringComparison.Ordinal);
        if (index >= 0)
        {
            var rest = normalized[(index + segment.Length)..];
            if (rest.Length == 0)
            {
                return null;
            }

            if (rest[0] == '/')
            {
                return rest[1..];
            }
        }

        return Path.IsPathRooted(location) ? Path.GetFileName(location) : location;
    }

    /// <summary>
    ///     The text without the server's temp folder: a path inside the draft becomes relative to it, the folder itself
    ///     becomes <c>.</c>. Matches every spelling of the folder (e.g. <c>/private/var</c> vs. <c>/var</c> on macOS) by its
    ///     unique folder name, so neither the server path nor the folder name leaves the service.
    /// </summary>
    internal static string StripRoot(string text, string sourceRoot)
    {
        var folderName = Path.GetFileName(Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, '/'));
        if (string.IsNullOrEmpty(folderName) || !text.Contains(folderName, StringComparison.Ordinal))
        {
            return text;
        }

        return Regex.Replace(text, $@"[^\s'""]*{Regex.Escape(folderName)}(?<sep>[/\\])?",
            m => m.Groups["sep"].Success ? string.Empty : ".");
    }

    private static readonly string[] ContainerKeys =
        ["ckTypeId", "ckRecordId", "ckEnumId", "ckInterfaceId", "ckElementId", "element", "originCkTypeId", "modelId"];

    private static readonly string[] MemberKeys =
        ["ckAttributeId", "attributeName", "attributePath", "roleId", "ckRoleId", "ckAssociationId", "methodId"];

    /// <summary>
    ///     The CK element a message is about, from its placeholder values: the container (type, record, enum, interface,
    ///     model) and, when present, the member (attribute, role, method) - e.g. <c>MyModel/Pump-1.FlowRate</c>.
    /// </summary>
    internal static string? ElementPath(IReadOnlyDictionary<string, string> parameters)
    {
        var container = ContainerKeys.Select(k => parameters.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        var member = MemberKeys.Select(k => parameters.GetValueOrDefault(k)).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        return (container, member) switch
        {
            (null, null) => null,
            (null, _) => member,
            (_, null) => container,
            _ => string.Create(CultureInfo.InvariantCulture, $"{container}.{member}")
        };
    }

    /// <summary>Number of UnknownCkModel in the construction kit engine message catalog.</summary>
    public const int UnknownCkModelNumber = 1;

    /// <summary>A YAML file of a source draft the compiler does not read, and why.</summary>
    /// <param name="File">
    ///     Relative to <c>ConstructionKit/</c> when <paramref name="InsideRoot" />, otherwise the zip entry name.
    /// </param>
    /// <param name="Reason">Why it is not read and where it belongs.</param>
    /// <param name="InsideRoot">True when the file lies in the folder of <c>ckModel.yaml</c>.</param>
    internal sealed record UnreadFile(string File, string Reason, bool InsideRoot);

    /// <summary>
    ///     The <c>.yaml</c>/<c>.yml</c> files of the zip that the compiler will not read. It reads
    ///     <c>ckModel.yaml</c> and the files ending exactly in <c>.yaml</c> or <c>.yml</c> directly inside
    ///     <see cref="ElementFolders" /> (folder names case-sensitive, as on the Linux server), and the migrations from
    ///     <c>migrations/</c>; everything else is skipped without a message. Not listed: files that are no YAML
    ///     (CHANGELOG.md, caches), everything below <c>migrations/</c>, and a compiled model at the top of the folder
    ///     (<c>ck-*.yaml</c> or <c>ck-*.yml</c>, written there by some builds). Files outside the folder of
    ///     <c>ckModel.yaml</c> are listed with <see cref="UnreadFile.InsideRoot" /> false.
    /// </summary>
    internal static IReadOnlyList<UnreadFile> FindUnreadYamlFiles(Stream zip, string prefix)
    {
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        var root = prefix.Replace('\\', '/');
        var result = new List<UnreadFile>();
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var extension = Path.GetExtension(name);
            if (string.IsNullOrEmpty(entry.Name) ||
                !(extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) ||
                  extension.Equals(".yml", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (IsArchiverMetadata(name.Split('/', StringSplitOptions.RemoveEmptyEntries)))
            {
                continue;
            }

            if (!name.StartsWith(root, StringComparison.Ordinal))
            {
                result.Add(new UnreadFile(name,
                    $"it lies outside the folder of {CkModelFileName}" +
                    (root.Length == 0 ? string.Empty : $" ('{root}')") +
                    "; name every file relative to that folder", InsideRoot: false));
                continue;
            }

            var relative = name[root.Length..];
            var reason = UnreadReason(relative);
            if (reason != null)
            {
                result.Add(new UnreadFile(relative, reason, InsideRoot: true));
            }
        }

        return result;
    }

    /// <summary>Why the compiler does not read <paramref name="relative" />, or null when it reads (or may skip) it.</summary>
    internal static string? UnreadReason(string relative)
    {
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments[0] == "migrations" || IsArchiverMetadata(segments))
        {
            return null;
        }

        var fileName = segments[^1];
        if (segments.Length == 1)
        {
            if (string.Equals(fileName, CkModelFileName, StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("ck-", StringComparison.OrdinalIgnoreCase))
            {
                // ckModel.yaml, or a compiled model at the top of the folder (build output, not a draft file).
                return null;
            }

            return $"files at the top of ConstructionKit/ are not read (only {CkModelFileName}); " +
                   $"put the elements into a .yaml file in {ElementFolderList}";
        }

        var folder = segments[0];
        if (ElementFolders.Contains(folder, StringComparer.Ordinal))
        {
            var target = $"{folder}/{Path.GetFileNameWithoutExtension(fileName)}.yaml";
            if (segments.Length > 2)
            {
                return $"subfolders of {folder}/ are not read; move it to '{target}'";
            }

            // The compiler lists '*.yaml' and '*.yml'; on the Linux server that match is case-sensitive.
            var extension = Path.GetExtension(fileName);
            return extension is ".yaml" or ".yml"
                ? null
                : $"only files ending in .yaml or .yml are read; rename it to '{target}'";
        }

        var known = ElementFolders.Append("migrations")
            .FirstOrDefault(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
        return known != null
            ? $"folder names are case-sensitive: '{folder}/' is not read, use '{known}/'"
            : $"the folder '{folder}/' is not read; element files belong directly in {ElementFolderList}";
    }

    /// <summary>
    ///     Metadata an archiver adds next to the real files, never part of the model: the <c>__MACOSX/</c> folder and
    ///     AppleDouble files (<c>._room.yaml</c>) of the macOS Finder's "Compress".
    /// </summary>
    internal static bool IsArchiverMetadata(IReadOnlyList<string> segments) =>
        segments[0] == "__MACOSX" || segments[^1].StartsWith("._", StringComparison.Ordinal);

    /// <summary>True when the compiled model has no type, record, enum or interface (attributes alone are no model).</summary>
    internal static bool DeclaresNoElements(CkCompiledModelRoot model) =>
        (model.Types?.Count ?? 0) == 0 && (model.Records?.Count ?? 0) == 0 &&
        (model.Enums?.Count ?? 0) == 0 && (model.Interfaces?.Count ?? 0) == 0;

    internal static CkModelValidationMessageDto FileNotRead(UnreadFile file)
    {
        var text = $"The file '{file.File}' of the CK model draft is not read by the compiler: {file.Reason}";
        return new CkModelValidationMessageDto
        {
            MessageNumber = FileNotReadNumber, Level = nameof(MessageLevel.Error), File = file.File,
            Message = text,
            Parameters = new Dictionary<string, string> { ["file"] = file.File, [DetailParameter] = file.Reason }
        };
    }

    internal static CkModelValidationMessageDto NoElements(string modelId, IReadOnlyList<UnreadFile> unread)
    {
        var detail = $"the compiler read no element file. Put each type into a .yaml file in types/ (e.g. types/room.yaml " +
                     $"with the top-level key 'types:'), records into records/, enums into enums/; only files directly " +
                     $"in {ElementFolderList} are read";
        if (unread.Count > 0)
        {
            const int shown = 10;
            detail += ". Files not read: " + string.Join(", ", unread.Take(shown).Select(f => f.File)) +
                      (unread.Count > shown ? $" and {unread.Count - shown} more" : string.Empty);
        }

        var text = $"The CK model draft '{modelId}' declares no type, record, enum or interface, so it would import " +
                   $"an empty model: {detail}";
        return new CkModelValidationMessageDto
        {
            MessageNumber = DeclaresNoElementsNumber, Level = nameof(MessageLevel.Error), ElementPath = modelId,
            Message = text,
            Parameters = new Dictionary<string, string> { ["modelId"] = modelId, [DetailParameter] = detail }
        };
    }

    private static CkModelValidationMessageDto Unreadable(string text) =>
        new()
        {
            MessageNumber = UnreadableDraftNumber, Level = nameof(MessageLevel.Error), Message = text,
            Parameters = new Dictionary<string, string> { [DetailParameter] = text }
        };

    private void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Temporary CK model draft folder could not be deleted: {Reason}", e.GetType().Name);
        }
    }
}
