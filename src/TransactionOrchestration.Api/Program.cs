using System.Text.Json;
using System.Text.Json.Serialization;
using Asp.Versioning;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using Serilog.Formatting.Compact;
using TransactionOrchestration.Api.Correlation;
using TransactionOrchestration.Api.Errors;
using TransactionOrchestration.Api.Idempotency;
using TransactionOrchestration.Application.Configuration;
using TransactionOrchestration.Application.Transactions.CreateTransaction;
using TransactionOrchestration.Application.Transactions.GetTransaction;
using TransactionOrchestration.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Kestrel's 30 MB default is an invitation to buffer megabytes per request on an endpoint
// whose payload is a few hundred bytes — and every byte would then be hashed for
// idempotency. Refused at the server edge before any of our code runs.
//
// RequestBufferingMiddleware enforces the same ceiling independently, because this line
// does nothing under TestServer and a limit that cannot be demonstrated is not a limit.
builder.WebHost.ConfigureKestrel(kestrel =>
    kestrel.Limits.MaxRequestBodySize = RequestBufferingMiddleware.MaxBodyBytes);

builder.Host.UseSerilog((context, services, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    // Compact JSON on stdout, and nothing else. Log shipping is the platform's job.
    // Phase 10 adds the redaction enricher. See ADR-0006.
    .WriteTo.Console(new CompactJsonFormatter()));

// ---------------------------------------------------------------------------
// Configuration
// ---------------------------------------------------------------------------
builder.Services
    .AddOptions<TransactionPolicyOptions>()
    .Bind(builder.Configuration.GetSection(TransactionPolicyOptions.SectionName))
    .ValidateOnStart();

// ---------------------------------------------------------------------------
// Application and infrastructure
// ---------------------------------------------------------------------------
builder.Services.AddInfrastructure(builder.Configuration);

builder.Services.AddScoped<CreateTransactionHandler>();
builder.Services.AddScoped<GetTransactionHandler>();
builder.Services.AddValidatorsFromAssemblyContaining<CreateTransactionValidator>();
builder.Services.AddSingleton<IdempotencyDescriptorFactory>();

// The idempotency executor stores response bodies for replay, and a replay must be
// byte-identical to what the original request returned. Registering the SAME options the
// MVC pipeline serialises with is what makes that true; two independently configured
// serialisers would drift on casing or null handling and the replay would differ.
builder.Services.Configure<JsonSerializerOptions>(options =>
{
    options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;

    // Nulls are written, not omitted. An integrator seeing "originalTransactionId": null
    // knows this is a payment rather than a reversal; an integrator seeing the field
    // absent cannot tell that from "this API version does not have that field". On a
    // contract five channels build against, explicit beats compact.
    options.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});

// ---------------------------------------------------------------------------
// Web
// ---------------------------------------------------------------------------
builder.Services
    .AddControllers()
    .AddJsonOptions(options =>
    {
        // Must stay in lockstep with the options the idempotency executor serialises with,
        // or a replayed body would differ from the original response.
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
    });

builder.Services
    .AddApiVersioning(options =>
    {
        // Versioned from the first endpoint. Retrofitting a version onto a contract that
        // five channels already integrate against is not a thing you get to do twice.
        options.DefaultApiVersion = new ApiVersion(1, 0);
        options.AssumeDefaultVersionWhenUnspecified = true;
        options.ReportApiVersions = true;
    })
    .AddApiExplorer(options =>
    {
        options.GroupNameFormat = "'v'VVV";
        options.SubstituteApiVersionInUrl = true;
    });

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<DomainExceptionHandler>();

// Every failure is RFC 7807, including the ones MVC produces before an action runs.
builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory = context =>
    {
        var problem = new ValidationProblemDetails(context.ModelState)
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "The request could not be accepted.",
            Type = "https://firstbank.example/problems/invalid-request",
            Instance = context.HttpContext.Request.Path,
        };

        problem.Extensions["correlationId"] = context.HttpContext.CorrelationId();

        return new BadRequestObjectResult(problem)
        {
            ContentTypes = { "application/problem+json" },
        };
    };
});

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new()
    {
        Title = "Transaction Orchestration Service",
        Version = "v1",
        Description = "Accepts, tracks and reverses transactions from digital channels.",
    });

    var xml = Path.Combine(AppContext.BaseDirectory, "TransactionOrchestration.Api.xml");
    if (File.Exists(xml))
    {
        options.IncludeXmlComments(xml);
    }
});

var app = builder.Build();

// Order matters. Correlation runs first so that every log line, every problem response
// and every audit entry written downstream carries the same identifier — including those
// produced by the exception handler.
app.UseCorrelationId();

// Before routing and model binding, so the idempotency hash and the model binder read the
// same body. Doing this inside the controller buffers an already-drained stream and hashes
// zero bytes — see RequestBufferingMiddleware.
app.UseRequestBuffering();

app.UseExceptionHandler();

app.UseSerilogRequestLogging(options =>
    options.EnrichDiagnosticContext = (diagnostic, context) =>
        diagnostic.Set("CorrelationId", context.CorrelationId()));

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.MapControllers();

// Liveness only. Readiness must actually probe the database and report Degraded rather
// than Unhealthy, which is phase 10 — a stub returning 200 unconditionally would be worse
// than no probe, because the orchestrator would believe it.
app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" }))
   .WithName("Liveness")
   .ExcludeFromDescription();

app.Run();

/// <summary>Exposed so the integration tests can host the API in-process.</summary>
public partial class Program;
