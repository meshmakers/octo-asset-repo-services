using System.Collections;
using System.Reflection;
using System.Text.Json.Serialization;
using GraphQL;
using GraphQL.Builders;
using GraphQL.Resolvers;
using GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Caches;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Inputs;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Types.Scalars;
using Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using ObjectExtensions = GraphQL.ObjectExtensions;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

internal static class Helpers
{
    internal static ITenantContext GetTenantContext(IDictionary<string, object?> context)
    {
        ITenantContext? tenantContext = null;
        if (context is GraphQlUserContext userContext)
        {
            tenantContext = userContext.TenantContext;
        }

        // Client tried to use an invalid tenant
        if (tenantContext == null)
        {
            throw new InvalidOperationException("Invalid request. Please check your client configuration.");
        }

        return tenantContext;
    }

    /// <summary>
    ///     Builds the security context of the calling principal for repository sessions (RtCreatedBy
    ///     stamping and data-level permissions, AB#4969). Fail-closed: an unauthenticated caller yields
    ///     an empty user context, never the system context. Carries the principal kind of the caller
    ///     (AB#8705, <see cref="Security.CallerPrincipalKind" />) for types with a <c>writeAccess</c> block.
    /// </summary>
    internal static Runtime.Contracts.RtSecurityContext GetSecurityContext(IDictionary<string, object?> context)
    {
        return GetSecurityContext((context as GraphQlUserContext)?.User);
    }

    /// <summary>
    ///     Builds the security context directly from a claims principal — used by REST surfaces
    ///     (e.g. the large-binary download gate, AB#4985) that have no GraphQL user context.
    /// </summary>
    internal static Runtime.Contracts.RtSecurityContext GetSecurityContext(
        System.Security.Claims.ClaimsPrincipal? user)
    {
        if (user?.Identity?.IsAuthenticated != true)
        {
            return Runtime.Contracts.RtSecurityContext.ForUser(null, null);
        }

        // "sub" may be remapped by the inbound-claim mapping; client-credentials tokens carry
        // client_id instead of a subject.
        var subjectId = user.FindFirst("sub")?.Value
                        ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                        ?? user.FindFirst("client_id")?.Value;
        // Role claims may arrive under the identity's RoleClaimType (JwtBearer default inbound
        // mapping) or under the JWT short name "role" (handlers with MapInboundClaims = false) —
        // read both, like "sub" above.
        var roles = user.Identities
            .SelectMany(i => i.FindAll(i.RoleClaimType).Concat(i.FindAll("role")))
            .Select(c => c.Value)
            .Distinct()
            .ToArray();

        // AB#8705: person or client, from the token (types with a writeAccess block, AB#8574, check it).
        // The client id names the caller in the engine's default writer rule log lines; it grants nothing.
        return Runtime.Contracts.RtSecurityContext.ForUser(subjectId, roles,
            Security.CallerPrincipalKind.Resolve(user)) with { ClientId = GetTokenClientId(user) };
    }

    /// <summary>
    ///     The OAuth client the caller's validated token was issued to: the value of its <c>client_id</c> claim, for
    ///     client-credentials, delegated (the acting service account) and user tokens (the application the user signed
    ///     in with) alike. Only the claim named exactly <c>client_id</c> counts — never <c>sub</c>, <c>azp</c> or another
    ///     claim — and only from authenticated identities of the principal. A token without one, with only blank values,
    ///     with several different values, or with a value longer than <see cref="MaxLoggableClientIdLength" /> or
    ///     containing a control, format (bidi, zero-width), line or paragraph separator character yields <c>null</c> (the engine logs <c>none</c>), so a client name can never
    ///     forge or flood a log line. Feeds only <see cref="Runtime.Contracts.RtSecurityContext.ClientId" />, which the
    ///     engine uses to name the caller in service log lines.
    /// </summary>
    internal static string? GetTokenClientId(System.Security.Claims.ClaimsPrincipal user)
    {
        // Ordinal on purpose: ClaimsPrincipal.FindAll(string) ignores case and would take "Client_Id" as well.
        var values = user.Identities
            .Where(i => i.IsAuthenticated)
            .SelectMany(i => i.Claims)
            .Where(c => string.Equals(c.Type, "client_id", StringComparison.Ordinal))
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (values.Count != 1)
        {
            return null;
        }

        var value = values[0];
        return value.Length > MaxLoggableClientIdLength || value.Any(IsUnloggable) ? null : value;
    }

