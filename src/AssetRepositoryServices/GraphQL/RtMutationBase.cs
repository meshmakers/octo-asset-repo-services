using GraphQL.Types;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.Backend.AssetRepositoryServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

internal abstract class RtMutationBase : ObjectGraphType
{
    /// <summary>
    ///     Checks stored queries (AB#8049) and applies the changes; for file system mutations (AB#6171) the engine's data-permission denial becomes
    ///     the GraphQL error code FORBIDDEN without naming entities.
    /// </summary>
    protected static async Task ApplyChangesAsync(global::GraphQL.IResolveFieldContext context, ICkCacheService ckCacheService,
        ITenantRepository repository, IOctoSession session, List<EntityUpdateInfo<RtEntity>> entityUpdateInfos,
        List<AssociationUpdateInfo> associations, OperationResult operationResult, bool fileSystemMutation)
    {
        // AB#8049: a stored query may not filter, sort, select or group by a Hidden attribute (ATTRIBUTE_NOT_QUERYABLE).
        await StoredQueryWriteGuard.EnsureStoredQueriesAllowedAsync(ckCacheService, repository, session,
            entityUpdateInfos);
        // AB#8042: identity associations (role assignment, group membership, ...) are written only by the identity service.
        IdentityOwnedWriteGuard.EnsureAssociationsWritable(associations);

        if (!fileSystemMutation)
        {
            await repository.ApplyChangesAsync(session, entityUpdateInfos, associations, operationResult);
            ResolveConnectionContextExtensions.ValidateOperationResult(operationResult);
            return;
        }

        await Services.Files.FileSystemService.TranslateForbiddenAsync(async () =>
        {
            await repository.ApplyChangesAsync(session, entityUpdateInfos, associations, operationResult);
            Services.Files.FileSystemService.ThrowIfFailed(operationResult);
        }, "Access denied by data permissions.");
    }

    // isCreate: a ReadOnly attribute may be set once on create, never on update (AB#8047, the engine's
    // AttributeAccess.IsGenericallyWritable).
    protected async Task RtEntityFromInputObjectAsync(ICkCacheService ckCacheService, string tenantId,
        RtEntity rtEntity,
        RtEntityDto rtEntityDto,
        List<AssociationUpdateInfo> associations,
        bool isCreate)
    {
        var rtCkTypeId = rtEntity.CkTypeId ?? throw OctoGraphQLException.CkTypeIdUndefined();
        var ckTypeGraph = ckCacheService.GetRtCkType(tenantId, rtCkTypeId);

        rtEntity.RtWellKnownName = rtEntityDto.RtWellKnownName;

        if (rtEntityDto.Attributes != null)
        {
            foreach (var item in rtEntityDto.Attributes)
            {
                if (await TryHandleAttributeAsync(ckCacheService, tenantId, rtEntity, ckTypeGraph,
                        item.AttributeName.ToPascalCase(), item.Value, isCreate))
                {
                    continue;
                }

                if (TryHandleInboundAssoc(rtEntity, ckTypeGraph, item, associations))
                {
                    continue;
                }

                if (TryHandleOutboundAssoc(rtEntity, ckTypeGraph, item, associations))
                {
                    continue;
                }

                if (IsAssociationEntry(item))
                {
                    throw OctoGraphQLException.UnknownAssociationRole(item.AttributeName, rtCkTypeId.ToString(),
                        NavigationNamesOf(ckTypeGraph));
                }
            }
        }
    }

    private static bool IsAssociationEntry(RtEntityAttributeDto item)
    {
        return item.Value is IEnumerable<RtAssociationInputDto>;
    }

