using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using TransactionOrchestration.Infrastructure.Identifiers;
using Xunit;

namespace TransactionOrchestration.Integration.Tests.Identifiers;

/// <summary>
/// Verifies the UUIDv7 layout against RFC 9562, and — more importantly — verifies that
/// the identifiers sort by creation time <i>in PostgreSQL's ordering</i>.
/// </summary>
/// <remarks>
/// These are unit tests with no container. They live in this project because it is the
/// only one that references Infrastructure; if Infrastructure accumulates more
/// non-database unit tests in phases 8-10, they should move to their own project.
/// </remarks>
public sealed class UuidV7TransactionIdGeneratorTests
{
    private static readonly DateTimeOffset Epoch = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_version_nibble_says_7()
    {
        var id = NewGenerator().NewId();

        (BigEndianBytes(id)[6] >> 4).Should().Be(0x7);
    }

    [Fact]
    public void The_variant_bits_say_RFC_9562()
    {
        var id = NewGenerator().NewId();

        // Top two bits of byte 8 must be 10.
        (BigEndianBytes(id)[8] & 0xC0).Should().Be(0x80);
    }

    [Fact]
    public void The_canonical_string_form_reports_version_7()
    {
        // Belt and braces: this is what a DBA sees in psql, and what any external tool
        // will use to identify the version.
        NewGenerator().NewId().ToString()[14].Should().Be('7');
    }

    [Fact]
    public void The_timestamp_prefix_round_trips_to_the_instant_it_was_generated()
    {
        var clock = new FakeTimeProvider(Epoch);
        var id = new UuidV7TransactionIdGenerator(clock).NewId();

        var bytes = BigEndianBytes(id);
        long recovered = 0;
        for (var i = 0; i < 6; i++)
        {
            recovered = (recovered << 8) | bytes[i];
        }

        recovered.Should().Be(Epoch.ToUnixTimeMilliseconds());
    }

    [Fact]
    public void Identifiers_sort_by_creation_time_in_the_orderings_PostgreSQL_uses()
    {
        // The whole reason for choosing v7. Note that this asserts big-endian byte order
        // and canonical string order — which is how PostgreSQL compares `uuid` — and
        // deliberately NOT Guid.CompareTo, whose field ordering is a .NET detail that
        // does not match the database's.
        var clock = new FakeTimeProvider(Epoch);
        var generator = new UuidV7TransactionIdGenerator(clock);

        // Spans ~3 seconds. The window matters: see the endianness test below for why a
        // sub-256ms window would make this assertion far weaker than it looks.
        var ids = new List<Guid>();
        for (var i = 0; i < 300; i++)
        {
            ids.Add(generator.NewId());
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        var byBytes = ids.OrderBy(BigEndianBytes, ByteSequenceComparer.Instance).ToList();
        byBytes.Should().Equal(ids, "big-endian byte order is how PostgreSQL compares uuid values");

        var byString = ids.OrderBy(id => id.ToString(), StringComparer.Ordinal).ToList();
        byString.Should().Equal(ids, "the canonical hex string orders identically to the bytes");
    }

    [Fact]
    public void Forgetting_bigEndian_would_destroy_the_ordering_and_the_ordering_test_would_catch_it()
    {
        // Guards the guard. The single most likely defect in this class is dropping
        // `bigEndian: true`, which silently destroys the ordering property — the entire
        // point of choosing v7 — while leaving every structural assertion above passing.
        //
        // THE TIME SPAN BELOW IS load-bearing, and this is the interesting part.
        //
        // Without bigEndian, the first three fields are byte-swapped, so the stored bytes
        // begin [ts3, ts2, ts1, ts0, ts5, ts4, ...]. Over a short window ts0..ts3 do not
        // change at all and ts5 — the fastest-moving byte — lands at position 4, where it
        // still increments monotonically. The broken identifiers therefore still sort
        // correctly until the low timestamp byte wraps, which takes 256 milliseconds.
        //
        // An ordering test that generated a few hundred identifiers milliseconds apart
        // would pass with the bug present. This one spans several seconds so the wrap
        // happens many times over.
        var clock = new FakeTimeProvider(Epoch);
        var generator = new UuidV7TransactionIdGenerator(clock);

        var ids = new List<Guid>();
        for (var i = 0; i < 300; i++)
        {
            ids.Add(generator.NewId());
            clock.Advance(TimeSpan.FromMilliseconds(10));
        }

        // Rebuild each identifier the way the endianness-blind constructor would have.
        var scrambled = ids.Select(id => new Guid(BigEndianBytes(id))).ToList();

        var scrambledInOrder = scrambled
            .OrderBy(g => g.ToByteArray(bigEndian: true), ByteSequenceComparer.Instance)
            .ToList();

        scrambledInOrder.Should().NotEqual(
            scrambled, "if this ever matches, the ordering assertion above proves nothing");
    }

    [Fact]
    public void Identifiers_generated_in_the_same_millisecond_are_still_unique()
    {
        // No intra-millisecond counter is used, so ordering within a millisecond is not
        // guaranteed — but uniqueness must be, and it comes from the 74 random bits.
        var clock = new FakeTimeProvider(Epoch);
        var generator = new UuidV7TransactionIdGenerator(clock);

        var ids = Enumerable.Range(0, 10_000).Select(_ => generator.NewId()).ToList();

        ids.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void The_random_tail_actually_varies()
    {
        // A degenerate or zeroed random section would leave the identifiers guessable
        // while every structural assertion above still passed.
        var clock = new FakeTimeProvider(Epoch);
        var generator = new UuidV7TransactionIdGenerator(clock);

        var tails = Enumerable.Range(0, 500)
            .Select(_ => Convert.ToHexString(BigEndianBytes(generator.NewId()).AsSpan(9, 7)))
            .ToHashSet(StringComparer.Ordinal);

        tails.Should().HaveCount(500, "the 56-bit tail must differ on every identifier");
    }

    [Fact]
    public void Two_generators_sharing_a_clock_do_not_collide()
    {
        var clock = new FakeTimeProvider(Epoch);
        var first = new UuidV7TransactionIdGenerator(clock);
        var second = new UuidV7TransactionIdGenerator(clock);

        var ids = Enumerable.Range(0, 1_000)
            .SelectMany(_ => new[] { first.NewId(), second.NewId() })
            .ToList();

        ids.Should().OnlyHaveUniqueItems(
            "instances are stateless, so horizontal scaling must not introduce collisions");
    }

    private static UuidV7TransactionIdGenerator NewGenerator() =>
        new(new FakeTimeProvider(Epoch));

    private static byte[] BigEndianBytes(Guid id) => id.ToByteArray(bigEndian: true);

    private sealed class ByteSequenceComparer : IComparer<byte[]>
    {
        public static readonly ByteSequenceComparer Instance = new();

        public int Compare(byte[]? x, byte[]? y) =>
            x is null || y is null ? 0 : x.AsSpan().SequenceCompareTo(y.AsSpan());
    }
}

