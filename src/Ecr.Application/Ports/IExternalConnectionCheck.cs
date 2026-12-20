// src/Ecr.Application/Ports/IExternalConnectionCheck.cs

namespace Ecr.Application.Ports;

/// <summary>
/// Check of the connection to a source itself — without the entity catalog (b14 source-test-flert, AC-2).
/// </summary>
/// <remarks>
/// ⚠ The connection probe still goes via the catalog (<see cref="IExternalDataSource.DiscoverAsync"/>) — the same road
/// as collection. This port is a fallback road only for a source that has NO catalog query configured
/// (<c>SourceNotConfiguredException.CatalogOnly</c>): FLERT for the gas composition (<c>D-476</c>) is read by its own
/// query, has no catalog, and until now the probe always said "unavailable", even when the connection was fine.
/// <para>
/// ⛔ A refusal is an exception of the same kind as in <see cref="IExternalDataSource.DiscoverAsync"/> (authentication,
/// unavailability, configuration), so that the probe classifies it the same way.
/// </para>
/// </remarks>
public interface IExternalConnectionCheck
{
    /// <summary>Opens a connection to the source and runs the simplest query (<c>SELECT 1</c>).</summary>
    /// <param name="dataSourceId">Source.</param>
    /// <param name="ct">Cancellation.</param>
    public Task CheckConnectionAsync(int dataSourceId, CancellationToken ct);
}
