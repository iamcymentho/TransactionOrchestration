using FluentAssertions;
using TransactionOrchestration.Domain.Exceptions;
using TransactionOrchestration.Domain.ValueObjects;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.ValueObjects;

public sealed class MoneyTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-0.01)]
    [InlineData(-1)]
    [InlineData(-1000000)]
    public void An_amount_must_be_strictly_positive(decimal amount)
    {
        var create = () => Money.Create(amount, Currency.Ngn);

        create.Should().Throw<DomainValidationException>()
            .Which.PropertyName.Should().Be("Amount");
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(1)]
    [InlineData(1000.50)]
    [InlineData(999999999999.99)]
    public void A_positive_amount_within_the_currency_scale_is_accepted(decimal amount)
    {
        var money = Money.Create(amount, Currency.Ngn);

        money.Amount.Should().Be(amount);
        money.Currency.Should().Be(Currency.Ngn);
    }

    [Theory]
    [InlineData(100.001)]
    [InlineData(0.005)]
    [InlineData(1.23456789)]
    public void An_amount_with_more_decimal_places_than_the_currency_permits_is_rejected(decimal amount)
    {
        // Not pedantry. Something downstream would have to round this, and rounding
        // someone else's money without saying so is precisely what an auditor asks about.
        var create = () => Money.Create(amount, Currency.Ngn);

        create.Should().Throw<DomainValidationException>()
            .WithMessage("*decimal place*");
    }

    [Fact]
    public void Equality_covers_amount_and_currency_together()
    {
        var ngn = Money.Create(1000.00m, Currency.Ngn);
        var sameNumberDifferentCurrency = Money.Create(1000.00m, Currency.Usd);
        var identical = Money.Create(1000.00m, Currency.Ngn);

        identical.Should().Be(ngn);
        sameNumberDifferentCurrency.Should().NotBe(ngn,
            "1,000 naira and 1,000 dollars are not the same sum, and the reversal rule depends on this");
    }

    [Fact]
    public void Trailing_zeroes_do_not_affect_equality()
    {
        // decimal keeps its scale, so 1000.0 and 1000.00 are distinct representations of
        // an equal value. The reversal rule compares values, and must not be defeated by
        // how a channel happened to format the number.
        Money.Create(1000.0m, Currency.Ngn).Should().Be(Money.Create(1000.00m, Currency.Ngn));
    }

    [Fact]
    public void An_unsupported_currency_code_is_rejected()
    {
        var create = () => Money.Create(100m, "CHF");

        create.Should().Throw<DomainValidationException>()
            .WithMessage("*not a supported currency*");
    }

    [Fact]
    public void ToString_shows_the_amount_at_the_currency_scale()
    {
        Money.Create(1000.5m, Currency.Ngn).ToString().Should().Be("1000.50 NGN");
    }
}
