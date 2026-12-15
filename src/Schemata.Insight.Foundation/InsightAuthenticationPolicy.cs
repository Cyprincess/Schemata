namespace Schemata.Insight.Foundation;

/// <summary>Opt-in authentication requirement for Insight HTTP and gRPC transport endpoints.</summary>
/// <param name="Scheme">Explicit authentication scheme name, or <see langword="null" /> to require the host default scheme.</param>
public sealed record InsightAuthenticationPolicy(string? Scheme);
