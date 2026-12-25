// src/Ecr.Application/Ports/IRegistrySaves.cs
namespace Ecr.Application.Ports;

/// <summary>Saves of registries that are not committed yet: what they change has its moment already, and nobody can read it.</summary>
public interface IRegistrySaves
{
    /// <summary>
    /// The moment up to which whoever reads the registries now sees every change: one with an earlier moment is committed. A save under way is waited for,
    /// as long as a recalculation waits for it; <c>null</c> - it takes longer, and its change may have any moment.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>⛔ Outside a transaction: nobody may wait for the one who waits here.</remarks>
    public Task<DateTime?> ReadAtAsync(CancellationToken ct);
}
