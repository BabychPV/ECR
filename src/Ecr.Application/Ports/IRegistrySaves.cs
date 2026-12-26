// src/Ecr.Application/Ports/IRegistrySaves.cs
namespace Ecr.Application.Ports;

/// <summary>Saves of registries that are not committed yet: what they change has its moment already, and nobody can read it.</summary>
public interface IRegistrySaves
{
    /// <summary>
    /// A moment at which nobody was changing any registry the calculations read; <c>null</c> - somebody is. A change is committed before that moment and is
    /// read by whoever begins now, or its own moment is later. It waits for nobody.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>⛔ Outside a transaction: the registries are held, shared, until it ends.</remarks>
    public Task<DateTime?> FreeAtAsync(CancellationToken ct);
}
