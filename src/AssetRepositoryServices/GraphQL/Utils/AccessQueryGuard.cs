using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.Secrets;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>
///     CK v2 (AB#5668): keeps attributes with <c>access: Hidden</c> out of every runtime query path (columns, filters,
///     sort, search, aggregations, group-by, entity selectors) and keeps <c>Hidden</c> / <c>MethodOnly</c> attributes
///     out of query-row writes. The engine's query column collector and the repository do not know about access, so
///     the asset-repo guards every entry point.
///     <para>
///         Plain and record paths (<c>passwordHash</c>, <c>address.street</c>) are resolved exactly against the query
///         type (and, for association targets, every type derived from it). Paths that cross a navigation
///         (<c>-&gt;</c>), entity-selector keys (<c>nav.type[passwordHash=X]</c>) and paths against a type the CK cache
///         does not know are checked by attribute name against every hidden assignment of the tenant (conservative,
///         fail closed).
///     </para>
///     <para>
///         The set of hidden attribute names is computed once per loaded CK model graph: it is cached against the
///         type collection instance of the tenant's CK cache, which is replaced whenever the cache is reloaded.
///     </para>
/// </summary>
internal static partial class AccessQueryGuard
{
    internal const string QueryColumnOperation = "query column";
    internal const string QueryRowWriteOperation = "query row update";
    internal const string AssociationQueryOperation = "association query";

    private static readonly ConditionalWeakTable<object, HiddenNameSet> HiddenNameCache = new();

    [GeneratedRegex(@"\[([^\[\]=]+)=[^\[\]]*\]", RegexOptions.Compiled)]
    private static partial Regex EntitySelectorKeyRegex();

    internal static bool IsHidden(CkTypeAttributeGraph? attribute)
    {
        // Also a withheld value (WithheldAttributeValues: the stored client and API resource secret values), whose
        // declared access is not Hidden - not projected, not queryable, not filterable.
        return attribute != null && !attribute.IsExposedInOutput;
    }

    /// <summary>
    ///     True when a member of a record whose CK record the cache does not know is a withheld value
    ///     (<see cref="WithheldAttributeValues" />): <c>Value</c> of a <c>System.Identity</c> record. Fail closed like
    ///     <see cref="IsHiddenName" /> for records projected without their CK record.
    /// </summary>
    internal static bool IsWithheldMemberOfUnknownRecord(RtCkId<CkRecordId>? ckRecordId, string attributeName)
    {
        if (ckRecordId == null || ckRecordId.IsEmpty ||
            !string.Equals(attributeName.ToPascalCase(), "Value", StringComparison.Ordinal))
        {
            return false;
        }

        const string identityModel = "System.Identity";
        var model = ckRecordId.ModelId;
        return model.StartsWith(identityModel, StringComparison.Ordinal) &&
               (model.Length == identityModel.Length || model[identityModel.Length] is '-' or '@');
    }

    /// <summary>
    ///     True when the attribute is not writable through the generic surface: <c>Hidden</c> and <c>MethodOnly</c>
    ///     never, <c>ReadOnly</c> only on create (AB#8047, the engine's <see cref="AttributeAccess.IsGenericallyWritable" />).
    /// </summary>
    internal static bool IsNotGenericallyWritable(CkTypeAttributeGraph? attribute, bool isCreate)
    {
        return attribute != null && !AttributeAccess.IsGenericallyWritable(attribute.Access, isCreate);
    }

    /// <summary>
    ///     True when the attribute path ends on a hidden attribute or carries a hidden entity-selector key.
    /// </summary>
    internal static bool IsHiddenPath(ICkCacheService ckCacheService, string tenantId,
        CkTypeWithAttributesGraph? root, string? attributePath)
    {
        return IsHiddenPath(ckCacheService, tenantId, root, attributePath, GetHiddenAttributeNames(ckCacheService, tenantId));
    }

