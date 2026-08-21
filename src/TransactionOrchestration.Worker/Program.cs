using Serilog;
using Serilog.Formatting.Compact;

// PHASE 1 SKELETON.
// The worker has two jobs, both added later: outbox dispatch (phase 9) and the
// reconciliation sweep over Indeterminate, stale Pending and stale ReversalPending
// rows (phase 9). With no IHostedService registered the host still runs and waits for
// SIGTERM, which is what we want from the container at this phase.

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddSerilog((services, configuration) => configuration
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .WriteTo.Console(new CompactJsonFormatter()));

var host = builder.Build();
host.Run();

namespace TransactionOrchestration.Worker
{
    /// <summary>
    /// Type handle for the Worker assembly.
    /// </summary>
    /// <remarks>
    /// The worker deliberately does NOT expose its <c>Program</c> class the way the API
    /// does. Top-level statements put <c>Program</c> in the global namespace, so two
    /// projects doing that produce two <c>Program</c> types that collide the moment one
    /// test project references both — which is exactly what happened.
    /// <para>
    /// Nothing is lost. Hosting the worker in-process (phase 9) means registering its
    /// background services into a test host, not booting its entry point, and driving a
    /// sweep directly is a better test than waiting for a timer anyway.
    /// </para>
    /// </remarks>
    public static class WorkerAssemblyMarker;
}