    /// <summary>
    ///     Characters a log viewer may break a line on or reorder text by: control characters, line and paragraph
    ///     separators and format characters (bidi overrides, zero-width characters).
    /// </summary>
    private static bool IsUnloggable(char c) =>
        char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Control
            or System.Globalization.UnicodeCategory.Format
            or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator;

    /// <summary>The longest client id the session carries for log lines (the engine cuts at the same length).</summary>
    internal const int MaxLoggableClientIdLength = 128;


    internal static FieldType Field<TSourceType>(this ComplexGraphType<TSourceType> complexGraphType,
        string name,
        string? description = null,
        IGraphType? graphType = null,
        QueryArguments? arguments = null,
        Func<IResolveFieldContext<TSourceType>, object?>? resolve = null,
        string? deprecationReason = null)
    {
        return complexGraphType.AddField(new FieldType
        {
            Name = name,
            Description = description,
            DeprecationReason = deprecationReason,
            ResolvedType = graphType,
            Arguments = arguments,
            Resolver = resolve != null ? new FuncFieldResolver<TSourceType, object>(resolve) : null
        });
    }

    internal static FieldType FieldAsync<TSourceType>(this ComplexGraphType<TSourceType> complexGraphType,
        string name,
        string? description = null,
        IGraphType? graphType = null,
        QueryArguments? arguments = null,
        Func<IResolveFieldContext<TSourceType>, ValueTask<object?>>? resolve = null,
        string? deprecationReason = null)
    {
        return complexGraphType.AddField(new FieldType
        {
            Name = name,
            Description = description,
            DeprecationReason = deprecationReason,
            ResolvedType = graphType,
            Arguments = arguments,
            Resolver = resolve != null ? new FuncFieldResolver<TSourceType, object>(resolve) : null
        });
    }

    internal static FieldType FieldAsyncByType<TSourceType>(this ComplexGraphType<TSourceType> complexGraphType,
        string name,
        string? description = null,
        Type? graphType = null,
        QueryArguments? arguments = null,
        Func<IResolveFieldContext<TSourceType>, ValueTask<object?>>? resolve = null,
        string? deprecationReason = null)
    {
        return complexGraphType.AddField(new FieldType
        {
            Name = name,
            Description = description,
            DeprecationReason = deprecationReason,
            Type = graphType,
            Arguments = arguments,
            Resolver = resolve != null ? new FuncFieldResolver<TSourceType, object>(resolve) : null
        });
    }

    public static ConnectionBuilder<TSourceType> Connection<TNodeType, TGraphType, TSourceType>(
        this ComplexGraphType<TNodeType> complexGraphType, IGraphTypesCache graphTypesCache, TGraphType itemType,
        string connectionName)
        where TGraphType : IGraphType
    {
        var type = graphTypesCache.GetOrCreateConnection(itemType);

        var connectionBuilder = ConnectionBuilder<TSourceType>.Create<TGraphType>(connectionName);
        connectionBuilder.FieldType.ResolvedType = type;
        complexGraphType.AddField(connectionBuilder.FieldType);
        return connectionBuilder;
    }

