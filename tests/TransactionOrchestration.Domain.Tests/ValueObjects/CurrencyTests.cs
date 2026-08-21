using FluentAssertions;
using TransactionOrchestration.Domain.Exceptions;
using TransactionOrchestration.Domain.ValueObjects;
using Xunit;

namespace TransactionOrchestration.Domain.Tests.ValueObjects;

public sealed class CurrencyTests
{
    [Theory]
    [InlineData("NGN")]
    [InlineData("USD")]
    [InlineData("GBP")]
    [InlineData("EUR")]
    public void The_four_supported_currencies_resolve(string code)
    {
        Currency.FromCode(code).Code.Should().Be(code);
    }

    [Theory]
    [InlineData("ngn")]
    [InlineData("Usd")]
    [InlineData(" gbp ")]
    public void Resolution_is_case_and_whitespace_insensitive(string code)
    {
        // Channels are inconsistent about casing. Rejecting "ngn" would be pedantry
        // dressed up as validation — it is unambiguous what was meant.
        Currency.FromCode(code).Should().Be(Currency.FromCode(code.Trim().ToUpperInvariant()));
    }

    [Theory]
    [InlineData("CHF")]
    [InlineData("JPY")]
    [InlineData("XXX")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("NGNN")]
    public void An_unknown_code_is_rejected(string code)
    {
        var resolve = () => Currency.FromCode(code);

        resolve.Should().Throw<DomainValidationException>();
    }

    [Fact]
    public void TryFromCode_reports_failure_without_throwing()
    {
        Currency.TryFromCode("CHF", out _).Should().BeFalse();
        Currency.TryFromCode(null, out _).Should().BeFalse();
        Currency.TryFromCode("NGN", out var ngn).Should().BeTrue();
        ngn.Should().Be(Currency.Ngn);
    }

    [Fact]
    public void Every_supported_currency_declares_its_minor_units()
    {
        // The reason the set lives in the domain rather than in configuration: without a
        // minor-unit rule the domain cannot decide whether an amount is well-formed, so
        // it cannot accept a currency it has never been told about.
        Currency.All.Should().HaveCount(4);
        Currency.All.Should().OnlyContain(c => c.DecimalPlaces >= 0 && c.DecimalPlaces <= 4);
        Currency.Ngn.DecimalPlaces.Should().Be(2);
    }

    [Fact]
    public void Currencies_compare_by_code()
    {
        Currency.FromCode("NGN").Should().Be(Currency.Ngn);
        (Currency.FromCode("NGN") == Currency.Ngn).Should().BeTrue();
        (Currency.Ngn == Currency.Usd).Should().BeFalse();
        (Currency.Ngn != Currency.Usd).Should().BeTrue();
    }
}
