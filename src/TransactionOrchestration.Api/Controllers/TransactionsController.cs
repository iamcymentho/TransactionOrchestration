using Asp.Versioning;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using TransactionOrchestration.Api.Contracts;
using TransactionOrchestration.Api.Correlation;
using TransactionOrchestration.Api.Idempotency;
using TransactionOrchestration.Application.Abstractions;
using TransactionOrchestration.Application.Transactions;
using TransactionOrchestration.Application.Transactions.CreateTransaction;
using TransactionOrchestration.Application.Transactions.GetTransaction;
using TransactionOrchestration.Domain.Transactions;

namespace TransactionOrchestration.Api.Controllers;

[ApiController]
[ApiVersion("1.0")]
[Route("v{version:apiVersion}/transactions")]
[Produces("application/json")]
public sealed class TransactionsController : ControllerBase
{
    /// <summary>
    /// Stand-in for the JWT subject until authentication lands.
    /// </summary>
    /// <remarks>
    /// The audit trail must name an actor, and "anonymous" for every entry would make it
    /// useless. Until bearer authentication is wired up, a channel may supply its acting
    /// user here; when it is, the token's subject takes precedence and this header stops
    /// being trusted. Documented in docs/security-review.md as a known temporary gap.
    /// </remarks>
    public const string ActorHeaderName = "X-Actor-Id";

    private readonly CreateTransactionHandler _create;
    private readonly GetTransactionHandler _get;
    private readonly IValidator<CreateTransactionCommand> _validator;
    private readonly IIdempotentRequestExecutor _idempotency;
    private readonly IdempotencyDescriptorFactory _descriptors;

    public TransactionsController(
        CreateTransactionHandler create,
        GetTransactionHandler get,
        IValidator<CreateTransactionCommand> validator,
        IIdempotentRequestExecutor idempotency,
        IdempotencyDescriptorFactory descriptors)
    {
        _create = create;
        _get = get;
        _validator = validator;
        _idempotency = idempotency;
        _descriptors = descriptors;
    }

    /// <summary>Submits a transaction for processing.</summary>
    /// <remarks>
    /// Requires an <c>Idempotency-Key</c> header. A create without one is rejected with
    /// 400: in a payments context an unguarded create is not acceptable, because the
    /// client cannot safely retry it and a retry is the normal response to a timeout.
    /// </remarks>
    /// <response code="201">Accepted and persisted as Pending.</response>
    /// <response code="200">Replay of a previous request with the same Idempotency-Key.</response>
    /// <response code="400">Malformed request, or a missing Idempotency-Key.</response>
    /// <response code="409">The reference is already in use, or a request with this key is in flight.</response>
    /// <response code="422">This Idempotency-Key was already used for a different request.</response>
    [HttpPost]
    [ProducesResponseType(typeof(TransactionDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(
        [FromBody] CreateTransactionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var command = ToCommand(request);

        // Validation runs BEFORE the idempotency key is claimed, on purpose. A request
        // that could never succeed should not burn the client's key — otherwise fixing the
        // payload and retrying with the same key would replay the rejection forever.
        var validation = await _validator.ValidateAsync(command, cancellationToken);

        if (!validation.IsValid)
        {
            foreach (var failure in validation.Errors)
            {
                ModelState.AddModelError(failure.PropertyName, failure.ErrorMessage);
            }

            return ValidationProblem(ModelState);
        }

        var descriptor = await _descriptors.CreateAsync(HttpContext, cancellationToken);

        var result = await _idempotency.ExecuteAsync(
            descriptor,
            StatusCodes.Status201Created,
            token => _create.HandleAsync(command, token),
            cancellationToken);

        return Respond(result, created => CreatedAtAction(
            nameof(GetById),
            new { version = "1.0", id = created.Id },
            created));
    }

    /// <summary>Retrieves a transaction by identifier.</summary>
    /// <response code="200">The transaction.</response>
    /// <response code="404">No transaction with that identifier.</response>
    [HttpGet("{id:guid}", Name = nameof(GetById))]
    [ProducesResponseType(typeof(TransactionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<TransactionDto>> GetById(Guid id, CancellationToken cancellationToken) =>
        Ok(await _get.HandleAsync(id, cancellationToken));

    private CreateTransactionCommand ToCommand(CreateTransactionRequest request) => new()
    {
        CustomerId = request.CustomerId ?? string.Empty,
        Reference = request.Reference ?? string.Empty,
        Amount = request.Amount ?? 0m,
        Currency = request.Currency ?? string.Empty,

        // Parsed leniently here and validated properly by the validator, so an unknown
        // channel comes back as a field error naming the permitted values rather than as a
        // model-binding failure that mentions none of them.
        Channel = Enum.TryParse<Channel>(request.Channel, ignoreCase: true, out var channel)
            ? channel
            : Channel.Unspecified,

        Actor = ResolveActor(request.Channel),
        CorrelationId = HttpContext.CorrelationId(),
    };

    private string ResolveActor(string? channel)
    {
        var supplied = Request.Headers[ActorHeaderName].ToString();

        return string.IsNullOrWhiteSpace(supplied)
            ? $"channel:{channel ?? "unknown"}"
            : supplied.Trim();
    }

    /// <summary>
    /// Maps an idempotent outcome onto an HTTP response.
    /// </summary>
    /// <remarks>
    /// A replay returns the stored body byte-for-byte with its original status code, not a
    /// freshly serialised view of current state. That distinction matters: replaying a
    /// create must describe the transaction as it was when created, because that is what
    /// the client's first request would have received. Re-reading it now could report a
    /// status it has since moved to, which is a different answer to the same question.
    /// </remarks>
    private IActionResult Respond(
        IdempotentResult<TransactionDto> result,
        Func<TransactionDto, IActionResult> onExecuted) => result.Outcome switch
    {
        IdempotencyOutcome.Executed => onExecuted(result.Response!),

        IdempotencyOutcome.Replayed => new ContentResult
        {
            StatusCode = result.StatusCode,
            Content = result.ReplayedBody,
            ContentType = "application/json",
        },

        IdempotencyOutcome.RequestMismatch => Problem(
            statusCode: StatusCodes.Status422UnprocessableEntity,
            title: "This Idempotency-Key was already used for a different request.",
            detail: "Reusing a key across different payloads is a client defect. Use a new key.",
            type: "https://firstbank.example/problems/idempotency-key-reused"),

        IdempotencyOutcome.AlreadyInFlight => Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "A request with this Idempotency-Key is still being processed.",
            detail: "Retry shortly. The original request will complete or fail on its own.",
            type: "https://firstbank.example/problems/idempotency-key-in-flight"),

        _ => throw new InvalidOperationException($"Unhandled idempotency outcome '{result.Outcome}'."),
    };
}
