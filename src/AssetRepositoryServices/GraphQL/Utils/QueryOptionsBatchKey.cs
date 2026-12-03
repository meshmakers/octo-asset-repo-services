using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

namespace Meshmakers.Octo.Backend.AssetRepositoryServices.GraphQL.Utils;

/// <summary>
///     The part of a DataLoader batch key that stands for the query options of a nested navigation: a
///     deterministic text of their content, so the navigations of all parent entities with the same arguments share one
///     batch loader - one database round trip for the whole batch of origins.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="RtEntityQueryOptions" /> is a record, but its collections (<c>SortOrders</c>, <c>FieldFilters</c>,
///         <c>GeospatialFilters</c>, the aggregation inputs) are lists, which a record compares and hashes by reference.
///         Every resolver call builds its own options, so <c>GetHashCode()</c> differed for every parent as soon as a
///         sort, a field filter or an aggregation was given, and every origin got a batch loader of its own (N+1). A hash
///         in a key could also let two different option sets share a loader on a collision.
///     </para>
///     <para>
///         The text walks the public instance properties (sorted by name) and the items of collections; scalars,
///         strings, enums and value types are written with their type and their invariant text. Whatever the walk cannot
///         write safely (a cycle, a depth beyond <see cref="MaxDepth" />, a property that throws) makes the key unique
///         for this call: that loses the batching for it, never the correctness of a result.
///     </para>
/// </remarks>
internal static class QueryOptionsBatchKey
{
    private const int MaxDepth = 16;

    /// <summary>The batch key text of <paramref name="queryOptions" />.</summary>
    internal static string Create(RtEntityQueryOptions queryOptions)
    {
        var builder = new StringBuilder();
        try
        {
            Append(builder, queryOptions, 0, new HashSet<object>(ReferenceEqualityComparer.Instance));
            return builder.ToString();
        }
        catch (UnbatchableException)
        {
            return "unbatched:" + Guid.NewGuid().ToString("N");
        }
    }

    private static void Append(StringBuilder builder, object? value, int depth, HashSet<object> path)
    {
        if (depth > MaxDepth)
        {
            throw new UnbatchableException();
        }

        switch (value)
        {
            case null:
                builder.Append("null");
                return;
            case string text:
                AppendString(builder, text);
                return;
        }

        var type = value.GetType();
        if (type.IsEnum || type.IsPrimitive || value is decimal or DateTime or DateTimeOffset or TimeSpan or Guid)
        {
            // Dates in the round-trip form: the invariant default drops the fraction of a second and the kind, so two
            // filters a millisecond apart would share one loader.
            builder.Append(type.Name).Append(':').Append(value switch
            {
                DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
                DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)
            });
            return;
        }

        if (type.IsValueType)
        {
            // A value type of the platform whose own ToString writes its content (OctoObjectId: the hex id). Any other
            // struct (KeyValuePair, a struct without its own ToString) may write less than its content.
            if (!IsPlatformType(type) || type.GetMethod(nameof(ToString), Type.EmptyTypes)?.DeclaringType != type)
            {
                throw new UnbatchableException();
            }

            builder.Append(type.FullName).Append(':');
            AppendString(builder, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
            return;
        }

        // Only lists and arrays (ordered) and the platform's own classes are walked; a dictionary, a set, a JSON token
        // or any other foreign type is not batched.
        if (value is not IList && !IsPlatformType(type))
        {
            throw new UnbatchableException();
        }

        if (!path.Add(value))
        {
            throw new UnbatchableException();
        }

        try
        {
            if (value is IList items)
            {
                builder.Append('[');
                var first = true;
                foreach (var item in items)
                {
                    if (!first)
                    {
                        builder.Append(',');
                    }

                    first = false;
                    Append(builder, item, depth + 1, path);
                }

                builder.Append(']');
                return;
            }

            var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToList();
            if (properties.Count == 0)
            {
                // No public state to compare (a type that keeps its content private): never batch it with another.
                throw new UnbatchableException();
            }

            builder.Append(type.FullName).Append('{');
            foreach (var property in properties)
            {
                object? propertyValue;
                try
                {
                    propertyValue = property.GetValue(value);
                }
                catch (TargetInvocationException)
                {
                    throw new UnbatchableException();
                }

                builder.Append(property.Name).Append('=');
                Append(builder, propertyValue, depth + 1, path);
                builder.Append(';');
            }

            builder.Append('}');
        }
        finally
        {
            path.Remove(value);
        }
    }

    private static bool IsPlatformType(Type type) =>
        type.Namespace?.StartsWith("Meshmakers.", StringComparison.Ordinal) == true;

    // Quoted and escaped, so a value can never close its own field and forge the text of another.
    private static void AppendString(StringBuilder builder, string text)
    {
        builder.Append('"').Append(text.Replace("\\", "\\\\").Replace("\"", "\\\"")).Append('"');
    }

    private sealed class UnbatchableException : Exception;
}
