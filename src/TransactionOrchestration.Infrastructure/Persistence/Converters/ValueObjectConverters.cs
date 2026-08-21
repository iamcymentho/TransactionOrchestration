using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Infrastructure.Persistence.Converters;

/// <summary>
/// Maps the domain's value objects onto plain columns.
/// </summary>
/// <remarks>
/// Every conversion here goes through the value object's own factory on the way back
/// out, not around it. That matters: rows written by an older version of the code, or by
/// a DBA, are validated on read rather than trusted. If a reference in the database no
/// longer satisfies the domain's rules, we want to know at load time and not when it
/// reaches something that assumed it was well-formed.
/// </remarks>
internal static class ValueObjectConverters
{
    public static readonly ValueConverter<CustomerId, string> CustomerId =
        new(id => id.Value, value => Domain.ValueObjects.CustomerId.Create(value));

    public static readonly ValueConverter<TransactionReference, string> TransactionReference =
        new(reference => reference.Value, value => Domain.ValueObjects.TransactionReference.Create(value));

    public static readonly ValueConverter<Currency, string> Currency =
        new(currency => currency.Code, code => Domain.ValueObjects.Currency.FromCode(code));

    /// <summary>
    /// Audit metadata to <c>jsonb</c>.
    /// </summary>
    /// <remarks>
    /// The domain models this as <c>IReadOnlyDictionary&lt;string, string&gt;</c> so that
    /// it owes nothing to a serialisation library. Turning it into JSON is this layer's
    /// job, which is why the converter lives here rather than the property being typed as
    /// a JSON document upstream.
    /// </remarks>
    public static readonly ValueConverter<IReadOnlyDictionary<string, string>, string> Metadata =
        new(
            metadata => JsonSerializer.Serialize(metadata, JsonOptions),
            json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
                    ?? new Dictionary<string, string>());

    /// <summary>
    /// Change-tracking comparer for the metadata dictionary.
    /// </summary>
    /// <remarks>
    /// Without this, EF compares the dictionary by reference and would consider every
    /// loaded audit entry modified on every save. On an append-only table protected by a
    /// trigger that raises on UPDATE, that is not a performance nuisance — it is an
    /// exception at commit time on an unrelated write.
    /// </remarks>
    public static readonly ValueComparer<IReadOnlyDictionary<string, string>> MetadataComparer =
        new(
            (left, right) => Equivalent(left, right),
            metadata => metadata.Aggregate(
                0,
                (hash, pair) => HashCode.Combine(hash, pair.Key.GetHashCode(StringComparison.Ordinal), pair.Value.GetHashCode(StringComparison.Ordinal))),
            metadata => new Dictionary<string, string>(metadata, StringComparer.Ordinal));

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static bool Equivalent(
        IReadOnlyDictionary<string, string>? left,
        IReadOnlyDictionary<string, string>? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Count != right.Count)
        {
            return false;
        }

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var otherValue) ||
                !string.Equals(pair.Value, otherValue, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}
