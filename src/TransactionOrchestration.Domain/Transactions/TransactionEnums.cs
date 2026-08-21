namespace TransactionOrchestration.Domain.Transactions;

/// <summary>
/// Discriminates the two kinds of row in the Transactions table.
/// </summary>
/// <remarks>
/// A reversal is a first-class financial record with its own identifier, reference,
/// actor and timestamp — not a status flip on the original. An auditor asking "who
/// reversed this, when, and under what reference" needs a row to point at.
/// </remarks>
public enum TransactionType
{
    Unspecified = 0,
    Payment = 1,
    Reversal = 2,
}

/// <summary>
/// The six lifecycle states. There are exactly six, and each one has something that
/// produces it and something that consumes it.
/// </summary>
public enum TransactionStatus
{
    Unspecified = 0,

    /// <summary>Accepted and persisted; settlement not yet attempted or not yet returned.</summary>
    Pending = 1,

    /// <summary>Settled. The only state from which a payment may be reversed.</summary>
    Successful = 2,

    /// <summary>Settlement was refused. Terminal.</summary>
    Failed = 3,

    /// <summary>
    /// The settlement call timed out and the outcome is genuinely unknown — the debit
    /// may or may not have happened downstream.
    /// <para>
    /// This resolves to Successful or Failed only through reconciliation against the
    /// core banking system. It is never resolved by retrying the debit: a retry out of
    /// Indeterminate is how a customer gets charged twice.
    /// </para>
    /// </summary>
    Indeterminate = 4,

    /// <summary>
    /// A reversal has been initiated against this payment and has not yet reached a
    /// terminal state. Applies to payments only.
    /// </summary>
    ReversalPending = 5,

    /// <summary>The reversal settled. Terminal. Applies to payments only.</summary>
    Reversed = 6,
}

/// <summary>
/// The digital channel a request arrived through.
/// </summary>
/// <remarks>
/// A plain enum rather than a value object, unlike <see cref="ValueObjects.Currency"/>,
/// because a channel carries no data of its own — there is no per-channel rule for the
/// domain to consult. Which channels a deployment currently accepts is configuration,
/// enforced in the Application layer; which channels exist at all is a code change,
/// because a new channel means new integration work regardless.
/// </remarks>
public enum Channel
{
    Unspecified = 0,
    MobileBanking = 1,
    InternetBanking = 2,
    Merchant = 3,
    AgencyBanking = 4,

    /// <summary>
    /// Internal systems, including the reconciliation sweep and the outbox dispatcher.
    /// Audit entries written by the worker carry this channel.
    /// </summary>
    Internal = 5,
}

/// <summary>
/// What the core banking system said, or failed to say, about a settlement attempt.
/// </summary>
public enum SettlementOutcome
{
    Unspecified = 0,

    /// <summary>Downstream confirmed the movement of funds.</summary>
    Succeeded = 1,

    /// <summary>Downstream explicitly refused. A definite answer.</summary>
    Failed = 2,

    /// <summary>
    /// No answer — timeout, connection reset, or an ambiguous response. Maps to
    /// <see cref="TransactionStatus.Indeterminate"/>.
    /// </summary>
    Uncertain = 3,
}
