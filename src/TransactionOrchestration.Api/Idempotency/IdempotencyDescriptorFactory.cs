using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Api.Idempotency;

/// <summary>
/// Builds an <see cref="IdempotencyDescriptor"/> from an inbound HTTP request.
/// </summary>
/// <remarks>
/// Lives in the API layer because deciding what identifies a request is HTTP knowledge —
/// method, route template, route values, body. The Application layer receives the finished
/// descriptor and never sees an <c>HttpRequest</c>.
/// </remarks>
public sealed partial class IdempotencyDescriptorFactory
{
    public const string HeaderName = "Idempotency-Key";

    [System.Text.RegularExpressions.GeneratedRegex(@"\{version(:[^}]*)?\}")]
    private static partial System.Text.RegularExpressions.Regex VersionToken();

    /// <summary>
    /// Reads the key, hashes the request, and produces the descriptor.
    /// </summary>
    /// <exception cref="DomainValidationException">
    /// The header is missing or unusable. In a payments context an unguarded create is not
    /// acceptable, so this is a hard 400 rather than a silently-unprotected request.
    /// </exception>
    public async Task<IdempotencyDescriptor> CreateAsync(
        HttpContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var key = ReadKey(context);
        var endpoint = DescribeEndpoint(context);
        var hash = await ComputeHashAsync(context, endpoint, cancellationToken);

        return new IdempotencyDescriptor(key, endpoint, hash);
    }

    private static string ReadKey(HttpContext context)
    {
        var key = context.Request.Headers[HeaderName].ToString();

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new DomainValidationException(
                $"The {HeaderName} header is required. Retrying a create without one risks " +
                "moving money twice.")
            {
                PropertyName = HeaderName,
            };
        }

        key = key.Trim();

        // Bounded before it reaches the database, so an oversized header is a clean 400
        // rather than a truncation or a driver-level error on the insert.
        if (key.Length > IdempotencyLimits.MaxKeyLength)
        {
            throw new DomainValidationException(
                $"{HeaderName} must be at most {IdempotencyLimits.MaxKeyLength} characters.")
            {
                PropertyName = HeaderName,
            };
        }

        return key;
    }

    /// <summary>
    /// Method plus route <i>template</i>, e.g. <c>POST /v1/transactions/{id}/reverse</c>.
    /// </summary>
    /// <remarks>
    /// The template, not the resolved path, so that the endpoint half of the key stays
    /// stable while the id varies. The id itself is not lost — it goes into the hash as a
    /// route value.
    /// </remarks>
    private static string DescribeEndpoint(HttpContext context)
    {
        var template = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
                       ?? context.Request.Path.Value
                       ?? string.Empty;

        // The API version is substituted back in, so the stored endpoint reads
        // "POST /v1/transactions" rather than "POST /v{version:apiVersion}/transactions".
        //
        // Not cosmetic. Without it every version of an endpoint shares one identity, so a
        // key used against v1 and then v2 would land on the same row. The version is in
        // the hash either way, so the outcome would be a 422 rather than a wrong replay —
        // safe, but a confusing answer to give when the honest one is "different endpoint".
        // It also makes the table readable during an incident.
        if (context.Request.RouteValues.TryGetValue("version", out var version) &&
            version is not null)
        {
            template = VersionToken().Replace(template, version.ToString() ?? string.Empty);
        }

        var endpoint = $"{context.Request.Method} /{template.TrimStart('/')}";

        return endpoint.Length > IdempotencyLimits.MaxEndpointLength
            ? endpoint[..IdempotencyLimits.MaxEndpointLength]
            : endpoint;
    }

    /// <summary>
    /// SHA-256 over method, route template, route values and body.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Route values are in the hash, and this is not incidental.</b>
    /// <c>POST /v1/transactions/{id}/reverse</c> has no meaningful body, so hashing the
    /// body alone would make every reverse request hash identically. A client reusing one
    /// key against two different transaction ids would then be told the second reversal
    /// succeeded, quoting the first one's response — a reversal reported as done that
    /// never happened. Few outputs from this service would be worse.
    /// </para>
    /// <para>
    /// Route values are sorted, so that a different ordering of the same values is the
    /// same request rather than a spurious 422.
    /// </para>
    /// </remarks>
    private static async Task<string> ComputeHashAsync(
        HttpContext context,
        string endpoint,
        CancellationToken cancellationToken)
    {
        var request = context.Request;

        // Buffering so the model binder can still read the body after we have. Without
        // this the stream is consumed and the action receives an empty payload.
        request.EnableBuffering();

        using var sha = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);

        await stream.WriteAsync(Encoding.UTF8.GetBytes(endpoint), cancellationToken);
        await stream.WriteAsync("\n"u8.ToArray(), cancellationToken);

        foreach (var routeValue in context.Request.RouteValues
                     .OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{routeValue.Key}={routeValue.Value}\n");

            await stream.WriteAsync(Encoding.UTF8.GetBytes(line), cancellationToken);
        }

        request.Body.Position = 0;
        await request.Body.CopyToAsync(stream, cancellationToken);
        request.Body.Position = 0;

        await stream.FlushFinalBlockAsync(cancellationToken);

        return Convert.ToHexString(sha.Hash!);
    }
}
