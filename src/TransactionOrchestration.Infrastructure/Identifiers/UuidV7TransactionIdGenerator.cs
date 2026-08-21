using System.Security.Cryptography;
using TransactionOrchestration.Application.Abstractions;

namespace TransactionOrchestration.Infrastructure.Identifiers;

/// <summary>
/// Generates RFC 9562 UUID version 7 identifiers: a 48-bit Unix millisecond timestamp
/// followed by 74 bits of cryptographically secure randomness.
/// </summary>
/// <remarks>
/// <para>
/// This lives in Infrastructure because the reason for it is PostgreSQL. Time-ordered
/// keys append to the right-hand edge of the primary-key B-tree instead of scattering
/// across it, which at five million rows a day is the difference between a hot index
/// tail and random I/O over a working set that does not fit in cache.
/// </para>
/// <para>
/// <b>On .NET 8.</b> <c>Guid.CreateVersion7()</c> arrived in .NET 8's successor, so the
/// layout is assembled by hand here. It is about fifteen lines and fully specified, so
/// taking a third-party package for it would add a supply-chain dependency to a bank's
/// build for no benefit. When this service moves to a framework that has it built in,
/// this class becomes a one-line delegation and the port does not change.
/// </para>
/// <para>
/// <b>Enumeration resistance.</b> The timestamp prefix is not a secret — the API returns
/// <c>CreatedAt</c> anyway — and the remaining 74 bits come from
/// <see cref="RandomNumberGenerator"/>, not <c>Random.Shared</c>. That distinction is
/// load-bearing: a non-cryptographic PRNG is seedable and predictable from prior output,
/// which would turn "unguessable identifier" into a claim the code does not support.
/// </para>
/// <para>
/// <b>No intra-millisecond counter.</b> RFC 9562 offers an optional monotonic counter in
/// <c>rand_a</c> for ordering within a single millisecond. It is not used here. At the
/// planning peak of ~500 TPS there is roughly one insert every two milliseconds, and
/// identifiers minted in the same millisecond land on the same index page regardless of
/// their relative order — so a counter would buy nothing for locality while adding
/// shared mutable state to a hot path. Nothing in this service orders by identifier
/// alone: keyset pagination sorts on <c>(CreatedAt, Id)</c>, where <c>Id</c> is only a
/// deterministic tiebreaker.
/// </para>
/// </remarks>
public sealed class UuidV7TransactionIdGenerator : ITransactionIdGenerator
{
    private readonly TimeProvider _timeProvider;

    public UuidV7TransactionIdGenerator(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public Guid NewId()
    {
        // RFC 9562 §5.7 layout, big-endian:
        //
        //   bytes 0..5   unix_ts_ms   48 bits
        //   byte  6      version (high nibble = 0111) | rand_a high 4 bits
        //   byte  7      rand_a low 8 bits
        //   byte  8      variant (top 2 bits = 10) | rand_b high 6 bits
        //   bytes 9..15  rand_b remaining 56 bits
        Span<byte> bytes = stackalloc byte[16];

        // Fill everything with CSPRNG output first, then overwrite the structured
        // fields. Doing it in this order means a field added later is random by default
        // rather than zero by default.
        RandomNumberGenerator.Fill(bytes);

        var unixMilliseconds = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

        bytes[0] = (byte)(unixMilliseconds >> 40);
        bytes[1] = (byte)(unixMilliseconds >> 32);
        bytes[2] = (byte)(unixMilliseconds >> 24);
        bytes[3] = (byte)(unixMilliseconds >> 16);
        bytes[4] = (byte)(unixMilliseconds >> 8);
        bytes[5] = (byte)unixMilliseconds;

        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x70);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);

        // bigEndian: true is essential and easy to miss. The default Guid(byte[])
        // constructor interprets the first three fields in the host's endianness, which
        // on x86 reverses them — the timestamp would end up scrambled across the middle
        // of the value and the ordering property, the entire point of UUIDv7, would be
        // silently lost. PostgreSQL compares uuid values as a big-endian byte string.
        return new Guid(bytes, bigEndian: true);
    }
}
