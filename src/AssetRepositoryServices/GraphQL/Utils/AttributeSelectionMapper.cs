using GraphQL;
using GraphQL.Types;
using GraphQLParser.AST;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>
///     Maps the GraphQL selection set of a runtime-entity connection to the attribute selection of the engine
///     (<see cref="RtEntityQueryOptions.SelectAttributes" />), so that a query reads only the
///     attributes its client asked for.
/// </summary>
/// <remarks>
///     <para>
///         The mapper walks the entities of the connection (<c>items</c>, <c>nodes</c>, <c>edges.node</c>) with their
///         aliases, named fragments and inline fragments, for every object type the items can have (a union or an
///         interface: each possible type). A typed attribute field is mapped to its CK attribute through the field
///         metadata <see cref="Statics.AttributeGraphType" />, never through the field name; the generic
///         <c>attributes(attributeNames: [...])</c> maps to the names it lists.
///     </para>
///     <para>
///         <b>Fail open.</b> Typed getters of an unselected attribute throw, and a field resolver that reads an
///         attribute the selection left out would return a missing value. So the mapper selects only when it can name
///         every attribute the selection reads: a field it does not know (a field added to the entity types later, a
///         generic <c>attributes</c> without <c>attributeNames</c> or with a value it cannot read, an unknown
///         connection field) returns <c>null</c>, and the query reads every attribute as before. Known fields that
///         read no attribute: the system fields, <c>constructionKitType</c>, <c>__typename</c>, the navigations (they
///         read with their own options) and the optional interface members a type does not assign (always null).
///     </para>
///     <para>
///         <c>@skip</c> and <c>@include</c> are not evaluated: a skipped field still selects its attribute - more data,
///         never a missing value.
///     </para>
/// </remarks>
internal static class AttributeSelectionMapper
{
    /// <summary>The fields of a connection that do not return entities and read no attribute of them.</summary>
    private static readonly HashSet<string> ConnectionFieldsWithoutEntities = new(StringComparer.Ordinal)
    {
        "totalCount", "pageInfo", "aggregation", "aggregations", "fieldAggregations", "__typename"
    };

