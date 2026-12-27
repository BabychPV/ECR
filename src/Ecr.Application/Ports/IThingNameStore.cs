// src/Ecr.Application/Ports/IThingNameStore.cs
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Names of things a message knows by number. Reads only, one command a call; who may see the name is decided before the call
/// (<see cref="Localization.ReadableNames"/>).
/// </summary>
public interface IThingNameStore
{
    /// <summary>Name of the project; <c>null</c> - there is no such project.</summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<LocalizedText?> ProjectAsync(int projectId, CancellationToken ct);

    /// <summary>Keys of the documents; what is missing is not in the answer.</summary>
    /// <param name="documentIds">Documents; at most <see cref="Localization.MessageNames.MaxListed"/> are read.</param>
    /// <param name="projectId">Only documents of this project; <c>null</c> - of any.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<long, string>> DocumentsAsync(IReadOnlyCollection<long> documentIds, int? projectId, CancellationToken ct);

    /// <summary>What a period of the project is - a month, a quarter; <c>null</c> - there is no such project or document.</summary>
    /// <param name="projectId">Project; <c>null</c> - that of the document.</param>
    /// <param name="documentId">Document, when the project is not given.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<PeriodKind?> PeriodKindAsync(int? projectId, long? documentId, CancellationToken ct);

    /// <summary>Name of the source entity; <c>null</c> - there is none.</summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string?> SourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Name of the data source; <c>null</c> - there is none.</summary>
    /// <param name="dataSourceId">Data source.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<LocalizedText?> DataSourceAsync(int dataSourceId, CancellationToken ct);
}
