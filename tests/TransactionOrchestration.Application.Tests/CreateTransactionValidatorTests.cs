using FluentAssertions;
using Microsoft.Extensions.Options;
using TransactionOrchestration.Application.Configuration;
using TransactionOrchestration.Application.Transactions.CreateTransaction;
using TransactionOrchestration.Domain.Transactions;
using Xunit;

namespace TransactionOrchestration.Application.Tests;

/// <summary>
/// The configurable half of the currency and channel rules.
/// </summary>
/// <remarks>
/// The domain owns which currencies exist, because a currency carries a minor-unit rule.
/// Configuration owns which of them this deployment accepts. These tests are about the
/// second half — the first is covered by <c>CurrencyTests</c> in the domain suite.
/// </remarks>
public sealed class CreateTransactionValidatorTests
{
    [Fact]
    public void An_empty_policy_permits_everything_the_domain_supports()
    {
        // A deployment with no opinion should not have to restate the defaults and then
        // drift from them.
        var validator = ValidatorWith(new TransactionPolicyOptions());

        foreach (var currency in new[] { "NGN", "USD", "GBP", "EUR" })
        {
            validator.Validate(Command(currency: currency)).IsValid
                .Should().BeTrue("{0} is supported by the domain and not excluded by policy", currency);
        }
    }

    [Fact]
    public void A_currency_the_domain_supports_can_be_switched_off_by_configuration()
    {
        var validator = ValidatorWith(new TransactionPolicyOptions
        {
            EnabledCurrencies = ["NGN", "USD"],
        });

        validator.Validate(Command(currency: "NGN")).IsValid.Should().BeTrue();

        var refused = validator.Validate(Command(currency: "GBP"));

        refused.IsValid.Should().BeFalse();
        refused.Errors.Should().Contain(error => error.ErrorMessage.Contains("not enabled"));
    }

    [Fact]
    public void A_currency_the_domain_does_not_know_is_refused_regardless_of_configuration()
    {
        // The asymmetry that makes the split defensible: policy can narrow the set, it
        // cannot widen it. CHF has no minor-unit rule in the domain, so no amount of
        // configuration can make it transactable.
        var validator = ValidatorWith(new TransactionPolicyOptions
        {
            EnabledCurrencies = ["CHF"],
        });

        validator.Validate(Command(currency: "CHF")).IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_channel_can_be_suspended_by_configuration()
    {
        // Suspending agency banking during an incident is an operational decision, made
        // operationally rather than by deployment.
        var validator = ValidatorWith(new TransactionPolicyOptions
        {
            EnabledChannels = ["MobileBanking", "InternetBanking"],
        });

        validator.Validate(Command(channel: Channel.MobileBanking)).IsValid.Should().BeTrue();
        validator.Validate(Command(channel: Channel.AgencyBanking)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void An_amount_above_the_configured_maximum_is_refused()
    {
        var validator = ValidatorWith(new TransactionPolicyOptions { MaximumAmount = 50_000m });

        validator.Validate(Command(amount: 50_000m)).IsValid.Should().BeTrue();
        validator.Validate(Command(amount: 50_000.01m)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void A_maximum_of_zero_disables_the_ceiling()
    {
        var validator = ValidatorWith(new TransactionPolicyOptions { MaximumAmount = 0m });

        validator.Validate(Command(amount: 100_000_000m)).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Scale_is_checked_against_the_currency_rather_than_a_fixed_number()
    {
        var validator = ValidatorWith(new TransactionPolicyOptions());

        validator.Validate(Command(amount: 100.99m)).IsValid.Should().BeTrue();
        validator.Validate(Command(amount: 100.999m)).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Every_problem_is_reported_at_once_rather_than_one_per_round_trip()
    {
        // The reason this validator exists alongside the domain's own rules. The domain
        // throws on the first failure it meets, which would make a caller fix one field
        // per request.
        var validator = ValidatorWith(new TransactionPolicyOptions());

        var result = validator.Validate(new CreateTransactionCommand
        {
            CustomerId = string.Empty,
            Reference = string.Empty,
            Amount = -1m,
            Currency = "XXX",
            Channel = Channel.Unspecified,
            Actor = string.Empty,
            CorrelationId = string.Empty,
        });

        result.IsValid.Should().BeFalse();
        result.Errors.Select(error => error.PropertyName).Distinct()
            .Should().HaveCountGreaterThan(4);
    }

    private static CreateTransactionValidator ValidatorWith(TransactionPolicyOptions policy) =>
        new(Options.Create(policy));

    private static CreateTransactionCommand Command(
        decimal amount = 1000.00m,
        string currency = "NGN",
        Channel channel = Channel.MobileBanking) => new()
        {
            CustomerId = "CUST-000001",
            Reference = "REF-000001",
            Amount = amount,
            Currency = currency,
            Channel = channel,
            Actor = "channel-user",
            CorrelationId = "corr-000001",
        };
}