    private static IReadOnlyList<string> NavigationNamesOf(CkTypeGraph ckTypeGraph)
    {
        var inboundNames = ckTypeGraph.Associations.In.All.Select(association => association.NavigationPropertyName);
        var outboundNames = ckTypeGraph.Associations.Out.All.Select(association => association.NavigationPropertyName);
        return inboundNames.Concat(outboundNames)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     AB#8055: on update, carries the stored values of record members the caller may not write (Hidden, MethodOnly,
    ///     ReadOnly) into the records the update rebuilds (<see cref="RecordMemberPreservation" />). Loads the stored entity
    ///     only when a written record has such a member.
    /// </summary>
    protected static async Task PreserveProtectedRecordMembersAsync(ICkCacheService ckCacheService, string tenantId,
        ITenantRepository repository, IOctoSession session, RtEntityId rtEntityId, RtEntity document)
    {
        var ckTypeGraph = ckCacheService.GetRtCkType(tenantId, rtEntityId.CkTypeId);
        if (!RecordMemberPreservation.NeedsStoredEntity(ckCacheService, tenantId, ckTypeGraph, document))
        {
            return;
        }

        // AB#11227: the raw read - GetRtEntityByRtIdAsync applies the caller's read filter, and a caller who may write but
        // not read the entity must not lose the stored members it cannot write.
        var rawReads = await repository.GetRawRtEntitiesByRtIdAsync(session, rtEntityId.CkTypeId, [rtEntityId.RtId]);
        var stored = rawReads.Count > 0 ? rawReads[0] : null;
        RecordMemberPreservation.Apply(ckCacheService, tenantId, ckTypeGraph, document, stored);
    }

    protected async Task<IEnumerable<RtEntityDto>> GetResultSet(IOctoSession session, ITenantRepository repository,
        List<EntityUpdateInfo<RtEntity>> entityUpdateInfos)
    {
        var resultSetComplete = new List<RtEntity>();
        foreach (var grouping in entityUpdateInfos.GroupBy(x => x.CkTypeId))
        {
            var resultSet = await repository.GetRtEntitiesByIdAsync(session, grouping.Key,
                entityUpdateInfos.Select(x => x.RtId ?? throw OctoGraphQLException.RtIdUndefined()
                ).ToList(), RtEntityQueryOptions.Create());

            resultSetComplete.AddRange(resultSet.Items);
        }


        return resultSetComplete.Select(RtEntityDtoType.CreateRtEntityDto);
    }

    protected async Task<IEnumerable<RtSimpleQueryRowDto>> GetRtQueryRowResultSet(IOctoSession session,
        ICkCacheService ckCacheService, ITenantRepository repository,
        List<EntityUpdateInfo<RtEntity>> entityUpdateInfos, OctoObjectId queryRtId)
    {
        var rtQuery =
            await PersistedQueryLookup.GetActiveAsync<RtSimpleRtQuery>(repository, session, queryRtId);
        if (rtQuery == null)
        {
            throw OctoGraphQLException.RtQueryNotFound(queryRtId);
        }

        var resultSetComplete = new List<RtEntityGraphItem>();
        foreach (var grouping in entityUpdateInfos.GroupBy(x => x.CkTypeId))
        {
            // Re-review N1: stored columns (incl. selector keys) are validated before their selectors run.
            AccessQueryGuard.EnsureColumnPathsAllowed(ckCacheService, repository.TenantId, rtQuery.QueryCkTypeId,
                rtQuery.Columns.ToList());

            var roleIdDirectionPairs = RtPathEvaluator.TokenizeAndGetNavigationPairsByRtCkId(ckCacheService,
                repository.TenantId, rtQuery.QueryCkTypeId,
                rtQuery.Columns.Select(column => column));

            var resultSet = await repository.GetRtEntitiesGraphByIdAsync(session, grouping.Key,
                entityUpdateInfos.Select(x => x.RtId ?? throw OctoGraphQLException.RtIdUndefined()
                ).ToList(), RtEntityQueryOptions.Create(), roleIdDirectionPairs);

            resultSetComplete.AddRange(resultSet.Items);
        }

        var storedColumnPaths = rtQuery.Columns.ToList();
        var typeQueryColumnPaths = QueryColumnPathResolver.GetColumnsForPaths(ckCacheService,
            repository.TenantId, rtQuery.QueryCkTypeId, storedColumnPaths);
        var resolvedColumns = storedColumnPaths
            .Select(cp => (Path: cp, Column: QueryColumnPathResolver.TryResolveColumn(typeQueryColumnPaths, cp)))
            .ToList();
        var invalidColumnPaths = resolvedColumns.Where(rc => rc.Column == null).Select(rc => rc.Path).ToList();
        if (invalidColumnPaths.Any())
        {
            SecretQueryGuard.EnsureNoSecretColumns(ckCacheService, repository.TenantId, rtQuery.QueryCkTypeId,
                invalidColumnPaths);
            throw OctoGraphQLException.InvalidColumnPaths(invalidColumnPaths);
        }

        var selectedTypeQueryColumns = resolvedColumns
            .Select(rc => Tuple.Create(rc.Column!, AggregationTypesDto.None))
            .ToList();

        return resultSetComplete.Select((entity, _) =>
            RtSimpleQueryRowDtoType.CreateRtQueryRowDto(repository.TenantId, entity, selectedTypeQueryColumns));
    }


    private async Task<bool> TryHandleAttributeAsync(ICkCacheService ckCacheService, string tenantId,
        RtTypeWithAttributes rtTypeWithAttributes,
        CkTypeWithAttributesGraph ckTypeWithAttributesGraph, string attributeName,
        object? value, bool isCreate)
    {
        if (ckTypeWithAttributesGraph.AllAttributesByName.TryGetValue(attributeName, out var ckTypeAttributeGraph))
        {
            // CK v2 (AB#5668): Hidden and MethodOnly attributes are not writable through the generic mutations;
            // ReadOnly only on create (AB#8047, the engine rule). Checked before any value handling, and before an
            // unknown name would fall through to associations. Record members follow the create/update of the entity.
            if (!AttributeAccess.IsGenericallyWritable(ckTypeAttributeGraph.Access, isCreate))
            {
                throw HiddenAttributeAccessException.NotWritable(attributeName,
                    GetElementName(ckTypeWithAttributesGraph), ckTypeAttributeGraph.Access);
            }

            // AB#8053: the identity-owned User attributes are MethodOnly in System.Identity 3.0.0, so the check above covers them.

            switch (ckTypeAttributeGraph.ValueType)
            {
                case AttributeValueTypesDto.Record:
                    if (ckTypeAttributeGraph.ValueCkRecordId == null)
                    {
                        throw OctoGraphQLException.CkRecordIdUndefined();
                    }

                    if (value == null)
                    {
                        rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                            ckTypeAttributeGraph.ValueType, null);
                        return true;
                    }

                    var rtRecordDto = ConvertToRtRecordDto(value, ckTypeAttributeGraph.ValueCkRecordId.ToRtCkId());
                    var rtRecord = await HandleRecordAsync(ckCacheService, tenantId,
                        ckTypeAttributeGraph.ValueCkRecordId,
                        rtRecordDto, isCreate);
                    rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                        ckTypeAttributeGraph.ValueType, rtRecord);
                    return true;

                case AttributeValueTypesDto.RecordArray:
                    if (ckTypeAttributeGraph.ValueCkRecordId == null)
                    {
                        throw OctoGraphQLException.CkRecordIdUndefined();
                    }

                    if (value == null)
                    {
                        rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                            ckTypeAttributeGraph.ValueType, null);
                        return true;
                    }

                    var rtRecordList = (IEnumerable<object>)value;
                    AttributeRecordValueList<RtRecord> rtRecords = new();
                    foreach (var rtRecordItem in rtRecordList)
                    {
                        var rtRecordDtoItem = ConvertToRtRecordDto(rtRecordItem, ckTypeAttributeGraph.ValueCkRecordId.ToRtCkId());
                        var rtRecordItemResult = await HandleRecordAsync(ckCacheService, tenantId,
                            ckTypeAttributeGraph.ValueCkRecordId,
                            rtRecordDtoItem, isCreate);
                        rtRecords.Add(rtRecordItemResult);
                    }

                    rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                        ckTypeAttributeGraph.ValueType, rtRecords);
                    return true;
                case AttributeValueTypesDto.BinaryLinked:
                    if (value == null)
                    {
                        rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                            ckTypeAttributeGraph.ValueType, null);
                        return true;
                    }

                    if (value is IFormFile file)
                    {
                        var entityBinaryInfo = new EntityBinaryInfo
                        {
                            ContentType = file.ContentType,
                            Filename = file.FileName,
                            Size = file.Length,
                            Stream = file.OpenReadStream()
                        };
                        rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                            ckTypeAttributeGraph.ValueType, entityBinaryInfo);
                    }
                    else
                    {
                        // Handle byte arrays passed via JSON (base64 decoded or raw byte array)
                        // This creates an EntityBinaryInfo with the raw bytes as a MemoryStream
                        var binaryLinkedData = ConvertToBinaryData(value);
                        if (binaryLinkedData != null && binaryLinkedData.Length > 0)
                        {
                            var detectedContentType = BinaryContentTypeDetector.Detect(binaryLinkedData);
                            var entityBinaryInfo = new EntityBinaryInfo
                            {
                                ContentType = detectedContentType,
                                Filename = $"{ckTypeAttributeGraph.AttributeName}{BinaryContentTypeDetector.DetectFileExtension(detectedContentType)}",
                                Size = binaryLinkedData.Length,
                                Stream = new MemoryStream(binaryLinkedData)
                            };
                            rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                                ckTypeAttributeGraph.ValueType, entityBinaryInfo);
                        }
                    }

                    return true;
                case AttributeValueTypesDto.Binary:
                    // Convert incoming data to byte[] for proper storage
                    var binaryData = ConvertToBinaryData(value);
                    rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                        ckTypeAttributeGraph.ValueType, binaryData);
                    return true;
                case AttributeValueTypesDto.Secret:
                    // AB#5528 (concept §4.3): only a non-empty string sets a secret. null, "" and the read
                    // marker sent back ({ isSet }) mean "unchanged" and are left out of the write, so an
                    // echoed read never clears a secret - clearing is explicit via clearSecretAttributes.
                    // Inside records an omitted sub-value is carried over by the engine (record key).
                    var secretInput = GetSecretInput(ckTypeAttributeGraph.AttributeName.ToCamelCase(), value);
                    if (secretInput != null)
                    {
                        rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                            ckTypeAttributeGraph.ValueType, RtSecretValue.Pending(secretInput));
                    }

                    return true;
                case AttributeValueTypesDto.Enum:
                    if (value == null)
                    {
                        rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                            ckTypeAttributeGraph.ValueType, null);
                        return true;
                    }

                    // AB#4391: the generic runtime mutation must coerce/validate enum values to their
                    // integer key instead of storing the verbatim name string (which silently corrupts
                    // enum fields and breaks downstream integer filters). Mirrors the coercion in
                    // RtPathEvaluator.SetValueByPath and the adapter CreateUpdateInfo path.
                    var enumKey = ResolveEnumKey(ckCacheService, tenantId, ckTypeAttributeGraph, value);
                    rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                        ckTypeAttributeGraph.ValueType, enumKey);
                    return true;
                default:
                    rtTypeWithAttributes.SetAttributeValue(ckTypeAttributeGraph.AttributeName,
                        ckTypeAttributeGraph.ValueType, value);
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Returns the plaintext of a Secret input value, or <c>null</c> when the input means "unchanged"
    ///     (<c>null</c>, <c>""</c>, the read marker <c>{ isSet }</c> as an object). Any other input type is
    ///     refused; the error names the type only, never the value (AB#5528).
    /// </summary>
    private static string? GetSecretInput(string attributeName, object? value)
    {
        return value switch
        {
            null => null,
            string text => text.Length == 0 ? null : text,
            RtSecretValue => null,
            System.Collections.IDictionary => null,
            IReadOnlyDictionary<string, object?> => null,
            IDictionary<string, object?> => null,
            _ => throw OctoGraphQLException.InvalidSecretValue(attributeName, value.GetType().Name)
        };
    }

    /// <summary>
    ///     Maps the GraphQL <c>clearSecretAttributes</c> names (camelCase, like the item's attribute fields)
    ///     to the CK attribute names (PascalCase) of the type. Names that are not attributes of the type are
    ///     passed on PascalCased; the engine rejects them (message 21) together with non-secret and required
    ///     attributes (22) and secrets that are set and cleared in the same update (23).
    /// </summary>
    protected static IReadOnlyCollection<string>? MapClearSecretAttributes(ICkCacheService ckCacheService,
        string tenantId, RtCkId<CkTypeId> ckTypeId, IEnumerable<string>? clearSecretAttributes)
    {
        if (clearSecretAttributes == null)
        {
            return null;
        }

        var names = clearSecretAttributes.Where(n => !string.IsNullOrWhiteSpace(n)).ToList();
        if (names.Count == 0)
        {
            return null;
        }

        var ckTypeGraph = ckCacheService.GetRtCkType(tenantId, ckTypeId);
        var mapped = names
            .Select(name =>
            {
                var trimmed = name.Trim();
                if (ckTypeGraph.AllAttributesByName.ContainsKey(trimmed))
                {
                    return trimmed;
                }

                var pascalCase = trimmed.ToPascalCase();
                var match = ckTypeGraph.AllAttributesByName.Keys.FirstOrDefault(k =>
                    string.Equals(k, pascalCase, StringComparison.OrdinalIgnoreCase));
                return match ?? pascalCase;
            })
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // AB#8055: clearing is a write - a Secret attribute the caller may not write on update (Hidden, MethodOnly,
        // ReadOnly) cannot be cleared either (ATTRIBUTE_NOT_WRITABLE, nothing written).
        foreach (var name in mapped)
        {
            if (ckTypeGraph.AllAttributesByName.TryGetValue(name, out var attribute) &&
                !AttributeAccess.IsGenericallyWritable(attribute.Access, false))
            {
                throw HiddenAttributeAccessException.NotWritable(name, GetElementName(ckTypeGraph), attribute.Access);
            }
        }

        return mapped;
    }

    /// <summary>
    ///     Creates the update info of one entity of an update mutation, or <c>null</c> when the mutation
    ///     neither sets anything nor clears a secret.
    /// </summary>
    protected static EntityUpdateInfo<RtEntity>? CreateUpdateInfo(RtEntityId rtEntityId, RtEntity document,
        IReadOnlyCollection<string>? clearSecretAttributes)
    {
        var hasClear = clearSecretAttributes is { Count: > 0 };
        if (!document.Attributes.Any() && string.IsNullOrWhiteSpace(document.RtWellKnownName) && !hasClear)
        {
            return null;
        }

        return hasClear
            ? EntityUpdateInfo<RtEntity>.CreateUpdate(rtEntityId, document, clearSecretAttributes)
            : EntityUpdateInfo<RtEntity>.CreateUpdate(rtEntityId, document);
    }

    /// <summary>
    /// Resolves an enum attribute value (supplied as a name string or an integer key) to its integer
    /// enum key, validating it against the CK enum. Mirrors the coercion in
    /// <c>RtPathEvaluator.SetValueByPath</c> so the generic mutation never stores a verbatim enum name
    /// string (AB#4391).
    /// </summary>
    private static int ResolveEnumKey(ICkCacheService ckCacheService, string tenantId,
        CkTypeAttributeGraph ckTypeAttributeGraph, object value)
    {
        if (ckTypeAttributeGraph.ValueCkEnumId == null)
        {
            throw OctoGraphQLException.EnumAttributeHasNoCkEnumId(ckTypeAttributeGraph.AttributeName);
        }

        var ckEnumId = ckTypeAttributeGraph.ValueCkEnumId;
        var ckEnumGraph = ckCacheService.GetCkEnum(tenantId, ckEnumId);

        if (value is string strValue)
        {
            var byName = ckEnumGraph.Values.FirstOrDefault(v =>
                             string.Compare(v.Name, strValue, StringComparison.OrdinalIgnoreCase) == 0)
                         ?? ckEnumGraph.Values.FirstOrDefault(v =>
                             string.Compare(v.Key.ToString(), strValue, StringComparison.OrdinalIgnoreCase) == 0);

            if (byName == null)
            {
                throw OctoGraphQLException.EnumValueNotFound(ckTypeAttributeGraph.AttributeName, ckEnumId, strValue);
            }

            return byName.Key;
        }

        // Integer keys (e.g. the frontend mitigation sends the numeric key directly). The generic
        // GraphQL SimpleScalar path may deliver the number as any boxed numeric CLR type (int, long,
        // or even double), so accept every whole-number shape; reject anything else with a clear error
        // rather than silently mis-storing.
        if (TryGetIntegerKey(value, out var intValue))
        {
            var byKey = ckEnumGraph.Values.FirstOrDefault(v => v.Key == intValue);
            if (byKey == null)
            {
                throw OctoGraphQLException.EnumValueNotFound(ckTypeAttributeGraph.AttributeName, ckEnumId, intValue);
            }

            return byKey.Key;
        }

        throw OctoGraphQLException.InvalidEnumValueType(ckTypeAttributeGraph.AttributeName, ckEnumId,
            value.GetType().Name);
    }

    /// <summary>
    /// Tries to interpret a boxed numeric value as an <see cref="int"/> enum key. Accepts the integer
    /// CLR types and whole-number real types (the generic GraphQL scalar path can box a JSON number as
    /// <see cref="double"/>); rejects fractional or out-of-range values.
    /// </summary>
    private static bool TryGetIntegerKey(object value, out int key)
    {
        key = 0;
        switch (value)
        {
            case int i:
                key = i;
                return true;
            case long l when l is >= int.MinValue and <= int.MaxValue:
                key = (int)l;
                return true;
            case short s:
                key = s;
                return true;
            case byte b:
                key = b;
                return true;
            case double d when !double.IsInfinity(d) && Math.Floor(d) == d && d is >= int.MinValue and <= int.MaxValue:
                key = (int)d;
                return true;
            case float f when !float.IsInfinity(f) && MathF.Floor(f) == f && f is >= int.MinValue and <= int.MaxValue:
                key = (int)f;
                return true;
            case decimal m when Math.Floor(m) == m && m is >= int.MinValue and <= int.MaxValue:
                key = (int)m;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Converts a value to RtRecordDto. Handles both RtRecordDto instances and Dictionary&lt;string, object&gt; from GraphQL input.
    /// </summary>
    private static RtRecordDto ConvertToRtRecordDto(object value, RtCkId<CkRecordId> ckRecordId)
    {
        // If already an RtRecordDto, return it directly
        if (value is RtRecordDto rtRecordDto)
        {
            return rtRecordDto;
        }

        // Handle Dictionary from generic GraphQL input (when using RtEntityAttributeDtoInputType with SimpleScalarType)
        if (value is IDictionary<string, object> dictionary)
        {
            var dto = new RtRecordDto
            {
                CkRecordId = ckRecordId,
                Attributes = new List<RtEntityAttributeDto>()
            };

            foreach (var (key, val) in dictionary)
            {
                dto.Attributes.Add(new RtEntityAttributeDto
                {
                    AttributeName = key,
                    Value = val
                });
            }

            return dto;
        }

        throw new InvalidCastException(
            $"Unable to convert value of type '{value.GetType().FullName}' to RtRecordDto. " +
            $"Expected either RtRecordDto or Dictionary<string, object>.");
    }

    /// <summary>
    /// Converts incoming GraphQL value to byte[] for Binary attributes.
    /// Handles byte[], List&lt;object&gt; (from JSON arrays), and other enumerable formats.
    /// </summary>
    private static byte[]? ConvertToBinaryData(object? value)
    {
        if (value == null)
        {
            return null;
        }

        // Already a byte array
        if (value is byte[] byteArray)
        {
            return byteArray;
        }

        // Handle List<object> or other IEnumerable from GraphQL JSON input
        if (value is IEnumerable<object> objectList)
        {
            return objectList.Select(item => Convert.ToByte(item)).ToArray();
        }

        // Handle generic IEnumerable
        if (value is System.Collections.IEnumerable enumerable)
        {
            var bytes = new List<byte>();
            foreach (var item in enumerable)
            {
                bytes.Add(Convert.ToByte(item));
            }
            return bytes.ToArray();
        }

        throw new InvalidCastException(
            $"Unable to convert value of type '{value.GetType().FullName}' to byte[]. " +
            $"Expected byte[], List<object>, or IEnumerable.");
    }

    private async Task<RtRecord> HandleRecordAsync(ICkCacheService ckCacheService, string tenantId,
        CkId<CkRecordId> ckRecordId,
        RtRecordDto rtRecordDto, bool isCreate)
    {
        var ckRecordGraph = ckCacheService.GetCkRecord(tenantId, ckRecordId);

        var rtRecord = new RtRecord
        {
            CkRecordId = ckRecordGraph.CkRecordId.ToRtCkId()
        };

        if (rtRecordDto.Attributes != null)
        {
            foreach (var recordAttributeItem in rtRecordDto.Attributes)
            {
                await TryHandleAttributeAsync(ckCacheService, tenantId, rtRecord, ckRecordGraph,
                    recordAttributeItem.AttributeName.ToPascalCase(), recordAttributeItem.Value, isCreate);
            }
        }

        return rtRecord;
    }

    // ReSharper disable once UnusedMethodReturnValue.Local
    private bool TryHandleInboundAssoc(RtEntity rtEntity, CkTypeGraph ckTypeGraph,
        RtEntityAttributeDto item, List<AssociationUpdateInfo> associations)
    {
        var assocName = item.AttributeName.ToPascalCase();

        var ckTypeAssociationGraph = ckTypeGraph.Associations.In.All
            .FirstOrDefault(a => a.NavigationPropertyName == assocName);
        if (ckTypeAssociationGraph == null)
        {
            return false;
        }

        if (item.Value != null)
        {
            var rtAssociationInputDtos = (IEnumerable<object>)item.Value;
            foreach (var rawDto in rtAssociationInputDtos)
            {
                var rtAssociationDto = ConvertToAssociationInputDto(rawDto);
                var assocInfo = new AssociationUpdateInfo(
                    new RtEntityId(rtAssociationDto.Target.CkTypeId, rtAssociationDto.Target.RtId),
                    rtEntity.ToRtEntityId(),
                    ckTypeAssociationGraph.CkRoleId.ToRtCkId(),
                    rtAssociationDto.ModOption ?? AssociationModOptionsDto.Create);
                associations.Add(assocInfo);
            }
        }

        return true;
    }

    // ReSharper disable once UnusedMethodReturnValue.Local
    private bool TryHandleOutboundAssoc(RtEntity rtEntity, CkTypeGraph ckTypeGraph,
        RtEntityAttributeDto item, List<AssociationUpdateInfo> associations)
    {
        var assocName = item.AttributeName.ToPascalCase();

        var typeAssociationGraph = ckTypeGraph.Associations.Out.All
            .FirstOrDefault(a => a.NavigationPropertyName == assocName);
        if (typeAssociationGraph == null)
        {
            return false;
        }

        if (item.Value != null)
        {
            var rtAssociationInputDtos = (IEnumerable<object>)item.Value;
            foreach (var rawDto in rtAssociationInputDtos)
            {
                var rtAssociationDto = ConvertToAssociationInputDto(rawDto);
                var assocInfo = new AssociationUpdateInfo(
                    rtEntity.ToRtEntityId(),
                    new RtEntityId(rtAssociationDto.Target.CkTypeId, rtAssociationDto.Target.RtId),
                    typeAssociationGraph.CkRoleId.ToRtCkId(),
                    rtAssociationDto.ModOption ?? AssociationModOptionsDto.Create);
                associations.Add(assocInfo);
            }
        }

        return true;
    }

    /// <summary>
    /// Converts an association input to RtAssociationInputDto. Handles both typed instances
    /// and Dictionary&lt;string, object&gt; from generic GraphQL input.
    /// </summary>
    private static RtAssociationInputDto ConvertToAssociationInputDto(object value)
    {
        if (value is RtAssociationInputDto dto)
        {
            return dto;
        }

        if (value is IDictionary<string, object> dictionary)
        {
            var targetDict = dictionary.TryGetValue("target", out var targetObj) && targetObj is IDictionary<string, object> td
                ? td
                : throw new InvalidCastException("Association input must have a 'target' property with rtId and ckTypeId.");

            var rtId = targetDict.TryGetValue("rtId", out var rtIdObj) ? OctoObjectId.Parse(rtIdObj?.ToString()!) : throw new InvalidCastException("target.rtId is required");
            var ckTypeId = targetDict.TryGetValue("ckTypeId", out var ckTypeIdObj) ? ckTypeIdObj?.ToString()! : throw new InvalidCastException("target.ckTypeId is required");

            AssociationModOptionsDto? modOption = null;
            if (dictionary.TryGetValue("modOption", out var modOptionObj) && modOptionObj != null)
            {
                var modOptionStr = modOptionObj.ToString()!;
                if (Enum.TryParse<AssociationModOptionsDto>(modOptionStr, true, out var parsed))
                {
                    modOption = parsed;
                }
            }

            return new RtAssociationInputDto
            {
                Target = new RtEntityIdDto { RtId = rtId, CkTypeId = ckTypeId },
                ModOption = modOption
            };
        }

        throw new InvalidCastException(
            $"Unable to convert value of type '{value.GetType().FullName}' to RtAssociationInputDto. " +
            $"Expected either RtAssociationInputDto or Dictionary<string, object>.");
    }

    private static string GetElementName(CkTypeWithAttributesGraph graph)
    {
        return graph switch
        {
            CkTypeGraph type => type.CkTypeId.ToString(),
            CkRecordGraph record => record.CkRecordId.ToString(),
            _ => graph.ToString() ?? string.Empty
        };
    }
}
