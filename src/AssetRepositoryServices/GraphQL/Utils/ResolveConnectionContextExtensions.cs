using System.Diagnostics.CodeAnalysis;
using GraphQL;
using GraphQL.Builders;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.BlueprintLock;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.RequestHandling;
using Meshmakers.Octo.Backend.AssetRepositoryServices.ReleasedDocuments;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.CrateDb;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

internal static class ResolveConnectionContextExtensions
{
    internal static ICkCacheService GetCkCacheService(this IResolveFieldContext context)
    {
        var ckCacheService = context.RequestServices?.GetRequiredService<ICkCacheService>();
        if (ckCacheService == null)
        {
            throw AssetRepositoryException.ServiceNotRegistered(typeof(ICkCacheService));
        }

        return ckCacheService;
    }

    internal static IStreamDataDatabaseClient GetStreamDataDatabaseClient(this IResolveFieldContext context)
    {
        var streamDataDatabaseClient = context.RequestServices?.GetRequiredService<IStreamDataDatabaseClient>();
        if (streamDataDatabaseClient == null)
        {
            throw AssetRepositoryException.ServiceNotRegistered(typeof(IStreamDataDatabaseClient));
        }

        return streamDataDatabaseClient;
    }

    /// <summary>
    ///     True when the selection set of the field selects <paramref name="fieldName" /> (directly or through a
    ///     fragment). Used to run expensive parts of a resolver (the count of an interface query) only when asked for.
    /// </summary>
    internal static bool IsFieldSelected(this IResolveFieldContext context, string fieldName)
    {
        // The keys of SubFields are response keys (aliases); the field name is on the AST node.
        return context.SubFields?.Values.Any(f => f.Field.Name.Value == fieldName) == true;
    }

    /// <summary>
    ///     True when a connection field selects <c>totalCount</c> and nothing that needs the entities themselves
    ///     (AB#8895): no <c>items</c>, <c>edges</c>, <c>pageInfo</c>, <c>aggregation</c> or <c>fieldAggregations</c>;
    ///     <c>__typename</c> is allowed. Aliases and fragments are resolved through the AST field names. Such a
    ///     selection is answered with a server-side count that loads no document.
    /// </summary>
    internal static bool IsTotalCountOnlySelected(this IResolveFieldContext context)
    {
        var subFields = context.SubFields;
        if (subFields == null)
        {
            return false;
        }

        var totalCountSelected = false;
        foreach (var (field, _) in subFields.Values)
        {
            if (field.Name.Value == TotalCountFieldName)
            {
                totalCountSelected = true;
            }
            else if (field.Name.Value != TypeNameFieldName)
            {
                return false;
            }
        }

        return totalCountSelected;
    }

