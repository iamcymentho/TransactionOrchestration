using Serilog.Context;

namespace TransactionOrchestration.Api.Correlation;

/// <summary>
/// Establishes a correlation identifier for every request and makes it visible to logs,
/// the audit trail and the response.
/// </summary>
/// <remarks>
/// <para>
/// Accepts an inbound <c>X-Correlation-Id</c> so a channel can tie our records to its own,
/// and generates one when absent — an uncorrelated request is one nobody can investigate
/// afterwards.
/// </para>
/// <para>
/// The value is pushed into Serilog's <c>LogContext</c>, so every log line written while
/// the request is on the stack carries it without any code passing it around, and it is
/// echoed on the response so the caller can quote it in a support ticket.
/// </para>
/// <para>
/// <b>Inbound values are not trusted verbatim.</b> This string reaches log lines, the audit
/// table and outbound calls. An unbounded or control-character-laden value is a
/// log-injection primitive — a newline lets a caller forge what looks like a separate log
/// record. Anything that does not look like an identifier is replaced rather than rejected,
/// because failing a payment over a malformed diagnostic header would be the worse outcome.
/// </para>
/// </remarks>
public sealed class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-Id";

    /// <summary>Matches the CorrelationId column width in the audit and outbox tables.</summary>
    public const int MaxLength = 64;

    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var correlationId = Resolve(context);

        context.Items[HeaderName] = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            await _next(context);
        }
    }

    private static string Resolve(HttpContext context)
    {
        var inbound = context.Request.Headers[HeaderName].ToString();

        return IsAcceptable(inbound) ? inbound : Generate();
    }

    private static bool IsAcceptable(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxLength)
        {
            return false;
        }

        foreach (var character in value)
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static string Generate() => Guid.NewGuid().ToString("N");
}

public static class CorrelationIdExtensions
{
    /// <summary>
    /// The correlation id for the current request. Never null once the middleware has run.
    /// </summary>
    public static string CorrelationId(this HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        return context.Items[CorrelationIdMiddleware.HeaderName] as string
               ?? throw new InvalidOperationException(
                   $"{nameof(CorrelationIdMiddleware)} must run before anything that reads the correlation id.");
    }

    public static IApplicationBuilder UseCorrelationId(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<CorrelationIdMiddleware>();
    }
}
