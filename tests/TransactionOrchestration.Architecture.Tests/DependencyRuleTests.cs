using System.Reflection;
using FluentAssertions;
using NetArchTest.Rules;
using TransactionOrchestration.Application;
using TransactionOrchestration.Domain;
using TransactionOrchestration.Infrastructure;
using Xunit;

namespace TransactionOrchestration.Architecture.Tests;

/// <summary>
/// Enforces the dependency rule: Domain &lt;- Application &lt;- Infrastructure &lt;- Api/Worker.
/// <para>
/// These complement, rather than duplicate, the MSBuild check in Directory.Build.targets.
/// MSBuild sees ProjectReference direction and fails the compile. It cannot see that
/// Application has taken a <em>package</em> dependency on EF Core, which is the more
/// likely and more damaging violation in practice — it does not break the build, it just
/// quietly welds the use cases to the persistence technology.
/// </para>
/// </summary>
public sealed class DependencyRuleTests
{
    private static readonly Assembly Domain = typeof(DomainAssemblyMarker).Assembly;
    private static readonly Assembly Application = typeof(ApplicationAssemblyMarker).Assembly;
    private static readonly Assembly Infrastructure = typeof(InfrastructureAssemblyMarker).Assembly;

    private const string DomainNamespace = "TransactionOrchestration.Domain";
    private const string ApplicationNamespace = "TransactionOrchestration.Application";
    private const string InfrastructureNamespace = "TransactionOrchestration.Infrastructure";
    private const string ApiNamespace = "TransactionOrchestration.Api";
    private const string WorkerNamespace = "TransactionOrchestration.Worker";

    [Fact]
    public void Domain_references_no_assembly_outside_the_base_class_library()
    {
        // The strongest form of "Domain depends on nothing", and the cheapest to read.
        // A namespace-level check can be defeated by a type-forwarding or an unused
        // reference; the assembly reference table cannot.
        var referenced = Domain.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(name => !IsBaseClassLibrary(name))
            .ToArray();

        referenced.Should().BeEmpty(
            "the domain model must be expressible without any framework or third-party " +
            "dependency; if it is not, the model has leaked into infrastructure concerns");
    }

    [Fact]
    public void Domain_does_not_depend_on_any_outer_layer()
    {
        AssertNoDependency(
            Domain,
            ApplicationNamespace, InfrastructureNamespace, ApiNamespace, WorkerNamespace);
    }

    [Fact]
    public void Application_does_not_depend_on_any_outer_layer()
    {
        AssertNoDependency(
            Application,
            InfrastructureNamespace, ApiNamespace, WorkerNamespace);
    }

    [Fact]
    public void Application_does_not_depend_on_persistence_or_web_technology()
    {
        // Ports are declared here; adapters live in Infrastructure. If EF Core appears
        // in this assembly, the use cases can no longer be unit tested without a
        // database and the port abstraction has stopped earning its keep.
        AssertNoDependency(
            Application,
            "Microsoft.EntityFrameworkCore",
            "Npgsql",
            "Microsoft.AspNetCore",
            "System.Data.Common");
    }

    [Fact]
    public void Domain_does_not_depend_on_persistence_or_web_technology()
    {
        AssertNoDependency(
            Domain,
            "Microsoft.EntityFrameworkCore",
            "Npgsql",
            "Microsoft.AspNetCore",
            "Microsoft.Extensions",
            "Serilog",
            "System.Data.Common");
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_a_composition_root()
    {
        AssertNoDependency(Infrastructure, ApiNamespace, WorkerNamespace);
    }

    [Fact]
    public void Every_layer_assembly_was_actually_loaded()
    {
        // Guard against the failure mode where a rename or a dropped ProjectReference
        // turns every assertion above into a statement about an empty set of types,
        // which passes. If this test is the only thing keeping the suite honest, it
        // should fail loudly rather than let the others give false comfort.
        Types.InAssembly(Domain).GetTypes().Should().NotBeEmpty();
        Types.InAssembly(Application).GetTypes().Should().NotBeEmpty();
        Types.InAssembly(Infrastructure).GetTypes().Should().NotBeEmpty();
    }

    private static void AssertNoDependency(Assembly assembly, params string[] forbiddenNamespaces)
    {
        var result = Types.InAssembly(assembly)
            .ShouldNot()
            .HaveDependencyOnAny(forbiddenNamespaces)
            .GetResult();

        var offenders = result.FailingTypeNames ?? [];

        result.IsSuccessful.Should().BeTrue(
            "{0} must not depend on [{1}], but these types do: {2}",
            assembly.GetName().Name,
            string.Join(", ", forbiddenNamespaces),
            string.Join(", ", offenders));
    }

    private static bool IsBaseClassLibrary(string assemblyName) =>
        assemblyName is "netstandard" or "mscorlib"
        || assemblyName.StartsWith("System", StringComparison.Ordinal);
}
