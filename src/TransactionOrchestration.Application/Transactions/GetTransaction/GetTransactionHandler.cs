using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Application.Exceptions;

namespace TransactionOrchestration.Application.Transactions.GetTransaction;

/// <summary>
/// Reads one transaction by identifier.
/// </summary>
/// <remarks>
/// No caching, deliberately, and this is a decision worth being able to defend rather
/// than an omission. Transaction status is the thing channels poll after a timeout, which
/// is exactly the moment it is changing. A cache with any TTL at all would serve
/// <c>Pending</c> for a transaction that has settled, or — far worse — <c>Successful</c>
/// for one that has since been reversed. Correctness of financial state beats read
/// latency; the index makes the read cheap enough that there is nothing to buy.
/// </remarks>
public sealed class GetTransactionHandler
{
    private readonly ITransactionRepository _transactions;

    public GetTransactionHandler(ITransactionRepository transactions) => _transactions = transactions;

    public async Task<TransactionDto> HandleAsync(Guid transactionId, CancellationToken cancellationToken)
    {
        var transaction = await _transactions.FindByIdAsync(transactionId, cancellationToken)
                          ?? throw TransactionNotFoundException.For(transactionId);

        return TransactionDto.From(transaction);
    }
}