    private static bool IsHiddenPath(ICkCacheService ckCacheService, string tenantId,
        CkTypeWithAttributesGraph? root, string? attributePath, IReadOnlySet<string> hiddenNames)
    {
        if (string.IsNullOrWhiteSpace(attributePath))
        {
            return false;
        }

        var withheldPaths = GetNameSets(ckCacheService, tenantId).WithheldPaths;
        if (hiddenNames.Count == 0 && withheldPaths.Count == 0)
        {
            return false;
        }

        // L10: an entity selector ([passwordHash=X]) is an equality lookup on the selector key.
        foreach (Match match in EntitySelectorKeyRegex().Matches(attributePath))
        {
            var key = match.Groups[1].Value;
            if (hiddenNames.Contains(LastName(key)) || ContainsWithheldPath(SegmentNames(key).ToList(), withheldPaths) ||
                withheldPaths.Containers.Contains(LastName(key)))
            {
                return true;
            }
        }

        var normalized = QueryColumnPathResolver.NormalizePath(attributePath);
        if (!normalized.Contains("->") && root != null)
        {
            // Every segment counts: a Hidden record-valued attribute also hides record.field (review M7 gap). A path that
            // ends on a record (or record array) whose record holds a withheld value is refused too: a group-by, sort,
            // column or aggregation on the whole record would return or compare the stored value with it.
            var resolved = ResolveSegments(ckCacheService, tenantId, root, normalized).ToList();
            return resolved.Any(IsHidden) ||
                   (resolved.Count == SegmentNames(normalized).Count() && resolved.Count > 0 &&
                    RecordReachesWithheld(ckCacheService, tenantId, resolved[^1].ValueCkRecordId, []));
        }

        // Navigation paths and unknown roots: by name (fail closed), every attribute segment after the last
        // navigation.
        var lastSegment = normalized.Contains("->")
            ? normalized[(normalized.LastIndexOf("->", StringComparison.Ordinal) + 2)..]
            : normalized;
        if (lastSegment.Contains("::"))
        {
            return false; // association meta column (totalCount / exists)
        }

        var segments = SegmentNames(lastSegment).ToList();
        return segments.Any(hiddenNames.Contains) || ContainsWithheldPath(segments, withheldPaths) ||
               (segments.Count > 0 && withheldPaths.Containers.Contains(segments[^1]));
    }

    /// <summary>True when the record (transitively) holds a withheld value (<see cref="WithheldAttributeValues" />).</summary>
    private static bool RecordReachesWithheld(ICkCacheService ckCacheService, string tenantId,
        CkId<CkRecordId>? recordId, HashSet<CkId<CkRecordId>> visited)
    {
        if (recordId == null || !visited.Add(recordId) ||
            !ckCacheService.TryGetCkRecord(tenantId, recordId, out var record) || record == null)
        {
            return false;
        }

        return record.AllAttributes.Values.Any(member =>
            member.IsWithheldValue || RecordReachesWithheld(ckCacheService, tenantId, member.ValueCkRecordId, visited));
    }

