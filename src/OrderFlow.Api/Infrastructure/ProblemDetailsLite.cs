namespace OrderFlow.Api.Infrastructure;

/// <summary>A small problem body for typed 404 results that should still explain themselves.</summary>
public sealed record ProblemDetailsLite(string Title, string Detail);
