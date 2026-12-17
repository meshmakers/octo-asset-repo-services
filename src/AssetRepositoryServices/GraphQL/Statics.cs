using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

internal static class Statics
{
    internal const string CkId = "CkId";
    internal const string EntitiesArg = "entities";
    internal const string RtIdArg = "rtId";
    internal const string RtIdsArg = "rtIds";
    internal const string ArchiveRtIdArg = "archiveRtId";
    internal const string CkModelIds = "ckModelIds";
    internal const string CkIdArg = "ckId";
    internal const string RtCkIdArg = "rtCkId";
    internal const string ColumnPathsArg = "columnPaths";
    internal const string GroupByColumnPathsArg = "groupByColumnPaths";
    internal const string CkIdsArg = "ckIds";
    internal const string RtCkIdsArg = "rtCkIds";
    internal const string RoleIdArg = "roleId";
    internal const string IncludeIndirectArg = "includeIndirect";
    internal const string DirectionArg = "direction";
    internal const string RelatedRtCkId = "relatedRtCkId";
    internal const string RelatedRtId = "relatedRtId";
    internal const string ValuesArg = "values";
    internal const string OptionsArg = "options";
    internal const string InputArg = "input";

    /// <summary>AB#7825: optional idempotency key argument of a typed CK method mutation (same name as the wire member).</summary>
    internal const string IdempotencyKeyArg = "idempotencyKey";

    internal const string UpdateTypesArg = "updateTypes";
    internal const string SearchFilterArg = "searchFilter";
    internal const string AttributePathContainsFilterArg = "attributePathContains";
    internal const string AttributeNameContainsFilterArg = "attributeNameContains";
    internal const string IgnoreAbstractTypesArg = "ignoreAbstractTypes";
    internal const string IncludeSelfArgs = "includeSelf";
    internal const string AttributeNamesFilterArg = "attributeNames";
    internal const string ResolveEnumValuesToNames = "resolveEnumValuesToNames";
    internal const string AttributePathsFilterArg = "attributePaths";
    internal const string AttributeValueTypeFilterArg = "attributeValueType";
    internal const string SearchTermArg = "searchTerm";
    internal const string FieldBeforeFilterArg = "beforeFieldFilter";
    internal const string FieldFilterArg = "fieldFilter";
    internal const string CkInterfaceIdArg = "ckInterfaceId";
    internal const string SkipArg = "skip";
    internal const string TakeArg = "take";
    /// <summary>Name of the <c>runtime</c> field of the interface query (AB#6932).</summary>
    internal const string ByInterfaceField = "byInterface";
    internal const string GeoNearFilterArg = "geoNearFilter";
    internal const string SortOrderArg = "sortOrder";
    internal const string AttributeGraphType = "AttributeGraphType";
    internal const string TypeGraphType = "TypeGraphType";
    internal const string StreamDataArgument = "arg";
    internal const string StreamDataAttributeArgument = "arg";
    internal const string ItemsQueryArg = "items";

    internal const string IncludeNavigationPropertiesArg = "includeNavigationProperties";
    internal const string MaxDepthArg = "maxDepth";

    internal const string AggregationsArg = "aggregations";
    internal const string CkTypeIdsArg = "ckTypeIds";

    // Metadata keys for association fields
    internal const string OriginCkId = "OriginCkId";
    internal const string RoleId = "RoleId";
    internal const string GraphDirection = "GraphDirection";
    internal const string AllowedTypes = "AllowedTypes";
    internal const string QueryBaseType = "QueryBaseType";

    /// <summary>
    ///     Metadata key on every navigation connection inside an entity (typed navigation fields, generic
    ///     <c>associations</c>, <c>associations.targets</c>, <c>associations.definitions</c>). The value is the
    ///     <c>RuntimeQueryEntryPoint</c> the unbounded-query guard checks the field as.
    /// </summary>
    internal const string NestedNavigation = "NestedNavigation";

    /// <summary>
    ///     Metadata key on a typed navigation field, <c>true</c> only when every association behind the field
    ///     has the multiplicity One or ZeroOrOne (to-one). A field without it counts as to-many.
    /// </summary>
    internal const string NavigationToOne = "NavigationToOne";

    /// <summary>
    ///     AB#5670: metadata key on every generated CK method mutation field. The value is a <c>CkMethodCallInfo</c>
    ///     (concrete CK type, method id, qualified method id, kind). The gateway rules (one method call per request,
    ///     AB#7020; the resolver, AB#7026) find a method call by this key, never by the field name.
    /// </summary>
    internal const string CkMethodCall = "CkMethodCall";

    public const string GraphQlConnectionSuffix = "Connection";
    public const string GraphQlEdgeSuffix = "Edge";
    public const string GraphQlUnionSuffix = "Union";
    public const string GraphQlUpdateSuffix = "Update";
    public const string GraphQlInputSuffix = "Input";
    public const string GraphQlUpdateMessageSuffix = "Message";
    public const string GraphQlUpdatePrefix = "Update";