    public static ConnectionBuilder<TSourceType> AssociationField<TSourceType>(
        this ComplexGraphType<TSourceType> complexGraphType,
        IGraphTypesCache graphTypesCache, string name, IReadOnlyList<RtCkId<CkTypeId>> allowedTypes,
        RtCkId<CkTypeId> originCkId, RtCkId<CkTypeId> queryBaseType,
        RtCkId<CkAssociationRoleId> roleId, GraphDirections graphDirection, bool isToOne)
    {
        DynamicConnectionType connectionType;

        // Check if there's a cached connection type from an interface (for inherited associations)
        // This ensures implementing types use the same connection type as the interface
        // IMPORTANT: We must also check that the cached connection has the same allowedTypes,
        // because different types may have associations with the same queryBaseType and name
        // but different target types (e.g., VehicleReading->parent->Vehicle vs Vehicle->parent->OperatingFacility)
        if (graphTypesCache.TryGetInterfaceAssociationConnection(queryBaseType, name, allowedTypes, out var cachedConnectionType) &&
            cachedConnectionType != null)
        {
            connectionType = cachedConnectionType;
        }
        else
        {
            var graphTypes = allowedTypes.Select(graphTypesCache.GetType).ToList();

            // Create a union type for all allowed target types
            // Use queryBaseType for the name since it describes the target types (e.g., Vehicle -> Car, Truck)
            // This makes the union name consistent regardless of which type creates it first
            var unionTypeName = $"{queryBaseType.GetGraphQlPascalCaseName()}_{name}{Statics.GraphQlUnionSuffix}";
            var unionType = new RtEntityUnionType(
                unionTypeName,
                $"Union of types derived from {queryBaseType.SemanticVersionedFullName} for {name} association",
                graphTypes);

            // Create connection type for the union
            connectionType = graphTypesCache.GetOrCreateConnection(unionType);
        }

        // Create a single connection field with ckTypeId filter argument
        var connectionBuilder = ConnectionBuilder<TSourceType>.Create<RtEntityUnionType>(name);
        connectionBuilder.FieldType.ResolvedType = connectionType;

        // Add metadata for resolver
        connectionBuilder.FieldType.Metadata[Statics.OriginCkId] = originCkId;
        connectionBuilder.FieldType.Metadata[Statics.RoleId] = roleId;
        connectionBuilder.FieldType.Metadata[Statics.GraphDirection] = graphDirection;
        connectionBuilder.FieldType.Metadata[Statics.AllowedTypes] = allowedTypes;
        connectionBuilder.FieldType.Metadata[Statics.QueryBaseType] = queryBaseType;

        // The unbounded-query guard checks every navigation; only a to-one navigation is exempt.
        connectionBuilder.FieldType.Metadata[Statics.NestedNavigation] = RuntimeQueryEntryPoint.NestedTypedNavigation;
        connectionBuilder.FieldType.Metadata[Statics.NavigationToOne] = isToOne;

        complexGraphType.AddField(connectionBuilder.FieldType);
        return connectionBuilder;
    }

    public static ConnectionBuilder<TSourceType> AddMetadata<TSourceType>(
        this ConnectionBuilder<TSourceType> builder,
        string key, object value)
    {
        builder.FieldType.Metadata.Add(key, value);
        return builder;
    }