    /// <summary>
    ///     A withheld value (<c>clientSecrets.value</c>) is matched as the pair of the record-valued attribute and its
    ///     withheld member, not by the member name alone: <c>Value</c> is a common attribute name, and refusing every
    ///     navigation path that ends on <c>value</c> would break unrelated queries.
    /// </summary>
    private static bool ContainsWithheldPath(IReadOnlyList<string> segments, WithheldPathSet withheldPaths)
    {
        if (withheldPaths.Count == 0)
        {
            return false;
        }

        for (var i = 0; i + 1 < segments.Count; i++)
        {
            if (withheldPaths.Contains($"{segments[i]}.{segments[i + 1]}"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Removes the columns whose path ends on a hidden attribute.
    /// </summary>
    internal static IReadOnlyCollection<CkTypeQueryColumn> WithoutHiddenColumns(ICkCacheService ckCacheService,
        string tenantId, RtCkId<CkTypeId> ckTypeId, IReadOnlyCollection<CkTypeQueryColumn> columns)
    {
        var hiddenNames = GetHiddenAttributeNames(ckCacheService, tenantId);
        if (hiddenNames.Count == 0 && GetNameSets(ckCacheService, tenantId).WithheldPaths.Count == 0)
        {
            return columns;
        }

        var root = TryGetType(ckCacheService, tenantId, ckTypeId);
        return columns.Where(c => !IsHiddenPath(ckCacheService, tenantId, root, c.Path, hiddenNames)).ToList();
    }

    /// <summary>
    ///     Throws <see cref="HiddenAttributeAccessException" /> for the first path that ends on a hidden attribute.
    /// </summary>
    internal static void EnsureNoHiddenColumns(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> ckTypeId, IEnumerable<string> paths, string operation)
    {
        var hiddenNames = GetHiddenAttributeNames(ckCacheService, tenantId);
        if (hiddenNames.Count == 0 && GetNameSets(ckCacheService, tenantId).WithheldPaths.Count == 0)
        {
            return;
        }

        var root = TryGetType(ckCacheService, tenantId, ckTypeId);
        foreach (var path in paths)
        {
            if (IsHiddenPath(ckCacheService, tenantId, root, path, hiddenNames))
            {
                throw HiddenAttributeAccessException.NotQueryable(path, ckTypeId.ToString(), operation);
            }
        }
    }

    /// <summary>
    ///     Re-review N1: validates every requested or stored query column path BEFORE it is matched against the
    ///     collector columns. A selector path (<c>nav.type[passwordHash='X']-&gt;name</c>) matches a visible column once
    ///     the selector is stripped, and the selector is then evaluated during cell building - an equality oracle.
    ///     Rejects hidden paths and hidden selector keys (<see cref="HiddenAttributeAccessException" />) and Secret
    ///     selector keys (<see cref="SecretAttributeNotQueryableException" />).
    /// </summary>
    internal static void EnsureColumnPathsAllowed(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyCollection<string> paths)
    {
        EnsureNoHiddenColumns(ckCacheService, tenantId, ckTypeId, paths, QueryColumnOperation);

        var secretNames = GetNameSets(ckCacheService, tenantId).Secret;
        if (secretNames.Count == 0)
        {
            return;
        }

        foreach (var path in paths)
        {
            foreach (Match match in EntitySelectorKeyRegex().Matches(path))
            {
                if (secretNames.Contains(LastName(match.Groups[1].Value)))
                {
                    throw new SecretAttributeNotQueryableException(match.Groups[1].Value, "entity selector",
                        ckTypeId.ToString());
                }
            }
        }
    }

    /// <summary>
    ///     M7: a query-row write must not set a <c>Hidden</c> or <c>MethodOnly</c> attribute, nor a <c>ReadOnly</c> one on
    ///     update (AB#8047; same rule as the generic mutations). Throws <see cref="HiddenAttributeAccessException" />
    ///     (<c>ATTRIBUTE_NOT_WRITABLE</c>).
    /// </summary>
    internal static void EnsureWritablePath(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> ckTypeId, string attributePath, bool isCreate)
    {
        var root = TryGetType(ckCacheService, tenantId, ckTypeId);
        var normalized = QueryColumnPathResolver.NormalizePath(attributePath);
        if (root != null && !normalized.Contains("->"))
        {
            // Every segment counts: a MethodOnly / Hidden (or, on update, ReadOnly) record-valued attribute also protects
            // record.field.
            var attribute = ResolveSegments(ckCacheService, tenantId, root, normalized)
                .FirstOrDefault(a => IsNotGenericallyWritable(a, isCreate));
            if (attribute != null)
            {
                throw HiddenAttributeAccessException.NotWritable(attributePath, ckTypeId.ToString(), attribute.Access);
            }
        }

        if (IsHiddenPath(ckCacheService, tenantId, root, attributePath))
        {
            throw HiddenAttributeAccessException.NotWritable(attributePath, ckTypeId.ToString(),
                CkAttributeAccessDto.Hidden);
        }
    }

    /// <summary>
    ///     Throws <see cref="HiddenAttributeAccessException" /> when the path ends on a hidden attribute (used by
    ///     <see cref="SecretQueryGuard" /> for filters, sort, search, aggregations and group-by).
    /// </summary>
    internal static void EnsureNotHidden(ICkCacheService ckCacheService, string tenantId,
        CkTypeWithAttributesGraph root, string entityName, string? attributePath, string operation)
    {
        if (attributePath != null && IsHiddenPath(ckCacheService, tenantId, root, attributePath))
        {
            throw HiddenAttributeAccessException.NotQueryable(attributePath, entityName, operation);
        }
    }

    /// <summary>
    ///     H1: validates the query options of an association / navigation connection before they reach the repository.
    ///     Every filter (incl. nested), sort, attribute-search, aggregation and group-by path is checked against the
    ///     target type and every type derived from it (polymorphic targets); an unknown target is checked by name.
    ///     Secret rules are enforced by the repository itself (AB#5533) and are not repeated here.
    /// </summary>
    internal static void EnsureQueryOptionsAllowed(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId>? targetCkTypeId, RtEntityQueryOptions queryOptions)
    {
        var hiddenNames = GetHiddenAttributeNames(ckCacheService, tenantId);
        if (hiddenNames.Count == 0 && GetNameSets(ckCacheService, tenantId).WithheldPaths.Count == 0)
        {
            return;
        }

        EnsurePathsAllowed(ckCacheService, tenantId, targetCkTypeId, CollectPaths(queryOptions).ToList(), hiddenNames);
    }

    /// <summary>
    ///     AB#8049: validates the paths a stored query carries (its field filters, sort orders, columns, group-by and
    ///     attribute-search paths) when the query is created or changed. Same rule as
    ///     <see cref="EnsureQueryOptionsAllowed" />: each path is checked against the query type and every type derived
    ///     from it; an unknown or missing query type is checked by name (fail closed). The repository applies a stored
    ///     filter as it is, so a query that filters on a hidden attribute would be an oracle for its value wherever it is
    ///     run (export job, pipeline node).
    /// </summary>
    internal static void EnsureStoredQueryPathsAllowed(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId>? queryCkTypeId, IReadOnlyCollection<(string Path, string Operation)> paths)
    {
        var hiddenNames = GetHiddenAttributeNames(ckCacheService, tenantId);
        if (hiddenNames.Count == 0 && GetNameSets(ckCacheService, tenantId).WithheldPaths.Count == 0)
        {
            return;
        }

        EnsurePathsAllowed(ckCacheService, tenantId, queryCkTypeId, paths, hiddenNames);
    }

    private static void EnsurePathsAllowed(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId>? targetCkTypeId, IReadOnlyCollection<(string Path, string Operation)> paths,
        IReadOnlySet<string> hiddenNames)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var target = targetCkTypeId == null ? null : TryGetType(ckCacheService, tenantId, targetCkTypeId);
        var roots = new List<CkTypeWithAttributesGraph?>();
        if (target == null)
        {
            roots.Add(null); // by name, fail closed
        }
        else
        {
            roots.Add(target);
            foreach (var derived in target.GetAllDerivedTypes(false))
            {
                roots.Add(ckCacheService.TryGetCkType(tenantId, derived, out var derivedGraph) ? derivedGraph : null);
            }
        }

        var entityName = targetCkTypeId?.ToString() ?? "<unknown>";
        foreach (var (path, operation) in paths)
        {
            if (roots.Any(root => IsHiddenPath(ckCacheService, tenantId, root, path, hiddenNames)))
            {
                throw HiddenAttributeAccessException.NotQueryable(path, entityName, operation);
            }
        }
    }

    /// <summary>
    ///     L11: true when a stored attribute name (any casing) is assigned as Hidden anywhere in the tenant. Used where
    ///     attributes are projected without a CK type (unknown type in the cache) — fail closed.
    /// </summary>
    internal static bool IsHiddenName(ICkCacheService ckCacheService, string tenantId, string attributeName)
    {
        return GetHiddenAttributeNames(ckCacheService, tenantId).Contains(attributeName.ToPascalCase());
    }

    /// <summary>
    ///     All hidden attribute names (PascalCase) of the tenant's types and records. Cached per loaded CK model
    ///     graph (M8). Fail closed: a tenant that is not loaded throws instead of reporting "nothing hidden".
    /// </summary>
    internal static IReadOnlySet<string> GetHiddenAttributeNames(ICkCacheService ckCacheService, string tenantId)
    {
        return GetNameSets(ckCacheService, tenantId).Hidden;
    }

    private static HiddenNameSet GetNameSets(ICkCacheService ckCacheService, string tenantId)
    {
        var types = ckCacheService.GetCkTypes(tenantId); // throws CkCacheException when the tenant is not loaded
        return HiddenNameCache.GetValue(types, _ => Compute(ckCacheService, tenantId, types));
    }

    private static HiddenNameSet Compute(ICkCacheService ckCacheService, string tenantId,
        IEnumerable<CkTypeGraph> types)
    {
        var attributes = types.SelectMany(t => t.AllAttributes.Values)
            .Concat(ckCacheService.GetCkRecords(tenantId).SelectMany(r => r.AllAttributes.Values)).ToList();
        // Hidden names by access only: a withheld value is matched as a container.member pair instead (its name, Value,
        // is too common for the by-name fallback).
        return new HiddenNameSet(
            attributes.Where(a => !AttributeAccess.IsExposedInOutput(a.Access)).Select(a => a.AttributeName)
                .ToHashSet(StringComparer.Ordinal),
            attributes.Where(a => a.ValueType == AttributeValueTypesDto.Secret).Select(a => a.AttributeName)
                .ToHashSet(StringComparer.Ordinal),
            WithheldPaths(ckCacheService, tenantId, attributes));
    }

    /// <summary>
    ///     The attributes along a plain (record-dotted) path, from the root to the last resolvable segment.
    /// </summary>
    private static IEnumerable<CkTypeAttributeGraph> ResolveSegments(ICkCacheService ckCacheService, string tenantId,
        CkTypeWithAttributesGraph root, string path)
    {
        if (path.Contains("::"))
        {
            yield break;
        }

        CkTypeWithAttributesGraph current = root;
        foreach (var segment in SegmentNames(path))
        {
            if (!current.AllAttributesByName.TryGetValue(segment, out var attribute))
            {
                yield break;
            }

            yield return attribute;

            if (attribute.ValueType is not (AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray) ||
                attribute.ValueCkRecordId == null ||
                !ckCacheService.TryGetCkRecord(tenantId, attribute.ValueCkRecordId, out var recordGraph))
            {
                yield break;
            }

            current = recordGraph;
        }
    }

    private static IEnumerable<string> SegmentNames(string path)
    {
        return path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(segment => segment.Split('[')[0].ToPascalCase())
            .Where(segment => segment.Length > 0);
    }

    private static IEnumerable<(string Path, string Operation)> CollectPaths(RtEntityQueryOptions queryOptions)
    {
        foreach (var path in CollectFilterPaths(queryOptions))
        {
            yield return path;
        }

        foreach (var sortOrder in queryOptions.SortOrders ?? [])
        {
            yield return (sortOrder.AttributePath, SecretQueryGuard.SortOperation);
        }

        foreach (var path in queryOptions.AttributeSearchFilter?.AttributePaths ?? [])
        {
            yield return (path, SecretQueryGuard.AttributeSearchOperation);
        }

        if (queryOptions.ResultAggregation != null)
        {
            foreach (var path in AggregationPaths(queryOptions.ResultAggregation))
            {
                yield return (path, SecretQueryGuard.AggregationOperation);
            }
        }

        if (queryOptions.FieldAggregation != null)
        {
            foreach (var path in queryOptions.FieldAggregation.GroupByAttributePathList)
            {
                yield return (path, SecretQueryGuard.GroupByOperation);
            }

            foreach (var path in AggregationPaths(queryOptions.FieldAggregation))
            {
                yield return (path, SecretQueryGuard.AggregationOperation);
            }
        }
    }

    private static IEnumerable<(string Path, string Operation)> CollectFilterPaths(FieldFilterCriteria criteria)
    {
        foreach (var fieldFilter in criteria.FieldFilters ?? [])
        {
            yield return (fieldFilter.AttributePath, $"filter operator '{fieldFilter.Operator}'");
        }

        foreach (var nested in criteria.NestedFilters ?? [])
        {
            foreach (var path in CollectFilterPaths(nested))
            {
                yield return path;
            }
        }
    }

    private static IEnumerable<string> AggregationPaths(AggregationInput aggregationInput)
    {
        return aggregationInput.CountAttributePathList
            .Concat(aggregationInput.MinValueAttributePathList)
            .Concat(aggregationInput.MaxValueAttributePathList)
            .Concat(aggregationInput.AvgAttributePathList)
            .Concat(aggregationInput.SumAttributePathList);
    }

    private static CkTypeGraph? TryGetType(ICkCacheService ckCacheService, string tenantId, RtCkId<CkTypeId> ckTypeId)
    {
        return ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var ckTypeGraph) ? ckTypeGraph : null;
    }

    private static string LastName(string path)
    {
        var name = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault() ?? string.Empty;
        return name.Split('[')[0].ToPascalCase();
    }

    /// <summary>
    ///     <c>Container.Member</c> (PascalCase) for every record-valued attribute whose record has a withheld member
    ///     (<c>ClientSecrets.Value</c>, <c>ApiSecrets.Value</c>, <c>UserTokens.Value</c>), and the container names
    ///     themselves (a path that ends on the whole record reaches the value).
    /// </summary>
    private static WithheldPathSet WithheldPaths(ICkCacheService ckCacheService, string tenantId,
        IEnumerable<CkTypeAttributeGraph> attributes)
    {
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var containers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            if (attribute.ValueCkRecordId == null ||
                !ckCacheService.TryGetCkRecord(tenantId, attribute.ValueCkRecordId, out var record) || record == null)
            {
                continue;
            }

            foreach (var member in record.AllAttributes.Values.Where(m => m.IsWithheldValue))
            {
                paths.Add($"{attribute.AttributeName}.{member.AttributeName}");
            }

            if (RecordReachesWithheld(ckCacheService, tenantId, attribute.ValueCkRecordId, []))
            {
                containers.Add(attribute.AttributeName);
            }
        }

        return new WithheldPathSet(paths, containers);
    }

    /// <summary>The withheld <c>Container.Member</c> pairs and the containers that reach a withheld value.</summary>
    private sealed class WithheldPathSet(IReadOnlySet<string> pairs, IReadOnlySet<string> containers)
    {
        public int Count => pairs.Count + Containers.Count;
        public IReadOnlySet<string> Containers { get; } = containers;
        public bool Contains(string pair) => pairs.Contains(pair);
    }

    private sealed class HiddenNameSet(IReadOnlySet<string> hidden, IReadOnlySet<string> secret,
        WithheldPathSet withheldPaths)
    {
        public IReadOnlySet<string> Hidden { get; } = hidden;
        public IReadOnlySet<string> Secret { get; } = secret;
        public WithheldPathSet WithheldPaths { get; } = withheldPaths;
    }
}
