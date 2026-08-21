namespace TransactionOrchestration.Domain.Transactions;

/// <summary>
/// The complete set of legal state transitions, as data.
/// </summary>
/// <remarks>
/// <para>
/// The table is keyed by <see cref="TransactionType"/> as well as by the current
/// status, because payments and reversals do not share a lifecycle. A payment can
/// reach <see cref="TransactionStatus.ReversalPending"/> and
/// <see cref="TransactionStatus.Reversed"/>; a reversal can reach neither, because a
/// reversal cannot itself be reversed. Collapsing the two into one table would make
/// "reverse a reversal" a legal transition that some other code has to remember to
/// forbid.
/// </para>
/// <para>
/// Exposed publicly and read-only so that the domain tests can assert the whole table
/// against an independently written specification. That matters: a test that asks the
/// state machine which transitions are legal and then checks the entity agrees with it
/// proves only that the entity consults the table, not that the table is correct.
/// <c>TransactionStateMachineTests</c> hardcodes its own copy of the intended
/// transitions and compares, so a wrong edge here fails there.
/// </para>
/// </remarks>
public static class TransactionStateMachine
{
    private static readonly IReadOnlyDictionary<TransactionStatus, IReadOnlySet<TransactionStatus>> PaymentTransitions =
        new Dictionary<TransactionStatus, IReadOnlySet<TransactionStatus>>
        {
            // Settlement returns one of three answers, and each has a state.
            [TransactionStatus.Pending] = Set(
                TransactionStatus.Successful,
                TransactionStatus.Failed,
                TransactionStatus.Indeterminate),

            // Reconciliation is the ONLY way out of Indeterminate, and it resolves to a
            // definite answer. There is deliberately no edge back to Pending: "try the
            // debit again" is not a recovery, it is a second debit.
            [TransactionStatus.Indeterminate] = Set(
                TransactionStatus.Successful,
                TransactionStatus.Failed),

            // Reversal is permitted only from Successful.
            [TransactionStatus.Successful] = Set(TransactionStatus.ReversalPending),

            // The cascade. A payment leaves ReversalPending only when its reversal row
            // reaches a terminal state:
            //   reversal Successful -> Reversed
            //   reversal Failed     -> Successful  (retry now permitted again)
            // The second edge is what stops a failed reversal from stranding the parent
            // forever. Without it the filtered unique index's `Status <> 'Failed'`
            // filter would still allow a new reversal row, but the parent would no
            // longer be Successful, so the reversal would be refused by the domain — the
            // parent, not the index, would be the thing blocking retries.
            [TransactionStatus.ReversalPending] = Set(
                TransactionStatus.Reversed,
                TransactionStatus.Successful),

            [TransactionStatus.Failed] = Set(),
            [TransactionStatus.Reversed] = Set(),
        };

    private static readonly IReadOnlyDictionary<TransactionStatus, IReadOnlySet<TransactionStatus>> ReversalTransitions =
        new Dictionary<TransactionStatus, IReadOnlySet<TransactionStatus>>
        {
            [TransactionStatus.Pending] = Set(
                TransactionStatus.Successful,
                TransactionStatus.Failed,
                TransactionStatus.Indeterminate),

            [TransactionStatus.Indeterminate] = Set(
                TransactionStatus.Successful,
                TransactionStatus.Failed),

            // Both terminal. A reversal is never reversed.
            [TransactionStatus.Successful] = Set(),
            [TransactionStatus.Failed] = Set(),

            // Unreachable for this type; present so the table is total and the tests can
            // assert that they are empty rather than merely absent.
            [TransactionStatus.ReversalPending] = Set(),
            [TransactionStatus.Reversed] = Set(),
        };

    /// <summary>
    /// The states a transaction of the given type may move to from the given state.
    /// Empty for terminal and unreachable states.
    /// </summary>
    public static IReadOnlySet<TransactionStatus> AllowedTransitionsFrom(
        TransactionType type,
        TransactionStatus from)
    {
        var table = type switch
        {
            TransactionType.Payment => PaymentTransitions,
            TransactionType.Reversal => ReversalTransitions,
            _ => null,
        };

        if (table is null || !table.TryGetValue(from, out var allowed))
        {
            return Set();
        }

        return allowed;
    }

    public static bool IsTransitionAllowed(
        TransactionType type,
        TransactionStatus from,
        TransactionStatus to) =>
        AllowedTransitionsFrom(type, from).Contains(to);

    /// <summary>
    /// True when no transition leads out of this state for this type.
    /// </summary>
    public static bool IsTerminal(TransactionType type, TransactionStatus status) =>
        AllowedTransitionsFrom(type, status).Count == 0;

    private static HashSet<TransactionStatus> Set(params TransactionStatus[] statuses) => [.. statuses];
}
