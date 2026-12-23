namespace Ecr.Infrastructure.Persistence;

/// <summary>How the move of the manual marks ended at the start of this process (<see cref="OverrideMarkOwnerRepair"/>).</summary>
public sealed class OverrideMarkRepairStatus
{
    private volatile string? _error;

    /// <summary>Whether the marks could not be moved.</summary>
    public bool Failed => _error is not null;

    /// <summary>Remembers the outcome.</summary>
    /// <param name="error">The error; <c>null</c> - done.</param>
    public void Set(string? error) => _error = error;
}
