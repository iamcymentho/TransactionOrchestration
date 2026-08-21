using FluentValidation;
using Microsoft.Extensions.Options;
using TransactionOrchestration.Application.Configuration;
using TransactionOrchestration.Domain.Transactions;
using TransactionOrchestration.Domain.ValueObjects;

namespace TransactionOrchestration.Application.Transactions.CreateTransaction;

/// <summary>
/// Rejects requests that could never succeed, with all their problems reported at once.
/// </summary>
/// <remarks>
/// <para>
/// This does not replace the domain's own rules and is not the only thing enforcing them.
/// <c>Money.Create</c> still refuses a zero amount even if this validator is bypassed. The
/// difference is what a caller gets back: the validator can report every field that is
/// wrong in one 400, where the domain throws on the first one it meets.
/// </para>
/// <para>
/// Duplicating a handful of rules is the price of that, and it is worth paying. The rule
/// that must never be duplicated is uniqueness — checking whether a reference exists here
/// would be a race, and the unique index is what actually decides it.
/// </para>
/// </remarks>
public sealed class CreateTransactionValidator : AbstractValidator<CreateTransactionCommand>
{
    public CreateTransactionValidator(IOptions<TransactionPolicyOptions> policyOptions)
    {
        ArgumentNullException.ThrowIfNull(policyOptions);
        var policy = policyOptions.Value;

        RuleFor(command => command.CustomerId)
            .NotEmpty().WithMessage("A customer identifier is required.")
            .MaximumLength(CustomerId.MaxLength);

        RuleFor(command => command.Reference)
            .NotEmpty().WithMessage("A transaction reference is required.")
            .MinimumLength(TransactionReference.MinLength)
            .MaximumLength(TransactionReference.MaxLength)
            .Matches("^[A-Za-z0-9_-]+$")
            .WithMessage("Reference may contain only letters, digits, hyphen and underscore.");

        RuleFor(command => command.Amount)
            .GreaterThan(0m).WithMessage("Amount must be greater than zero.");

        When(command => policy.MaximumAmount > 0m, () =>
            RuleFor(command => command.Amount)
                .LessThanOrEqualTo(policy.MaximumAmount)
                .WithMessage($"Amount must not exceed {policy.MaximumAmount}."));

        RuleFor(command => command.Currency)
            .NotEmpty().WithMessage("A currency is required.")
            .Must(code => Currency.TryFromCode(code, out _))
            .WithMessage(_ => $"Currency must be one of: {string.Join(", ", Currency.All.Select(c => c.Code))}.")
            .DependentRules(() =>
                RuleFor(command => command.Currency)
                    .Must(code => Currency.TryFromCode(code, out var currency) && policy.IsCurrencyEnabled(currency))
                    .WithMessage(_ =>
                        $"Currency is not enabled for this service. Enabled: {string.Join(", ", policy.DescribeEnabledCurrencies())}."));

        // Scale is checked here as well as in Money.Create so that "1000.999 NGN" comes
        // back as a field-level validation error rather than a bare domain exception.
        RuleFor(command => command)
            .Must(command =>
                !Currency.TryFromCode(command.Currency, out var currency) ||
                decimal.Round(command.Amount, currency.DecimalPlaces) == command.Amount)
            .WithName(nameof(CreateTransactionCommand.Amount))
            .WithMessage(command =>
            {
                Currency.TryFromCode(command.Currency, out var currency);
                return $"{currency?.Code} permits {currency?.DecimalPlaces} decimal place(s).";
            });

        RuleFor(command => command.Channel)
            .NotEqual(Channel.Unspecified).WithMessage("A channel is required.")
            .IsInEnum().WithMessage("Channel is not recognised.")
            .DependentRules(() =>
                RuleFor(command => command.Channel)
                    .Must(policy.IsChannelEnabled)
                    .WithMessage(_ =>
                        $"Channel is not enabled for this service. Enabled: {string.Join(", ", policy.DescribeEnabledChannels())}."));

        RuleFor(command => command.Actor).NotEmpty();
        RuleFor(command => command.CorrelationId).NotEmpty();
    }
}