    /// <summary>
    ///     True when a connection field selects nothing that needs the entities themselves - only <c>totalCount</c>,
    ///     <c>pageInfo</c> and <c>__typename</c>, also <c>__typename</c> alone: no <c>items</c>, <c>edges</c>,
    ///     <c>nodes</c>, <c>aggregation</c> or <c>fieldAggregations</c>. Such a selection loads no entity, so the
    ///     query guard rightly treats it as bounded. <c>totalCount</c> and <c>pageInfo</c> are answered from the total
    ///     alone: the cursors of this connection are offsets, so <c>pageInfo</c> (including <c>startCursor</c> and
    ///     <c>endCursor</c>) follows from the total and the paging arguments
    ///     (<see cref="ConnectionUtils.ToCountOnlyOctoConnection{TSource, TParent}" />).
    /// </summary>
    internal static bool IsCountOrPageInfoOnlySelected(this IResolveFieldContext context)
    {
        var subFields = context.SubFields;
        if (subFields == null)
        {
            return false;
        }

        foreach (var (field, _) in subFields.Values)
        {
            if (field.Name.Value != TotalCountFieldName && field.Name.Value != PageInfoFieldName &&
                field.Name.Value != TypeNameFieldName)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     The page size a nested association connection asks the repository for: 0 - the repository's
    ///     count-only form, which loads no target document - when the selection is <c>totalCount</c> and/or
    ///     <c>pageInfo</c> alone (<see cref="IsCountOrPageInfoOnlySelected" />), whatever <c>first</c> says; otherwise
    ///     <c>first</c>. So <c>first: 0</c>, a larger <c>first</c> and an omitted <c>first</c> load no target for such a
    ///     selection. Answer such a result with <see cref="ConnectionUtils.ToCountOnlyOctoConnection{TSource, TParent}" />.
    /// </summary>
    internal static int? GetAssociationTake(this IResolveConnectionContext context)
    {
        return context.IsCountOrPageInfoOnlySelected() ? 0 : context.First;
    }

    /// <summary>
    ///     True when a connection field needs the total number of matching entities (AB#8896): it selects
    ///     <c>totalCount</c> or <c>pageInfo</c> (whose <c>hasNextPage</c> is computed from the total), or it pages from
    ///     the end with <c>last</c>/<c>before</c> (the edge range is computed from the total). Aliases and fragments
    ///     are resolved through the AST field names. Otherwise a paged item query runs no count.
    /// </summary>
    internal static bool IsTotalCountNeeded<TSource>(this IResolveConnectionContext<TSource> context)
    {
        return context.IsFieldSelected(TotalCountFieldName) || context.IsFieldSelected(PageInfoFieldName) ||
               context.Last != null || context.Before != null;
    }

    private const string TotalCountFieldName = "totalCount";
    private const string PageInfoFieldName = "pageInfo";
    private const string TypeNameFieldName = "__typename";

    internal static IOctoSessionAccessor GetSessionAccessor(this IResolveFieldContext context)
    {
        var sessionAccessor = context.RequestServices?.GetRequiredService<IOctoSessionAccessor>();
        if (sessionAccessor?.Session == null)
        {
            throw AssetRepositoryException.SessionUnavailable();
        }

        return sessionAccessor;
    }

    internal static T GetMetadataValue<T>(this IResolveFieldContext context, string name)
    {
        if (!context.FieldDefinition.Metadata.TryGetValue(Statics.CkId, out var valueString))
        {
            throw AssetRepositoryException.CkIdMetadataMissing(name);
        }

        if (valueString is not T value)
        {
            throw AssetRepositoryException.CkIdMetadataInvalidType(name, typeof(T));
        }

        return value;
    }

    internal static object? HandleException(this IResolveFieldContext context, Exception exception)
    {
        // AB#8228: a MongoDB authentication failure (the tenant's user was dropped or re-created under this running
        // process) evicts the tenant's stale pooled clients so the next request recovers without a restart.
        _ = GraphQlTenantPoolEviction.EvictInBackground(context, exception);

        if (RuntimeQueryTimeoutError.TryFind(exception, out var runtimeQueryTimeout))
        {
            // A runtime query MongoDB stopped at its time limit: the coded error ASSET1008, logged once as a warning.
            context.Errors.Add(RuntimeQueryTimeoutError.CreateGraphQlError(runtimeQueryTimeout,
                context.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(RuntimeQueryTimeoutError.LogCategory)));
        }
        else if (RuntimeAggregationLimitError.TryFind(exception, out var aggregationLimit))
        {
            // AB#8917: an aggregation above RuntimeQueryGuard:MaxAggregationEntityCount / MaxGroups in Enforce: ASSET1009.
            context.Errors.Add(RuntimeAggregationLimitError.CreateGraphQlError(aggregationLimit,
                context.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(typeof(RuntimeAggregationLimitError))));
        }
        else if (exception is StreamDataReadRoleRequiredException streamDataReadRoleRequired)
        {
            // AB#8559: the stable code of the stream-data read role requirement (Enforce mode).
            context.Errors.Add(new ExecutionError(streamDataReadRoleRequired.Message, streamDataReadRoleRequired)
                { Code = AssetRepositoryServiceConstants.StreamDataReadRoleRequiredCode });
        }
        else if (ReleasedDocumentError.TryCreateGraphQlError(exception, out var releasedDocumentError))
        {
            // Before the PersistenceException branch: the engine's released-document refusals derive from it but answer
            // their own stable code (RELEASED_DOCUMENT_LOCKED, STORNO_REFUSED, DOCUMENT_AUDIT_ENTRY_APPEND_ONLY).
            context.Errors.Add(releasedDocumentError);
        }
        else if (TryCreateSecretNotQueryableError(exception, out var secretError))
        {
            // Before the PersistenceException branch: the exception derives from it but has its own code.
            context.Errors.Add(secretError);
        }
        else if (TryCreateAttributeAccessError(exception, out var accessError))
        {
            context.Errors.Add(accessError);
        }
        else if (exception is Services.Files.FileSystemException fileSystemException)
        {
            // AB#6171: file system rules answer their stable code (NAME_CONFLICT, PROTECTED_ROOT, …).
            context.Errors.Add(new ExecutionError(fileSystemException.Message, fileSystemException)
                { Code = fileSystemException.Code });
        }
        else if (exception is SecretEncryptionNotConfiguredException secretEncryptionNotConfigured)
        {
            // The message names the missing configuration only; it never carries a value.
            context.Errors.Add(new ExecutionError(secretEncryptionNotConfigured.Message, secretEncryptionNotConfigured)
                { Code = Statics.GraphQlSecretEncryptionNotConfigured });
        }
        else if (exception is BlueprintLockedException blueprintLockedException)
        {
            context.Errors.Add(CreateBlueprintLockedError(blueprintLockedException));
        }
        else if (exception is RuntimeRepositoryException lockRepositoryException &&
                 BlueprintLockError.TryCreateException(lockRepositoryException.OperationResult, out var lockException))
        {
            // Before the generic RuntimeRepositoryException branch: the same refusal, raised by ThrowIfOperationResultError.
            context.Errors.Add(CreateBlueprintLockedError(lockException));
        }
        else if (exception is CkCacheException ckCacheException)
        {
            context.Errors.Add(new ExecutionError(ckCacheException.Message, ckCacheException)
                { Code = Statics.GraphQlErrorCache });
        }
        else if (exception is CkModelException ckModelException)
        {
            var error =new ExecutionError(ckModelException.Message, ckModelException)
            {
                Code = Statics.GraphQlCkModelUpdateError,
                Extensions = new Dictionary<string, object?>()
            };

            List<AssetRepositoryException.DetailMessage> details = new();
            var innerException = ckModelException.InnerException;
            while (innerException != null)
            {
                var detailMessage = new AssetRepositoryException.DetailMessage
                {
                    Message = $"{innerException.Message}"
                };
                details.Add(detailMessage);
                innerException = innerException.InnerException;
            }
            error.Extensions[Statics.GraphQlDetails] = details;

            context.Errors.Add(error);

        }
        else if (exception is RuntimeRepositoryException runtimeRepositoryException)
        {
            var operationResult = runtimeRepositoryException.OperationResult;
            var error = new ExecutionError("Execution was aborted due to an error. Please check the details.",
                runtimeRepositoryException)
            {
                // The engine's refusal of a deploy-deciding communication type by its replacement writer set (message
                // 179) keeps the stable code of the communication controller's REST 403; the details name the roles.
                Code = CommunicationWriteAuthorization.IsCommunicationWriterRefusal(operationResult)
                    ? CommunicationWriteAuthorization.RoleRequiredErrorCode
                    : Statics.GraphQlModelValidationErrors,
                Extensions = new Dictionary<string, object?>()
            };

            if (operationResult.HasErrors || operationResult.HasFatalErrors)
            {
                List<AssetRepositoryException.DetailMessage> details = new();
                foreach (var message in operationResult.Messages)
                {
                    var detailMessage = new AssetRepositoryException.DetailMessage
                    {
                        Message = $"{message.MessageNumber}: {message.MessageText}"
                    };
                    details.Add(detailMessage);
                }
                error.Extensions[Statics.GraphQlDetails] = details;
            }

            context.Errors.Add(error);
        }
        else if (exception is AssetRepositoryException assetRepositoryException)
        {
            var error = new ExecutionError(assetRepositoryException.Message,
                assetRepositoryException)
            {
                Code = Statics.GraphQlModelValidationErrors,
                Extensions = new Dictionary<string, object?>()
            };

            error.Extensions[Statics.GraphQlDetails] = assetRepositoryException.Details;
            context.Errors.Add(error);
        }
        else if (exception is InterfaceQueryException interfaceQueryException)
        {
            // AB#6932: before the PersistenceException branch (the exception derives from it).
            context.Errors.Add(CreateInterfaceQueryError(interfaceQueryException));
        }
        else if (exception is QueryArgumentException argumentException)
        {
            context.Errors.Add(new ExecutionError(argumentException.Message, argumentException)
            {
                Code = Statics.GraphQlInvalidArgument,
                Extensions = new Dictionary<string, object?> { ["argument"] = argumentException.Argument }
            });
        }
        else if (exception is PersistenceException persistenceException)
        {
            context.Errors.Add(new ExecutionError(persistenceException.Message, persistenceException)
                { Code = Statics.GraphQlErrorDataStore });
        }
        else if (exception is Meshmakers.Octo.Runtime.Contracts.StreamData.StreamDataException streamDataException)
        {
            HandleStreamDataException(context, streamDataException);
        }
        else if (exception is CkEnumValueNotFoundException ckEnumValueNotFoundException)
        {
            // AB#4391: an invalid enum value supplied to a mutation is a client input error — surface
            // its message instead of masking it as a generic "An error occurred".
            context.Errors.Add(new ExecutionError(ckEnumValueNotFoundException.Message, ckEnumValueNotFoundException)
                { Code = Statics.GraphQlModelValidationErrors });
        }
        else if (exception is OctoGraphQLException octoGraphQLException)
        {
            context.Errors.Add(new ExecutionError(octoGraphQLException.Message, octoGraphQLException)
                { Code = Statics.GraphQlModelValidationErrors });
        }
        else
        {
            context.Errors.Add(new ExecutionError("An error occurred", exception)
                { Code = Statics.GraphQlErrorCommon });
        }

        return null;
    }

    /// <summary>
    ///     AB#6385: the stable blueprint-lock error — code <c>BLUEPRINT_LOCKED</c>, with the engine message number, the first
    ///     offender's <c>ckTypeId</c>, <c>rtId</c> and <c>reason</c>, and <c>items</c> for every refused entity. The
    ///     entity values are never part of it.
    /// </summary>
    internal static ExecutionError CreateBlueprintLockedError(BlueprintLockedException exception)
    {
        var first = exception.First;
        return new ExecutionError(exception.Message, exception)
        {
            Code = Statics.GraphQlBlueprintLocked,
            Extensions = new Dictionary<string, object?>
            {
                ["messageNumber"] = BlueprintLockError.MessageNumber,
                ["ckTypeId"] = first.CkTypeId,
                ["rtId"] = first.RtId,
                ["reason"] = first.Reason.ToString(),
                ["items"] = exception.Offenders
                    .Select(o => new Dictionary<string, object?>
                    {
                        ["ckTypeId"] = o.CkTypeId,
                        ["rtId"] = o.RtId,
                        ["reason"] = o.Reason.ToString()
                    })
                    .ToList(),
                [Statics.GraphQlDetails] = exception.Details
            }
        };
    }

    /// <summary>
    ///     AB#6932: the stable error of a refused interface query - code <c>INTERFACE_QUERY_REFUSED</c> with the engine
    ///     message number (7019), the reason token and the parameters, passed through unchanged (no per-reason mapping
    ///     table). Clients read the extensions, never the message text.
    /// </summary>
    internal static ExecutionError CreateInterfaceQueryError(InterfaceQueryException exception)
    {
        return new ExecutionError(exception.Message, exception)
        {
            Code = Statics.GraphQlInterfaceQuery,
            Extensions = new Dictionary<string, object?>
            {
                ["messageNumber"] = exception.MessageNumber,
                ["reason"] = exception.Reason,
                ["parameters"] = exception.Parameters.ToDictionary(p => p.Key, p => (object?)p.Value)
            }
        };
    }

    /// <summary>
    ///     CK v2 (AB#5668): maps <see cref="HiddenAttributeAccessException" /> (possibly wrapped) to
    ///     <c>ATTRIBUTE_NOT_WRITABLE</c> / <c>ATTRIBUTE_NOT_QUERYABLE</c>. The message names the attribute only.
    /// </summary>
    internal static bool TryCreateAttributeAccessError(Exception? exception,
        [NotNullWhen(true)] out ExecutionError? error)
    {
        var current = exception;
        while (current != null && current is not HiddenAttributeAccessException)
        {
            current = current.InnerException;
        }

        if (current is not HiddenAttributeAccessException accessException)
        {
            error = null;
            return false;
        }

        error = new ExecutionError(accessException.Message, accessException)
        {
            Code = accessException.Code,
            Extensions = new Dictionary<string, object?>
            {
                ["attributePath"] = accessException.AttributePath,
                ["operation"] = accessException.Operation
            }
        };
        if (accessException.Reason != null)
        {
            error.Extensions["reason"] = accessException.Reason;
        }

        return true;
    }

    /// <summary>
    ///     AB#5528: maps <see cref="SecretAttributeNotQueryableException" /> (thrown by the GraphQL guard or the
    ///     repository, possibly wrapped) to the stable error code <c>SecretAttributeNotQueryable</c> with the
    ///     attribute path and the refused operation as extensions. The message names the path, never a value.
    /// </summary>
    internal static bool TryCreateSecretNotQueryableError(Exception? exception,
        [NotNullWhen(true)] out ExecutionError? error)
    {
        var current = exception;
        while (current != null && current is not SecretAttributeNotQueryableException)
        {
            current = current.InnerException;
        }

        if (current is not SecretAttributeNotQueryableException secretException)
        {
            error = null;
            return false;
        }

        error = new ExecutionError(secretException.Message, secretException)
        {
            Code = Statics.GraphQlSecretAttributeNotQueryable,
            Extensions = new Dictionary<string, object?>
            {
                ["attributePath"] = secretException.AttributePath,
                ["operation"] = secretException.Operation
            }
        };
        return true;
    }

    private static void HandleStreamDataException(
        IResolveFieldContext context,
        Meshmakers.Octo.Runtime.Contracts.StreamData.StreamDataException ex)
    {
        var code = ex switch
        {
            ArchiveNotFoundException => Statics.GraphQlErrorStreamDataArchiveNotFound,
            ArchiveNotActivatedException => Statics.GraphQlErrorStreamDataArchiveNotActivated,
            InvalidArchiveStateTransitionException => Statics.GraphQlErrorStreamDataInvalidTransition,
            ArchiveSchemaImmutableException or RollupSchemaImmutableException => Statics.GraphQlErrorStreamDataSchemaImmutable,
            ArchivePathInvalidException => Statics.GraphQlErrorStreamDataPathInvalid,
            ArchiveActivationFailedException => Statics.GraphQlErrorStreamDataActivationFailed,
            _ => Statics.GraphQlErrorStreamData,
        };

        var error = new ExecutionError(ex.Message, ex)
        {
            Code = code,
            Extensions = new Dictionary<string, object?>(),
        };
        if (ex.ArchiveRtId.HasValue)
        {
            error.Extensions["archiveRtId"] = ex.ArchiveRtId.Value.ToString();
        }
        if (ex is ArchiveNotActivatedException notActivated)
        {
            error.Extensions["actualStatus"] = notActivated.ActualStatus.ToString();
        }
        else if (ex is InvalidArchiveStateTransitionException invalidTransition)
        {
            error.Extensions["fromStatus"] = invalidTransition.FromStatus.ToString();
            error.Extensions["attemptedTransition"] = invalidTransition.AttemptedTransition;
        }
        else if (ex is ArchivePathInvalidException pathInvalid)
        {
            error.Extensions["path"] = pathInvalid.Path;
        }

        context.Errors.Add(error);
    }

    /// <summary>
    ///     The file system rules of the generic mutations (AB#6171). Resolved from the request services; there is no
    ///     fallback instance, because a guard without <see cref="Services.Files.FileSystemAccess" /> would skip the
    ///     up-front permission checks (AB#6467).
    /// </summary>
    internal static Services.Files.FileSystemMutationGuard GetFileSystemMutationGuard(this IResolveFieldContext context)
    {
        return context.RequestServices?.GetRequiredService<Services.Files.FileSystemMutationGuard>()
               ?? throw new InvalidOperationException(
                   "The file system mutation guard needs the request services of the GraphQL execution.");
    }

    internal static void ValidateOperationResult(OperationResult operationResult)
    {
        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            if (BlueprintLockError.TryCreateException(operationResult, out var blueprintLockedException))
            {
                throw blueprintLockedException;
            }

            throw AssetRepositoryException.OperationResultErrors(operationResult);
        }
    }

    internal static int? GetOffset<TEntity>(this IResolveConnectionContext<TEntity> ctx)
    {
        int? offset = null;
        if (!string.IsNullOrEmpty(ctx.After))
        {
            offset = ConnectionUtils.CursorToOffset(ctx.After) + 1;
        }

        return offset;
    }

    internal static bool TryGetArgument<TType>(this IResolveFieldContext context, string name,
        [NotNullWhen(true)] out TType? value)
    {
        return TryGetArgument(context, name, default, out value);
    }

    internal static bool TryGetArgument<TType>(this IResolveFieldContext context, string name, TType defaultValue,
        [NotNullWhen(true)] out TType value)
    {
        if (context.HasArgument(name))
        {
            value = context.GetArgument<TType>(name);
            if (value != null)
            {
                return true;
            }
        }

        value = defaultValue;
        return false;
    }

    /// <summary>
    ///     Reads the query option arguments of the field (options, searchFilter, fieldFilter, sortOrder, aggregations,
    ///     geoNear) and applies them to <paramref name="operation" />, or to new options when it is null. The options
    ///     are changed in place and returned.
    /// </summary>
    /// <remarks>
    ///     Options a parent field resolver hands to its child fields must never be passed here as
    ///     <paramref name="operation" />: sibling fields (rows, aggregations, aliases) would all write into one object
    ///     and leak their filters, aggregations and attribute selections into each other's reads (AB#11212). Such a
    ///     parent keeps the result of <see cref="ReadQueryOptionsArguments" /> and every child builds its own options
    ///     from it.
    /// </remarks>
    internal static RtEntityQueryOptions GetQueryOptions(this IResolveFieldContext ctx,
        RtEntityQueryOptions? operation = null)
    {
        return ctx.ReadQueryOptionsArguments().ApplyTo(operation ?? RtEntityQueryOptions.Create());
    }

    /// <summary>
    ///     Reads the query option arguments of the field into an immutable value that can build any number of
    ///     independent <see cref="RtEntityQueryOptions" /> (<see cref="QueryOptionsArguments.ApplyTo" />).
    /// </summary>
    internal static QueryOptionsArguments ReadQueryOptionsArguments(this IResolveFieldContext ctx)
    {
        ctx.TryGetArgument(Statics.OptionsArg, out GlobalQueryOptionsDto? globalOptions);
        ctx.TryGetArgument(Statics.SearchFilterArg, out SearchFilterDto? searchFilter);
        ctx.TryGetArgument(Statics.FieldFilterArg, out IEnumerable<FieldFilterDto>? fieldFilters);
        ctx.TryGetArgument(Statics.SortOrderArg, out IEnumerable<SortDto>? sortOrders);
        ctx.TryGetArgument(Statics.AggregationsArg, out ResultAggregationInputDto? aggregations);
        ctx.TryGetArgument(Statics.GeoNearFilterArg, out NearGeospatialFilterDto? geoNear);
        return new QueryOptionsArguments(globalOptions, searchFilter, fieldFilters?.ToList(), sortOrders?.ToList(),
            aggregations, geoNear);
    }

    /// <summary>
    ///     The query option arguments of one field, read once by <see cref="ReadQueryOptionsArguments" />.
    /// </summary>
    internal sealed record QueryOptionsArguments(
        GlobalQueryOptionsDto? GlobalOptions,
        SearchFilterDto? SearchFilter,
        IReadOnlyList<FieldFilterDto>? FieldFilters,
        IReadOnlyList<SortDto>? Sorts,
        ResultAggregationInputDto? Aggregations,
        NearGeospatialFilterDto? GeoNear)
    {
        /// <summary>
        ///     Applies the arguments to <paramref name="queryOptions" /> (changed in place) and returns it.
        /// </summary>
        internal RtEntityQueryOptions ApplyTo(RtEntityQueryOptions queryOptions)
        {
            if (GlobalOptions is { } queryOptionsDto)
            {
                queryOptions.Global(queryOptionsDto.IncludeArchivedEntities ?? false);
            }

            if (SearchFilter is { } filterDto)
            {
                var language = filterDto.Language ?? "en";
                queryOptions = queryOptions.UseLanguage(language);
                if (filterDto.Type == null || filterDto.Type == SearchFilterTypesDto.TextSearch)
                {
                    ArgumentValidation.ValidateString(nameof(filterDto.Language), language);

                    if (filterDto.SearchTerm != null)
                    {
                        queryOptions = queryOptions.TextSearch(filterDto.SearchTerm);
                    }
                }
                else if (filterDto.AttributePaths != null && filterDto.SearchTerm != null)
                {
                    queryOptions =
                        queryOptions.AttributeSearch(filterDto.AttributePaths, filterDto.SearchTerm);
                }
            }

            if (FieldFilters is { } fieldFilterDtoList)
            {
                foreach (var fieldFilterDto in fieldFilterDtoList)
                {
                    queryOptions = queryOptions.FieldFilter(fieldFilterDto.AttributePath,
                        fieldFilterDto.Operator.ToFieldFilterOperator(), fieldFilterDto.ComparisonValue);
                }
            }

            if (Sorts is { } sortDtos)
            {
                foreach (var sortDto in sortDtos)
                {
                    queryOptions = queryOptions.SortOrder(sortDto.AttributePath,
                        (SortOrders)sortDto.SortOrder);
                }
            }

            if (Aggregations is { } resultAggregationInputDto)
            {
                GetFieldAggregation(resultAggregationInputDto.GroupBy, queryOptions);

                var aggregateResult = queryOptions.AggregateResult();
                if (resultAggregationInputDto.CountAttributePaths != null)
                {
                    aggregateResult.CountAttributePaths(resultAggregationInputDto.CountAttributePaths.ToArray());
                }

                if (resultAggregationInputDto.MaxValueAttributePaths != null)
                {
                    aggregateResult.MaxAttributePaths(resultAggregationInputDto.MaxValueAttributePaths.ToArray());
                }

                if (resultAggregationInputDto.MinValueAttributePaths != null)
                {
                    aggregateResult.MinAttributePaths(resultAggregationInputDto.MinValueAttributePaths.ToArray());
                }

                if (resultAggregationInputDto.AvgAttributePaths != null)
                {
                    aggregateResult.AvgAttributePaths(resultAggregationInputDto.AvgAttributePaths.ToArray());
                }

                if (resultAggregationInputDto.SumAttributePaths != null)
                {
                    aggregateResult.SumAttributePaths(resultAggregationInputDto.SumAttributePaths.ToArray());
                }
            }

            if (GeoNear is { } nearGeospatialFilterDto)
            {
                var point = new Point(new Position(nearGeospatialFilterDto.Point.Coordinates.Latitude,
                    nearGeospatialFilterDto.Point.Coordinates.Longitude));
                queryOptions.NearGeospatialFilter(nearGeospatialFilterDto.AttributeName, point,
                    nearGeospatialFilterDto.MinDistance, nearGeospatialFilterDto.MaxDistance);
            }

            return queryOptions;
        }
    }

    private static void GetFieldAggregation(FieldGroupByAggregationInputDto? fieldAggregationInputDto,
        RtEntityQueryOptions queryOptions)
    {
        if (fieldAggregationInputDto != null)
        {
            var aggregateFieldGroupBy =
                queryOptions.AggregateFieldGroupBy(fieldAggregationInputDto.GroupByAttributePaths.ToArray());

            aggregateFieldGroupBy.ResolveEnumValuesToNames = fieldAggregationInputDto.ResolveEnumValuesToNames;

            if (fieldAggregationInputDto.CountAttributePaths != null)
            {
                aggregateFieldGroupBy.CountAttributePaths(fieldAggregationInputDto.CountAttributePaths.ToArray());
            }

            if (fieldAggregationInputDto.MaxValueAttributePaths != null)
            {
                aggregateFieldGroupBy.MaxAttributePaths(fieldAggregationInputDto.MaxValueAttributePaths.ToArray());
            }

            if (fieldAggregationInputDto.MinValueAttributePaths != null)
            {
                aggregateFieldGroupBy.MinAttributePaths(fieldAggregationInputDto.MinValueAttributePaths.ToArray());
            }

            if (fieldAggregationInputDto.AvgAttributePaths != null)
            {
                aggregateFieldGroupBy.AvgAttributePaths(fieldAggregationInputDto.AvgAttributePaths.ToArray());
            }

            if (fieldAggregationInputDto.SumAttributePaths != null)
            {
                aggregateFieldGroupBy.SumAttributePaths(fieldAggregationInputDto.SumAttributePaths.ToArray());
            }
        }
    }
}