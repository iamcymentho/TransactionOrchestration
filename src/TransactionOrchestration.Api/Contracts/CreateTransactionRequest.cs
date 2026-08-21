using System.ComponentModel.DataAnnotations;

namespace TransactionOrchestration.Api.Contracts;

/// <summary>
/// Body of <c>POST /v1/transactions</c>.
/// </summary>
/// <remarks>
/// Every property is nullable, including the ones that are required. That is deliberate:
/// if <c>Amount</c> were a non-nullable <c>decimal</c>, an omitted field would bind to
/// <c>0</c> and be reported as "amount must be greater than zero", which sends an
/// integrator looking for a value they never sent. Nullable lets the validator distinguish
/// "missing" from "wrong" and say so.
/// </remarks>
public sealed record CreateTransactionRequest
{
    /// <summary>Identifier of the customer, as known to the calling system.</summary>
    /// <example>CUST-00099213</example>
    public string? CustomerId { get; init; }

    /// <summary>
    /// The caller's own reference for this transaction. Must be unique for this customer;
    /// a collision is answered with 409, not with an idempotent replay.
    /// </summary>
    /// <example>MB-20260821-000199</example>
    public string? Reference { get; init; }

    /// <summary>Amount to move. Strictly positive, within the currency's minor units.</summary>
    /// <example>15000.00</example>
    [Range(typeof(decimal), "0", "79228162514264337593543950335")]
    public decimal? Amount { get; init; }

    /// <summary>ISO 4217 code. One of NGN, USD, GBP, EUR, subject to configuration.</summary>
    /// <example>NGN</example>
    public string? Currency { get; init; }

    /// <summary>
    /// Originating channel: MobileBanking, InternetBanking, Merchant, AgencyBanking or
    /// Internal.
    /// </summary>
    /// <example>MobileBanking</example>
    public string? Channel { get; init; }
}
