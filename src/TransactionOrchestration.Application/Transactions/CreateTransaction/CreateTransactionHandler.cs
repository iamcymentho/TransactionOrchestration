using Microsoft.Extensions.Logging;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Application.Exceptions;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Application.Transactions.CreateTransaction;

/// <summary>
/// Accepts a payment and persists it as <see cref="TransactionStatus.Pending"/>.
/// </summary>
/// <remarks>
/// <para>
/// This handler does not settle. Settlement — the synchronous call to the core banking
/// port, its three-second budget, and the <c>Indeterminate</c> outcome a timeout produces
/// — arrives in phase 8. Until then a created transaction stays Pending, which is a state
/// the reconciliation sweep already understands.
/// </para>
/// <para>
/// It also does not commit. It runs inside the idempotency executor's transaction, so
/// <see cref="IUnitOfWork.SaveChangesAsync"/> flushes without committing and the executor
/// commits once, after the response has been recorded against the idempotency key.
/// </para>
/// </remarks>
public sealed class CreateTransactionHandler
{
    private readonly ITransactionRepository _transactions;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITransactionIdGenerator _ids;
    private readonly TimeProvider _clock;
    private readonly ILogger<CreateTransactionHandler> _logger;

    public CreateTransactionHandler(
        ITransactionRepository transactions,
        IUnitOfWork unitOfWork,
        ITransactionIdGenerator ids,
        TimeProvider clock,
        ILogger<CreateTransactionHandler> logger)
    {
        _transactions = transactions;
        _unitOfWork = unitOfWork;
        _ids = ids;
        _clock = clock;
        _logger = logger;
    }

    public async Task<TransactionDto> HandleAsync(
        CreateTransactionCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        var customerId = CustomerId.Create(command.CustomerId);
        var reference = TransactionReference.Create(command.Reference);
        var amount = Money.Create(command.Amount, command.Currency);

        // The clock is read once, here, and the same instant stamps the transaction and
        // every audit entry this request writes. Reading it again further down would put
        // microsecond drift into an audit trail for no reason.
        var now = _clock.GetUtcNow();

        var auditContext = AuditContext.Create(
            command.Actor,
            command.Channel,
            command.CorrelationId,
            now);

        var transaction = Transaction.Initiate(
            _ids.NewId(),
            customerId,
            reference,
            amount,
            command.Channel,
            auditContext);

        _transactions.Add(transaction);

        // Deliberately not pre-checked with a SELECT. Two concurrent creates would both
        // find nothing and both proceed; the unique index is what actually decides, so we
        // let it decide and the unit of work translates its answer.
        await _unitOfWork.SaveChangesAsync(cancellationToken);

        // No customer identifier and no amount in this log line. Neither is needed to
        // operate the service — the transaction id and correlation id locate everything —
        // and both are exactly what must not appear outside the audit trail. Phase 10 adds
        // the enricher that enforces this rather than relying on each author to remember.
        _logger.TransactionAccepted(transaction.Id, command.Channel, transaction.Status);

        return TransactionDto.From(transaction);
    }
}

/// <summary>
/// Source-generated log methods.
/// </summary>
/// <remarks>
/// <c>LoggerMessage</c> rather than <c>LogInformation</c> because this runs on the create
/// path at every transaction. The generated method checks whether the level is enabled
/// before touching its arguments and avoids boxing the enum parameters, so a disabled log
/// level costs a branch instead of an allocation.
/// </remarks>
internal static partial class CreateTransactionLog
{
    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Information,
        Message = "Accepted transaction {TransactionId} from {Channel} as {Status}.")]
    public static partial void TransactionAccepted(
        this ILogger logger,
        Guid transactionId,
        Channel channel,
        TransactionStatus status);
}