    public const string GraphQlDetails = "OctoDetails";
    public const string GraphQlInvalidArguments = "ASSET1000";
    public const string GraphQlErrorDataStore = "ASSET1001";
    public const string GraphQlErrorCommon = "ASSET1002";
    public const string GraphQlDeleteOperationsNotSupported = "ASSET1003";
    public const string GraphQlModelValidationErrors = "ASSET1004";
    public const string GraphQlErrorCache = "ASSET1005";
    public const string GraphQlCkModelUpdateError = "ASSET1006";

    /// <summary>
    ///     AB#8898: an unbounded runtime-entity query (items selected without <c>first</c>, with <c>first</c> above
    ///     <c>RuntimeQueryGuard:MaxPageSize</c>, or a key lookup with more keys than that) was refused in
    ///     <c>RuntimeQueryGuard:Mode=Enforce</c>. Extensions: <c>code</c>, <c>errorId</c> and <c>parameters</c>
    ///     (<c>ckTypeId</c>, <c>maxPageSize</c>, <c>requestedFirst</c>, <c>keyCount</c>, <c>reason</c>). ASSET family until
    ///     the coded error contract of AB#6244 exists.
    /// </summary>
    public const string GraphQlUnboundedQueryRefused = "ASSET1007";

    /// <summary>
    ///     A runtime-entity query or count exceeded its server-side time limit (<c>RuntimeQuery:MaxTimeMs</c>) and was
    ///     stopped by MongoDB. Extensions: <c>code</c>, <c>errorId</c> and <c>parameters</c> (<c>ckTypeId</c>,
    ///     <c>maxTimeMs</c>, <c>elapsedMs</c>). ASSET family until a coded error contract exists. REST answers it with
    ///     <c>504</c> and the same code in problem details.
    /// </summary>
    public const string GraphQlRuntimeQueryTimeout = "ASSET1008";

    /// <summary>
    ///     AB#8917: a runtime-entity aggregation (<c>aggregation</c>/<c>aggregations</c> or a grouping
    ///     <c>fieldAggregations</c>/<c>groupBy</c>, also the rows of a stored or transient aggregation query) matched more
    ///     entities than <c>RuntimeQueryGuard:MaxAggregationEntityCount</c> or yields more groups than
    ///     <c>RuntimeQueryGuard:MaxGroups</c>, refused in <c>RuntimeQueryGuard:Mode=Enforce</c>. Extensions: <c>code</c>,
    ///     <c>errorId</c> and <c>parameters</c> (<c>ckTypeId</c>, <c>limitKind</c> (<c>Entities</c>|<c>Groups</c>),
    ///     <c>limit</c>, <c>setting</c>). Not <see cref="GraphQlUnboundedQueryRefused" />: paging does not help, the
    ///     filter or the grouping must be narrowed.
    /// </summary>
    public const string GraphQlAggregationLimitExceeded = "ASSET1009";

    /// <summary>
    ///     AB#5528 (concept §4.4): a Secret attribute was used for something other than an IS_NULL / IS_NOT_NULL
    ///     filter (other filter operators, sort, attribute search, aggregation, group-by, query columns).
    /// </summary>
    public const string GraphQlSecretAttributeNotQueryable = "SecretAttributeNotQueryable";

    /// <summary>
    ///     CK v2 (AB#5668): a generic mutation or a query-row update tried to write an attribute whose access is
    ///     <c>Hidden</c> or <c>MethodOnly</c>.
    /// </summary>
    public const string GraphQlAttributeNotWritable = "ATTRIBUTE_NOT_WRITABLE";

    /// <summary>
    ///     AB#7025: the generic <c>create</c> of a type whose static method has <c>replacesGenericCreate: true</c> (or
    ///     whose base type has one) is refused. Extensions: <c>code</c> and <c>parameters</c> (<c>ckTypeId</c>,
    ///     <c>methodId</c>). A GraphQL-layer code, not a code of the method response envelope.
    /// </summary>
    public const string GraphQlGenericCreateReplacedByMethod = "GENERIC_CREATE_REPLACED_BY_METHOD";

    /// <summary>
    ///     AB#7020 (OD-1 option C + OD-2 option A): a mutation request that mixes a CK method call with generic mutations
    ///     or carries two or more method calls is refused as a whole, in the validation phase, before anything runs.
    ///     Extensions: <c>code</c> and <c>parameters</c> (<c>reason</c>, <c>methodIds</c>). A GraphQL-layer code, not a
    ///     code of the method response envelope.
    /// </summary>
    public const string GraphQlOneMethodCallPerRequest = "ONE_METHOD_CALL_PER_REQUEST";

    /// <summary>
    ///     CK v2 (AB#5668): a query used a <c>Hidden</c> attribute as column, filter, sort, search, aggregation or
    ///     group-by path.
    /// </summary>
    public const string GraphQlAttributeNotQueryable = "ATTRIBUTE_NOT_QUERYABLE";

