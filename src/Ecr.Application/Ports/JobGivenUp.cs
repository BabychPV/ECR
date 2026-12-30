// src/Ecr.Application/Ports/JobGivenUp.cs
namespace Ecr.Application.Ports;

/// <summary>
/// A job the service does not start again by itself: its process has ended too often while it ran. It is <c>Failed</c>, but still stored: a person
/// starts it again or cancels it.
/// </summary>
public static class JobGivenUp
{
    /// <summary>The catalogue key of its reason.</summary>
    public const string Key = "jobs.processEndsTooOften";

    /// <summary>Whether it is such a job.</summary>
    /// <param name="state">Stored state.</param>
    /// <param name="rawError">The reason as it is stored, not translated.</param>
    public static bool Is(string state, string? rawError)
        => string.Equals(state, "Failed", StringComparison.Ordinal)
           && JobProgressMessageCodec.TryDecode(rawError, out var envelope)
           && string.Equals(envelope.Key, Key, StringComparison.Ordinal);
}
