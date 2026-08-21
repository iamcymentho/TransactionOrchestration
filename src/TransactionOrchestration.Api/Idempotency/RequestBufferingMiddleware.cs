namespace TransactionOrchestration.Api.Idempotency;

/// <summary>
/// Makes the request body re-readable, before anything else reads it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why this has to be middleware.</b> The idempotency hash covers the request body, and
/// the obvious place to compute it is in the controller — but by the time an action runs,
/// model binding has already drained the body stream. Calling
/// <c>EnableBuffering()</c> at that point buffers nothing: the content is gone, the rewind
/// succeeds, and the hash is computed over zero bytes.
/// </para>
/// <para>
/// That failure is silent and total. Every request hashes identically, so two genuinely
/// different payloads sharing one <c>Idempotency-Key</c> look like a retry, and the second
/// one is answered with a replay of the first — the client is told their second, different
/// transaction succeeded, quoting the first one's response. It was caught by the test
/// asserting that a reused key with a changed body returns 422; without that test it would
/// have shipped looking correct.
/// </para>
/// <para>
/// Buffering runs here, ahead of routing and model binding, so both the hash and the model
/// binder read the same complete body.
/// </para>
/// </remarks>
public sealed class RequestBufferingMiddleware
{
    /// <summary>Bodies above this stay in memory; larger ones spill to a temporary file.</summary>
    private const int BufferThresholdBytes = 32 * 1024;

    /// <summary>
    /// Hard ceiling on a request body. A create payload is a few hundred bytes.
    /// </summary>
    public const long MaxBodyBytes = 64 * 1024;

    private readonly RequestDelegate _next;

    public RequestBufferingMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // The ceiling is enforced HERE rather than only through Kestrel's
        // MaxRequestBodySize, because Kestrel's limit does not exist in every host that
        // runs this pipeline — WebApplicationFactory uses TestServer, where ConfigureKestrel
        // does nothing at all. A protection that evaporates under test is one nobody can
        // demonstrate, and this one guards the buffer we are about to fill.
        if (context.Request.ContentLength > MaxBodyBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return;
        }

        // Only requests that actually carry a body. Buffering a GET would allocate for
        // nothing on the hottest read path in the service.
        if (context.Request.ContentLength > 0 || context.Request.HasFormContentType)
        {
            // bufferLimit bounds the chunked case, where ContentLength is absent and the
            // check above cannot fire. Exceeding it throws rather than returning 413 —
            // acceptable, because a chunked oversized body on this API is not a shape any
            // legitimate channel sends.
            context.Request.EnableBuffering(BufferThresholdBytes, MaxBodyBytes);
        }

        await _next(context);
    }
}

public static class RequestBufferingExtensions
{
    public static IApplicationBuilder UseRequestBuffering(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<RequestBufferingMiddleware>();
    }
}