    /// <summary>The fields of an entity type that read no CK attribute (system fields, CK type, type name).</summary>
    private static readonly HashSet<string> EntityFieldsWithoutAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "__typename", "rtId", "ckTypeId", "rtCreationDateTime", "rtChangedDateTime", "rtWellKnownName",
        "rtCreatedBy", "rtDisplayName", "rtDisplayDescription", "rtVersion", "constructionKitType"
    };

    /// <summary>
    ///     Test hook: switches the mapping off for the current async flow, so a test can compare a projected read with
    ///     the unprojected one.
    /// </summary>
    internal static readonly AsyncLocal<bool> DisabledForTest = new();

    /// <summary>
    ///     Test hook: called for every connection the mapper looked at, with the field path of the connection and the
    ///     attribute selection (<c>null</c> = fail open, every attribute is read).
    /// </summary>
    internal static readonly AsyncLocal<Action<string, IReadOnlyList<string>?>?> ObserverForTest = new();

    /// <summary>
    ///     Adds the attributes the selection set of <paramref name="context" /> (a runtime-entity connection) reads to
    ///     <paramref name="queryOptions" />; a selection the mapper cannot resolve exactly leaves the options as they
    ///     are (every attribute is read).
    /// </summary>
    internal static RtEntityQueryOptions SelectRequestedAttributes(this IResolveFieldContext context,
        RtEntityQueryOptions queryOptions)
    {
        if (DisabledForTest.Value)
        {
            return queryOptions;
        }

        var attributes = GetRequestedAttributes(context);
        ObserverForTest.Value?.Invoke(string.Join(".", context.ResponsePath), attributes);
        return attributes == null ? queryOptions : queryOptions.SelectAttributes(attributes);
    }

    /// <summary>
    ///     The rows of a persisted or transient query: they read only the attributes of their column and group-by
    ///     paths, but only when every column, group-by, filter, search and sort path of the query is a plain root
    ///     attribute (or a system field) of <paramref name="queriedType" />. Any other path - a navigation
    ///     (<c>-&gt;</c>), an association meta path (<c>::</c>), a record sub-path, an index, a name the type does not
    ///     have - or an unknown type leaves the options as they are (fail open: every attribute is read).
    /// </summary>
    internal static RtEntityQueryOptions SelectColumnAttributes(this IResolveFieldContext context,
        RtEntityQueryOptions queryOptions, IEnumerable<string?> columnPaths, CkTypeGraph? queriedType)
    {
        if (DisabledForTest.Value)
        {
            return queryOptions;
        }

        var paths = columnPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var responsePath = string.Join(".", context.ResponsePath);
        if (queriedType == null || !paths.Concat(QueryPaths(queryOptions)).All(p => IsPlainRootPath(p, queriedType)))
        {
            ObserverForTest.Value?.Invoke(responsePath, null);
            return queryOptions;
        }

        ObserverForTest.Value?.Invoke(responsePath, paths);
        return queryOptions.SelectAttributes(paths);
    }

    /// <summary>The system fields a query column, filter or sort may name; the engine always returns them.</summary>
    private static readonly HashSet<string> SystemColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "rtId", "ckTypeId", "rtWellKnownName", "rtCreationDateTime", "rtChangedDateTime", "rtCreatedBy",
        "rtDisplayName", "rtDisplayDescription", "rtVersion"
    };

    /// <summary>
    ///     Whether <paramref name="path" /> is a single name - letters, digits and underscores only - that is an
    ///     attribute or a system field of <paramref name="queriedType" />.
    /// </summary>
    internal static bool IsPlainRootPath(string? path, CkTypeGraph queriedType)
    {
        if (string.IsNullOrEmpty(path) || !path.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
        {
            return false;
        }

        return SystemColumns.Contains(path) ||
               queriedType.AllAttributesByName.Keys.Any(k => string.Equals(k, path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The filter, search, sort and geospatial paths of <paramref name="queryOptions" />.</summary>
    private static IEnumerable<string?> QueryPaths(RtEntityQueryOptions queryOptions)
    {
        foreach (var path in FieldFilterPaths(queryOptions))
        {
            yield return path;
        }

        foreach (var path in queryOptions.AttributeSearchFilter?.AttributePaths ?? [])
        {
            yield return path;
        }

        foreach (var sortOrder in queryOptions.SortOrders ?? [])
        {
            yield return sortOrder.AttributePath;
        }

        foreach (var geospatialFilter in queryOptions.GeospatialFilters ?? [])
        {
            yield return geospatialFilter.AttributeName;
        }
    }

    private static IEnumerable<string?> FieldFilterPaths(FieldFilterCriteria criteria)
    {
        foreach (var fieldFilter in criteria.FieldFilters ?? [])
        {
            yield return fieldFilter.AttributePath;
        }

        foreach (var nested in criteria.NestedFilters ?? [])
        {
            foreach (var path in FieldFilterPaths(nested))
            {
                yield return path;
            }
        }
    }

    /// <summary>
    ///     The CK attribute names the entities of the connection <paramref name="context" /> resolves need, sorted, or
    ///     <c>null</c> when the selection cannot be resolved exactly (fail open: every attribute is read).
    /// </summary>
    internal static IReadOnlyList<string>? GetRequestedAttributes(IResolveFieldContext context)
    {
        var connectionType = GetNamedType(context.Schema, context.FieldDefinition.ResolvedType);
        if (connectionType is not IObjectGraphType connectionObjectType || context.FieldAst.SelectionSet == null)
        {
            return null;
        }

        var walker = new Walker(context);
        return walker.WalkConnection(context.FieldAst.SelectionSet, connectionObjectType)
            ? walker.Attributes.OrderBy(a => a, StringComparer.Ordinal).ToList()
            : null;
    }

    private static IGraphType? GetNamedType(ISchema schema, IGraphType? graphType)
    {
        var current = graphType;
        while (current is IProvideResolvedType { ResolvedType: not null } wrapper)
        {
            current = wrapper.ResolvedType;
        }

        // A type reference that schema initialisation did not replace: look it up by name.
        if (current is GraphQLTypeReference reference)
        {
            current = schema.AllTypes[reference.TypeName];
        }

        return current;
    }

    private sealed class Walker(IResolveFieldContext context)
    {
        private readonly HashSet<string> _fragmentStack = new(StringComparer.Ordinal);

        internal HashSet<string> Attributes { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The selection of a connection: its entity lists and the edges.</summary>
        internal bool WalkConnection(GraphQLSelectionSet selectionSet, IObjectGraphType connectionType)
        {
            return WalkSelections(selectionSet, field =>
            {
                var name = field.Name.StringValue;
                if (ConnectionFieldsWithoutEntities.Contains(name))
                {
                    return true;
                }

                var fieldType = connectionType.GetField(name);
                if (fieldType == null)
                {
                    return false;
                }

                var namedType = GetNamedType(context.Schema, fieldType.ResolvedType);
                if (name is "items" or "nodes")
                {
                    return WalkEntities(field.SelectionSet, namedType);
                }

                if (name == "edges" && namedType is IObjectGraphType edgeType)
                {
                    return WalkEdges(field.SelectionSet, edgeType);
                }

                return false;
            });
        }

        private bool WalkEdges(GraphQLSelectionSet? selectionSet, IObjectGraphType edgeType)
        {
            return selectionSet == null || WalkSelections(selectionSet, field =>
            {
                var name = field.Name.StringValue;
                if (name is "cursor" or "__typename")
                {
                    return true;
                }

                var fieldType = edgeType.GetField(name);
                return name == "node" && fieldType != null &&
                       WalkEntities(field.SelectionSet, GetNamedType(context.Schema, fieldType.ResolvedType));
            });
        }

        /// <summary>The selection of the entities, for every object type they can have.</summary>
        private bool WalkEntities(GraphQLSelectionSet? selectionSet, IGraphType? entityType)
        {
            if (selectionSet == null)
            {
                return true;
            }

            IEnumerable<IObjectGraphType> objectTypes = entityType switch
            {
                IObjectGraphType objectType => [objectType],
                IAbstractGraphType abstractType => abstractType.PossibleTypes,
                _ => []
            };

            var any = false;
            foreach (var objectType in objectTypes)
            {
                any = true;
                if (!WalkEntityFields(selectionSet, objectType))
                {
                    return false;
                }
            }

            return any;
        }

        private bool WalkEntityFields(GraphQLSelectionSet selectionSet, IObjectGraphType objectType)
        {
            return WalkSelections(selectionSet, field => MapEntityField(field, objectType), objectType);
        }

        /// <summary>Maps one field of an entity of <paramref name="objectType" />; false = cannot be resolved.</summary>
        private bool MapEntityField(GraphQLField field, IObjectGraphType objectType)
        {
            var name = field.Name.StringValue;
            if (name == "__typename")
            {
                return true;
            }

            var fieldType = objectType.GetField(name);
            if (fieldType == null)
            {
                return false;
            }

            var attributeGraph = fieldType.GetMetadata<CkTypeAttributeGraph?>(Statics.AttributeGraphType);
            if (attributeGraph != null)
            {
                Attributes.Add(attributeGraph.AttributeName);
                return true;
            }

            if (EntityFieldsWithoutAttributes.Contains(fieldType.Name))
            {
                return true;
            }

            // Navigations read their targets with their own options and the origin by its rtId only.
            if (fieldType.HasMetadata(Statics.OriginCkId) || fieldType.HasMetadata(Statics.NestedNavigation) ||
                GetNamedType(context.Schema, fieldType.ResolvedType) is RtEntityGenericAssociationType)
            {
                return true;
            }

            if (objectType is RtEntityGenericDtoType && fieldType.Name == "attributes")
            {
                return MapGenericAttributes(field);
            }

            // An optional CK interface member this type does not assign resolves to null.
            return objectType.ResolvedInterfaces.Any(i =>
                i.GetField(name)?.GetMetadata<CkTypeAttributeGraph?>(Statics.AttributeGraphType) != null);
        }

        /// <summary><c>attributes(attributeNames: [...])</c>: exactly those names; without them every attribute.</summary>
        private bool MapGenericAttributes(GraphQLField field)
        {
            var argument = field.Arguments?.Items.FirstOrDefault(a =>
                a.Name.StringValue == Statics.AttributeNamesFilterArg);
            if (argument == null)
            {
                return false;
            }

            object? value = argument.Value switch
            {
                GraphQLListValue list => list.Values?.Select(v => v is GraphQLStringValue s ? s.Value.ToString() : null)
                    .ToList() ?? [],
                GraphQLStringValue single => new List<string?> { single.Value.ToString() },
                GraphQLVariable variable => context.Variables.ValueFor(variable.Name.StringValue, out var variableValue)
                    ? variableValue.Value
                    : null,
                _ => null
            };

            var names = value switch
            {
                string text => [text],
                IEnumerable<object?> items => items.Select(i => i as string).ToList(),
                _ => null
            };
            if (names == null || names.Any(n => n == null))
            {
                // Omitted, null, a null item or a value the mapper cannot read: every attribute (fail open).
                return false;
            }

            foreach (var attributeName in names)
            {
                // A blank name matches no attribute; it selects nothing.
                if (!string.IsNullOrWhiteSpace(attributeName))
                {
                    Attributes.Add(attributeName!);
                }
            }

            return true;
        }

        /// <summary>
        ///     Calls <paramref name="mapField" /> for every field of <paramref name="selectionSet" />, through inline
        ///     fragments and fragment spreads; with <paramref name="objectType" /> only through the fragments whose type
        ///     condition applies to it.
        /// </summary>
        private bool WalkSelections(GraphQLSelectionSet selectionSet, Func<GraphQLField, bool> mapField,
            IObjectGraphType? objectType = null)
        {
            foreach (var selection in selectionSet.Selections)
            {
                switch (selection)
                {
                    case GraphQLField field:
                        if (!mapField(field))
                        {
                            return false;
                        }

                        break;
                    case GraphQLInlineFragment inline:
                        if (Applies(inline.TypeCondition?.Type.Name.StringValue, objectType) &&
                            !WalkSelections(inline.SelectionSet, mapField, objectType))
                        {
                            return false;
                        }

                        break;
                    case GraphQLFragmentSpread spread:
                    {
                        var name = spread.FragmentName.Name.StringValue;
                        var definition = context.Document.Definitions.OfType<GraphQLFragmentDefinition>()
                            .FirstOrDefault(f => f.FragmentName.Name.StringValue == name);
                        if (definition == null || !_fragmentStack.Add(name))
                        {
                            return false;
                        }

                        try
                        {
                            if (Applies(definition.TypeCondition.Type.Name.StringValue, objectType) &&
                                !WalkSelections(definition.SelectionSet, mapField, objectType))
                            {
                                return false;
                            }
                        }
                        finally
                        {
                            _fragmentStack.Remove(name);
                        }

                        break;
                    }
                    default:
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        ///     Whether a fragment with <paramref name="typeCondition" /> applies to <paramref name="objectType" />: the
        ///     type itself, an interface it implements or a union that contains it. Above the entities (no object type)
        ///     every fragment is walked - more attributes, never fewer.
        /// </summary>
        private bool Applies(string? typeCondition, IObjectGraphType? objectType)
        {
            if (typeCondition == null || objectType == null || typeCondition == objectType.Name)
            {
                return true;
            }

            // The rule GraphQL.NET executes fragments with; a condition the schema does not know is walked too.
            return context.Schema.AllTypes[typeCondition] switch
            {
                null => true,
                IAbstractGraphType abstractType => abstractType.IsPossibleType(objectType),
                var conditionType => conditionType.Equals(objectType)
            };
        }
    }
}