    /// <summary>
    ///     Adds an association field to an interface type.
    ///     Similar to AssociationField but without resolvers (interfaces don't have resolvers).
    ///     The connection type is cached so implementing types can reuse it.
    /// </summary>
    /// <param name="interfaceGraphType">The interface type to add the field to</param>
    /// <param name="graphTypesCache">The graph types cache</param>
    /// <param name="name">The field name (navigation property name)</param>
    /// <param name="allowedTypes">The concrete types that can be returned</param>
    /// <param name="baseCkTypeId">The CK type ID used for cache key (must match queryBaseType for cache lookup to work)</param>
    /// <param name="queryBaseType">The target type of the association (used for union naming)</param>
    public static FieldType InterfaceAssociationField<TSourceType>(
        this InterfaceGraphType<TSourceType> interfaceGraphType,
        IGraphTypesCache graphTypesCache, string name, IReadOnlyList<RtCkId<CkTypeId>> allowedTypes,
        RtCkId<CkTypeId> baseCkTypeId, RtCkId<CkTypeId> queryBaseType)
    {
        // Get or create the connection type, caching it so implementing types can reuse it
        // Important: Use the same cache key format that AssociationField uses for lookup
        var connectionType = graphTypesCache.GetOrCreateInterfaceAssociationConnection(
            baseCkTypeId, name, allowedTypes, () =>
            {
                var graphTypes = allowedTypes.Select(graphTypesCache.GetType).ToList();

                // Create a union type for all allowed target types
                // Use queryBaseType for the name since it describes the target types
                var unionTypeName = $"{queryBaseType.GetGraphQlPascalCaseName()}_{name}{Statics.GraphQlUnionSuffix}";
                var unionType = new RtEntityUnionType(
                    unionTypeName,
                    $"Union of types derived from {queryBaseType.SemanticVersionedFullName} for {name} association",
                    graphTypes);

                // Create connection type for the union
                return graphTypesCache.GetOrCreateConnection(unionType);
            });

        // Add field to interface without a resolver (implementing types provide resolution)
        // Include the same arguments as concrete types so that queries on interface types
        // can use all filter capabilities (searchFilter, fieldFilter, sortOrder, etc.)
        var fieldType = new FieldType
        {
            Name = name,
            ResolvedType = connectionType,
            Arguments = new QueryArguments(
                new QueryArgument<IntGraphType> { Name = "first", Description = "Returns the first n elements from the list." },
                new QueryArgument<StringGraphType> { Name = "after", Description = "Returns the elements in the list that come after the specified cursor." },
                new QueryArgument<NonNullGraphType<ListGraphType<NonNullGraphType<StringGraphType>>>> { Name = Statics.CkTypeIdsArg, Description = "Filter by multiple CK type IDs (can include base types to include all derived types)." },
                new QueryArgument<OctoObjectIdType> { Name = Statics.RtIdArg, Description = "Returns the entity with the given rtId." },
                new QueryArgument<ListGraphType<OctoObjectIdType>> { Name = Statics.RtIdsArg, Description = "Returns entities with the given rtIds." },
                new QueryArgument<SearchFilterDtoType> { Name = Statics.SearchFilterArg, Description = "Filters items based on text search" },
                new QueryArgument<ListGraphType<SortDtoType>> { Name = Statics.SortOrderArg, Description = "Sort order for items" },
                new QueryArgument<ListGraphType<FieldFilterDtoType>> { Name = Statics.FieldFilterArg, Description = "Filters items based on field compare" },
                new QueryArgument<ResultAggregationInputDtoType> { Name = Statics.AggregationsArg, Description = "Aggregations description" }
            )
        };

        interfaceGraphType.AddField(fieldType);
        return fieldType;
    }

    public static FieldBuilder<TSourceType, TReturnType> Metadata<TSourceType, TReturnType>(
        this FieldBuilder<TSourceType, TReturnType> builder,
        string key, object value)

    {
        builder.FieldType.Metadata.Add(key, value);
        return builder;
    }

    public static FieldType AddMetadata(this FieldType fieldType,
        string key, object value)
    {
        fieldType.Metadata.Add(key, value);
        return fieldType;
    }


    public static T ToObjectWithWithUnknownProperties<T>(this IDictionary<string, object?> source,
        out Dictionary<string, object?> unmappedDictionary)
        where T : class, new()
    {
        return (T)source.ToObjectWithWithUnknownProperties(typeof(T), out unmappedDictionary);
    }

    /// <summary>
    ///     Creates a new instance of the indicated type, populating it with the dictionary.
    /// </summary>
    /// <param name="source">The source of values.</param>
    /// <param name="type">The type to create.</param>
    /// <param name="unmappedDictionary">The dictionary of values that were not mapped to properties.</param>
    private static object ToObjectWithWithUnknownProperties(this IDictionary<string, object?> source, Type type,
        out Dictionary<string, object?> unmappedDictionary)
    {
        var obj = Activator.CreateInstance(type);
        if (obj == null)
        {
            throw new InvalidOperationException($"Could not create instance of type {type.FullName}");
        }

        Dictionary<string, object?>? extensionDataDictionary = null;
        unmappedDictionary = new Dictionary<string, object?>();

        foreach (var item in source)
        {
            var propertyType = type.GetProperty(item.Key,
                BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance);
            if (propertyType != null)
            {
                var value = item.Value.GetPropertyValue2(propertyType.PropertyType);
                propertyType.SetValue(obj, value, null);
            }
            else
            {
                if (extensionDataDictionary == null)
                {
                    var dictionaryType = type.GetProperties().FirstOrDefault(prop =>
                        Attribute.IsDefined(prop, typeof(JsonExtensionDataAttribute)));

                    if (dictionaryType != null)
                    {
                        extensionDataDictionary = new Dictionary<string, object?>();
                        dictionaryType.SetValue(obj, extensionDataDictionary, null);
                    }
                }

                if (extensionDataDictionary != null)
                {
                    extensionDataDictionary.Add(item.Key.ToPascalCase(), item.Value);
                }
                else
                {
                    unmappedDictionary.Add(item.Key, item.Value);
                }
            }
        }

        return obj;
    }

