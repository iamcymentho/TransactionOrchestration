using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using TransactionOrchestration.Api.Correlation;
using TransactionOrchestration.Application.Exceptions;
using TransactionOrchestration.Domain.Exceptions;

namespace TransactionOrchestration.Api.Errors;

/// <summary>
/// Turns domain and application exceptions into RFC 7807 problem responses.
/// </summary>
/// <remarks>
/// <para>
/// The status mapping is a judgement about what the caller should <i>do</i>, not a
/// mechanical translation:
/// </para>
/// <list type="table">
///   <item><term>400</term><description>Malformed input. Fix the payload.</description></item>
///   <item>
///     <term>409</term>
///     <description>
///       Well-formed, but the system's state says no — a taken reference, a stale view of
///       a transaction. Re-read and decide; retrying unchanged will fail identically.
///     </description>
///   </item>
///   <item>
///     <term>422</term>
///     <description>
///       Understood and refused on a business rule, such as a reversal that does not match
///       its original. Not fixable by retrying.
///     </description>
///   </item>
/// </list>
/// <para>
/// Every response carries the correlation id, in the body and the header, so a caller
/// reporting a problem gives us something we can search on.
/// </para>
/// <para>
/// <b>Nothing here echoes an exception message for a fault we did not anticipate.</b> An
/// unhandled exception yields a generic 500: internal messages leak schema names, file
/// paths and query fragments, and an attacker probing for structure is exactly who reads
/// them most carefully. The detail goes to the log, keyed by the same correlation id.
/// </para>
/// </remarks>
internal sealed class DomainExceptionHandler : IExceptionHandler
{
    private const string ProblemTypeBase = "https://firstbank.example/problems/";

    private readonly IProblemDetailsService _problemDetails;
    private readonly ILogger<DomainExceptionHandler> _logger;

    public DomainExceptionHandler(
        IProblemDetailsService problemDetails,
        ILogger<DomainExceptionHandler> logger)
    {
        _problemDetails = problemDetails;
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var problem = Describe(exception);

        if (problem is null)
        {
            // Not ours. Let the default handler produce a 500 and log it as unexpected,
            // rather than dressing an unknown fault up as a business outcome.
            _logger.UnhandledFault(exception);
            return false;
        }

        // The problem type identifies the failure class better than the CLR type name, is
        // already a plain string, and is the same token the caller sees — so a support
        // conversation and a log search use the same vocabulary.
        _logger.RequestRefused(problem.Status ?? 0, problem.Type, exception.Message);

        httpContext.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        problem.Instance = httpContext.Request.Path;
        problem.Extensions["correlationId"] = httpContext.CorrelationId();

        return await _problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });
    }

    private static ProblemDetails? Describe(Exception exception) => exception switch
    {
        DomainValidationException validation => new ProblemDetails
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "The request could not be accepted.",
            Detail = validation.Message,
            Type = ProblemTypeBase + "invalid-request",
            Extensions = { ["property"] = validation.PropertyName },
        },

        ReferenceAlreadyExistsException duplicate => new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "That reference is already in use.",
            Detail = duplicate.Message,
            Type = ProblemTypeBase + "reference-already-exists",
            Extensions = { ["reference"] = duplicate.Reference },
        },

        ReversalAlreadyInProgressException inProgress => new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "A reversal is already in progress.",
            Detail = inProgress.Message,
            Type = ProblemTypeBase + "reversal-already-in-progress",
            Extensions = { ["originalTransactionId"] = inProgress.OriginalTransactionId },
        },

        TransactionNotFoundException notFound => new ProblemDetails
        {
            Status = StatusCodes.Status404NotFound,
            Title = "Transaction not found.",
            Detail = notFound.Message,
            Type = ProblemTypeBase + "transaction-not-found",
        },

        // A well-formed request that arrived at the wrong moment: the caller's view of the
        // transaction is stale. 409 tells them to re-read; 400 would send them hunting
        // through a payload that is perfectly correct.
        InvalidStateTransitionException transition => new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "The transaction is not in a state that allows this.",
            Detail = transition.Message,
            Type = ProblemTypeBase + "invalid-state-transition",
            Extensions =
            {
                ["fromStatus"] = transition.FromStatus.ToString(),
                ["toStatus"] = transition.ToStatus.ToString(),
            },
        },

        ReversalNotPermittedException reversal => new ProblemDetails
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Title = "This transaction cannot be reversed.",
            Detail = reversal.Message,
            Type = ProblemTypeBase + "reversal-not-permitted",
            Extensions = { ["reason"] = reversal.Reason.ToString() },
        },

        _ => null,
    };
}

internal static partial class ErrorLog
{
    [LoggerMessage(
        EventId = 3000,
        Level = LogLevel.Information,
        Message = "Refused a request with {StatusCode} ({ProblemType}): {Reason}")]
    public static partial void RequestRefused(
        this ILogger logger, int statusCode, string? problemType, string reason);

    [LoggerMessage(
        EventId = 3001,
        Level = LogLevel.Error,
        Message = "Unhandled fault while processing a request.")]
    public static partial void UnhandledFault(this ILogger logger, Exception exception);
}
