using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;

#pragma warning disable 1591

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL;

[Serializable]
public class OctoGraphQLException : Exception
{
    //
    // For guidelines regarding the creation of new exception types, see
    //    http://msdn.microsoft.com/library/default.asp?url=/library/en-us/cpgenref/html/cpconerrorraisinghandlingguidelines.asp
    // and
    //    http://msdn.microsoft.com/library/default.asp?url=/library/en-us/dncscol/html/csharp07192001.asp
    //

    public OctoGraphQLException()
    {
    }

    public OctoGraphQLException(string message) : base(message)
    {
    }

    public OctoGraphQLException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>
    ///     AB#5670: a generated CK method mutation field would replace or duplicate a field of the type's mutation
    ///     type. The schema of the tenant is not built (never a silent overwrite). The message names the type and
    ///     the method.
    /// </summary>
    internal static Exception CkMethodFieldNameClash(string ckTypeId, string qualifiedMethodId, string fieldName)
    {
        return new OctoGraphQLException(
            $"The GraphQL field '{fieldName}' generated for the method '{qualifiedMethodId}' of the CK type " +
            $"'{ckTypeId}' clashes with another field of the mutation type of '{ckTypeId}'. " +
            "Rename the method so that its field name is unique.");
    }

    internal static Exception AttributeValueTypeNotSupported(AttributeValueTypesDto valueType)
    {
        return new OctoGraphQLException($"Attribute value type {valueType} is not supported.");
    }

    /// <summary>
    ///     AB#5528: a Secret attribute only accepts a string. The message names the attribute and the CLR
    ///     type only - never the value.
    /// </summary>
    public static Exception InvalidSecretValue(string attributeName, string valueTypeName)
    {
        return new OctoGraphQLException(
            $"Secret attribute '{attributeName}' expects a string value, got a value of type '{valueTypeName}'. " +
            "Use 'clearSecretAttributes' to clear a secret.");
    }

    public static Exception RecordAttributeHasNoCkRecordId(string attributeName)
    {
        return new OctoGraphQLException($"Record attribute {attributeName} has no CkRecordId.");
    }

    public static Exception AttributeNameMetadataNotFound(string fieldDefinitionName)
    {
        return new OctoGraphQLException(
            $"Attribute name metadata not found for field definition {fieldDefinitionName}.");
    }

    public static Exception EnumAttributeHasNoCkEnumId(string attributeName)
    {
        return new OctoGraphQLException($"Enum attribute {attributeName} has no CkEnumId.");
    }

    public static Exception EnumValueNotFound(string attributeName, CkId<CkEnumId> ckEnumId, object value)
    {
        return new OctoGraphQLException(
            $"Enum value '{value}' is not defined in CkEnum '{ckEnumId}' for attribute '{attributeName}'.");
    }

    public static Exception InvalidEnumValueType(string attributeName, CkId<CkEnumId> ckEnumId, string valueTypeName)
    {
        return new OctoGraphQLException(
            $"Enum attribute '{attributeName}' (CkEnum '{ckEnumId}') expects a name (string) or integer key, " +
            $"but got a value of type '{valueTypeName}'.");
    }

    /// <summary>
    ///     An association of a generic mutation names a role that is not a navigation name of the entity's CK type.
    /// </summary>
    public static Exception UnknownAssociationRole(string roleName, string ckTypeId,
        IReadOnlyCollection<string> navigationNames)
    {
        var expectedNames = navigationNames.Count == 0
            ? "The type has no associations."
            : $"Use the navigation name of an association role of this type: {string.Join(", ", navigationNames)}.";
        return new OctoGraphQLException(
            $"Association role '{roleName}' is not a navigation name of CK type '{ckTypeId}'. {expectedNames}");
    }

    public static Exception SchemaCreationFailed(string tenantId, Exception exception)
    {
        return new OctoGraphQLException($"Schema creation failed for tenant {tenantId}.", exception);
    }

    public static Exception SchemaCreationFailed(string tenantId)
    {
        return new OctoGraphQLException($"Schema creation failed for tenant {tenantId}.");
    }

    public static Exception CkTypeIdUndefined()
    {
        return new OctoGraphQLException("CkTypeId is undefined.");
    }

    public static Exception StreamDataQueryInvalid(string[] requiredParameterNames)
    {
        return new OctoGraphQLException("StreamDataQuery is invalid. " +
                                        "RequiredParameterNames: " + string.Join(", ", requiredParameterNames));
    }

    public static Exception RtIdUndefined()
    {
        return new OctoGraphQLException("RtId is undefined.");
    }

    public static Exception CkRecordIdUndefined()
    {
        return new OctoGraphQLException("CkRecordId is undefined.");
    }

    public static Exception RtQueryNotFound(OctoObjectId queryRtId)
    {
        return new OctoGraphQLException($"RtQuery with RtId {queryRtId} not found.");
    }

    public static Exception InvalidQueryColumn(OctoObjectId rtQueryRtId, string attributePath)
    {
        return new OctoGraphQLException(
            $"Invalid query column for RtQuery with RtId '{rtQueryRtId}'. AttributePath: '{attributePath}'");
    }

    public static Exception InvalidColumnPaths(List<string> invalidColumnPaths)
    {
        return new OctoGraphQLException(
            $"Invalid column paths: {string.Join(", ", invalidColumnPaths)}");
    }

    /// <summary>
    ///     AB#7919: Integral integrates a numeric value over time; a text, boolean, enum or built-in column has no
    ///     value to integrate. The message names every offending column with its value type.
    /// </summary>
    public static Exception IntegralRequiresNumericColumns(IReadOnlyCollection<string> columns)
    {
        return new OctoGraphQLException(
            $"Integral requires a numeric column (Integer, Integer64, Double or a numeric computed column): {string.Join(", ", columns)}.");
    }

    /// <summary>
    ///     AB#7919: Integral is computed over the whole query window (aggregation and grouping queries); downsampling
    ///     buckets are not supported.
    /// </summary>
    public static Exception IntegralNotSupportedInDownsampling(string attributePath)
    {
        return new OctoGraphQLException(
            $"Integral on '{attributePath}' is not supported in downsampling queries; use an aggregation or grouping query with From and To.");
    }

    public static Exception LargeBinaryNotFound(OctoObjectId binaryId)
    {
        return new OctoGraphQLException($"Large binary with ID {binaryId} not found.");
    }

    public static Exception CkAssociationRoleIdUndefined()
    {
        return new OctoGraphQLException("CkAssociationRoleId is undefined.");
    }

    public static Exception DirectionNotSupported(GraphDirections sourceDirection)
    {
        return new OctoGraphQLException($"Direction {sourceDirection} is not supported.");
    }

    public static Exception UnknownUserContextType()
    {
        return new OctoGraphQLException("Unknown user context type.");
    }
}