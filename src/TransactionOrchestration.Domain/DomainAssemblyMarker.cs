namespace TransactionOrchestration.Domain;

/// <summary>
/// Type handle for the Domain assembly. Exists so the architecture tests can reach
/// this assembly without a hardcoded assembly-name string that a rename would silently
/// break — a renamed assembly would turn the architecture tests into assertions over an
/// empty type set, which pass.
/// </summary>
public static class DomainAssemblyMarker;
