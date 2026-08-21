using TransactionOrchestration.Domain.Transactions;

namespace TransactionOrchestration.Application.Transactions;

/// <summary>
/// The shape a transaction is reported in.
/// </summary>
/// <remarks>
/// A projection, not the aggregate. Serialising <see cref="Transaction"/> directly would
/// publish the domain model as the API contract — every rename becomes a breaking change
/// for five channels, and the audit trail would ride along on every response.
/// <para>
/// Enums are surfaced as strings. A channel integrating against this should read
/// <c>"Indeterminate"</c>, not <c>4</c>, and reordering an enum must never silently
/// reinterpret an existing integration.
/// </para>
/// </remarks>
public sealed record TransactionDto
{
    public required Guid Id { get; init; }

    public required string Type { get; init; }

    public required string CustomerId { get; init; }

    public required string Reference { get; init; }

    public required decimal Amount { get; init; }

    public required string Currency { get; init; }

    public required string Channel { get; init; }

    public required string Status { get; init; }

    /// <summary>Set only on a reversal, pointing at the transaction it reverses.</summary>
    public Guid? OriginalTransactionId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset UpdatedAt { get; init; }

    public static TransactionDto From(Transaction transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        return new TransactionDto
        {
            Id = transaction.Id,
            Type = transaction.Type.ToString(),
            CustomerId = transaction.CustomerId.Value,
            Reference = transaction.Reference.Value,
            Amount = transaction.Amount.Amount,
            Currency = transaction.Amount.Currency.Code,
            Channel = transaction.Channel.ToString(),
            Status = transaction.Status.ToString(),
            OriginalTransactionId = transaction.OriginalTransactionId,
            CreatedAt = transaction.CreatedAt,
            UpdatedAt = transaction.UpdatedAt,
        };
    }
}