    /// <summary>
    ///     AB#6385: a write touched a blueprint-locked entity (or the blueprint bookkeeping attributes) of a type whose
    ///     data policy has <c>ProtectBlueprintLocked</c>. Extensions: <c>messageNumber</c> (6384), <c>ckTypeId</c>,
    ///     <c>rtId</c>, <c>reason</c> and <c>items</c> (one entry per refused entity).
    /// </summary>
    public const string GraphQlBlueprintLocked = BlueprintLock.BlueprintLockError.Code;

    /// <summary>
    ///     AB#6932: the interface query (<c>runtime.byInterface</c>) refused the request (engine message number 7019).
    ///     Extensions: <c>messageNumber</c> (7019), <c>reason</c> (a token of <c>InterfaceQueryReasons</c>) and
    ///     <c>parameters</c> (the machine-readable values of the refusal). The message text is not part of the contract.
    /// </summary>
    public const string GraphQlInterfaceQuery = "INTERFACE_QUERY_REFUSED";

    /// <summary>
    ///     AB#6932: an argument of <c>runtime.byInterface</c> is malformed (<c>ckInterfaceId</c> is no runtime CK id,
    ///     <c>skip</c> / <c>take</c> negative). Extensions: <c>argument</c>.
    /// </summary>
    public const string GraphQlInvalidArgument = "INVALID_ARGUMENT";

    /// <summary>
    ///     AB#5528: a secret was written while the service has no key ring (SecretEncryption) configured.
    /// </summary>
    public const string GraphQlSecretEncryptionNotConfigured = "SecretEncryptionNotConfigured";

    // StreamData / archive lifecycle error codes (concept §12). Stable so clients can pattern-
    // match on them rather than parsing free-form messages.
    public const string GraphQlErrorStreamDataArchiveNotFound = "STREAMDATA_ARCHIVE_NOT_FOUND";
    public const string GraphQlErrorStreamDataArchiveNotActivated = "STREAMDATA_ARCHIVE_NOT_ACTIVATED";
    public const string GraphQlErrorStreamDataInvalidTransition = "STREAMDATA_INVALID_TRANSITION";
    public const string GraphQlErrorStreamDataSchemaImmutable = "STREAMDATA_SCHEMA_IMMUTABLE";
    public const string GraphQlErrorStreamDataPathInvalid = "STREAMDATA_PATH_INVALID";
    public const string GraphQlErrorStreamDataActivationFailed = "STREAMDATA_ACTIVATION_FAILED";
    public const string GraphQlErrorStreamData = "STREAMDATA_ERROR";

    /// <summary>Stable code for "caller is not in a required role" — gates the archive lifecycle mutations on StreamDataAdmin.</summary>
    public const string GraphQlForbidden = "FORBIDDEN";

    /// <summary>
    ///     AB#5544 (handover §12): <c>secrets { … }</c> without the AdminPanelManagement role. Spelled as the
    ///     secrets admin API contract defines it.
    /// </summary>
    public const string GraphQlSecretsForbidden = "Forbidden";

    /// <summary>
    ///     AB#7837: <c>MethodHandlers { … }</c> by a caller that is not a system administrator
    ///     (<c>SystemAdministratorGuard</c>).
    /// </summary>
    public const string GraphQlMethodHandlersForbidden = "MethodHandlersForbidden";

    /// <summary>
    ///     GraphQL name of a CK element: model and element name without separators. An element version above 1 is
    ///     appended without the dash (CK v2 F1.5-S2: <c>System.Identity/Named-2</c> → <c>SystemIdentityNamed2</c>, so
    ///     <c>Named-1</c> and <c>Named-2</c> coexist in one schema; a dash is not a valid GraphQL name character).
    /// </summary>
    public static string GetGraphQlPascalCaseName<TKey>(this RtCkId<TKey> ckKey) where TKey : IComparable<TKey>, ICkElementId
    {
        return ckKey.SemanticVersionedFullName
            .Replace(".", "")
            .Replace("/", "")
            .Replace("-", "")
            .ToPascalCase();
    }

    /// <summary>
    ///     camelCase variant of <see cref="GetGraphQlPascalCaseName{TKey}" />.
    /// </summary>
    public static string GetGraphQlCamelCaseName<TKey>(this RtCkId<TKey> ckKey) where TKey : IComparable<TKey>, ICkElementId
    {
        return ckKey.SemanticVersionedFullName
            .Replace(".", "")
            .Replace("/", "")
            .Replace("-", "")
            .ToCamelCase();
    }

    public static string GetGraphQlPascalCaseNameForStreamData<TKey>(this RtCkId<TKey> ckKey)
        where TKey : IComparable<TKey>, ICkElementId
    {
        return "stream" + ckKey.SemanticVersionedFullName
            .Replace(".", "")
            .Replace("/", "")
            .ToPascalCase();
    }
}