    /// <summary>
    ///     Converts the indicated value into a type that is compatible with fieldType.
    /// </summary>
    /// <param name="propertyValue">The value to be converted.</param>
    /// <param name="fieldType">The desired type.</param>
    /// <remarks>There is special handling for strings, IEnumerable&lt;T&gt;, Nullable&lt;T&gt;, and Enum.</remarks>
    private static object? GetPropertyValue2(this object? propertyValue, Type fieldType)
    {
        // Short-circuit conversion if the property value already
        if (fieldType.IsInstanceOfType(propertyValue))
        {
            return propertyValue;
        }

        if (fieldType.FullName == "System.Object")
        {
            return propertyValue;
        }

        var enumerableInterface = fieldType.Name == "IEnumerable`1"
            ? fieldType
            : fieldType.GetInterface("IEnumerable`1");

        if (fieldType.Name != "String"
            && enumerableInterface != null)
        {
            IList newArray;
            var elementType = enumerableInterface.GetGenericArguments()[0];
            var underlyingType = Nullable.GetUnderlyingType(elementType) ?? elementType;
            var implementsIList = fieldType.GetInterface("IList") != null;

            if (implementsIList && !fieldType.IsArray)
            {
                var list = Activator.CreateInstance(fieldType);
                if (list == null || !(list is IList myList))
                {
                    throw new InvalidOperationException($"Could not create instance of type {fieldType.FullName}");
                }

                newArray = myList;
            }
            else
            {
                var genericListType = typeof(List<>).MakeGenericType(elementType);
                var list = Activator.CreateInstance(genericListType);

                if (list == null || !(list is IList myList))
                {
                    throw new InvalidOperationException($"Could not create instance of type {fieldType.FullName}");
                }

                newArray = myList;
            }

            if (!(propertyValue is IEnumerable valueList))
            {
                return newArray;
            }

            foreach (var listItem in valueList)
            {
                newArray.Add(listItem == null ? null : GetPropertyValue2(listItem, underlyingType));
            }

            if (fieldType.IsArray)
            {
                var array = Array.CreateInstance(elementType, newArray.Count);
                newArray.CopyTo(array, 0);
                return array;
            }

            return newArray;
        }

        var value = propertyValue;

        var nullableFieldType = Nullable.GetUnderlyingType(fieldType);

        // if this is a nullable type and the value is null, return null
        if (nullableFieldType != null && value == null)
        {
            return null;
        }

        if (nullableFieldType != null)
        {
            fieldType = nullableFieldType;
        }

        if (propertyValue is Dictionary<string, object?> objects)
        {
            return ToObjectWithWithUnknownProperties(objects, fieldType, out _);
        }

        if (fieldType.GetTypeInfo().IsEnum)
        {
            if (value == null)
            {
                var enumNames = Enum.GetNames(fieldType);
                value = enumNames[0];
            }

            if (!ObjectExtensions.IsDefinedEnumValue(fieldType, value))
            {
                throw new ExecutionError($"Unknown value '{value}' for enum '{fieldType.Name}'.");
            }

            var str = value.ToString();
            if (!string.IsNullOrWhiteSpace(str))
            {
                value = Enum.Parse(fieldType, str, true);
            }
        }

        return ConvertValue(value, fieldType);
    }

    private static object? ConvertValue(object? value, Type targetType)
    {
        return ValueConverter.ConvertTo(value, targetType);
    }
}