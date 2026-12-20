// src/Ecr.Application/Ports/IDocumentSourceStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>✎ P4: direct-link source templates (<c>DOCVALUE</c>) and their settings (<c>cfg.Template</c>).</summary>
public interface IDocumentSourceStore
{
    /// <summary>All sources with consumers from the dependency graph.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<DocumentSourceView>> ListAsync(CancellationToken ct);

    /// <summary>Source template under a row lock (in a transaction); <c>null</c> — not a source or does not exist.</summary>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<Template?> LockAsync(int templateId, CancellationToken ct);

    /// <summary>Selected source documents of a year — one per project.</summary>
    /// <param name="templateId">Template.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<SourceDocumentFacts>> ChosenSourceDocumentsAsync(int templateId, int year, CancellationToken ct);

    /// <summary>Years for which source documents exist.</summary>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<int>> SourceYearsAsync(int templateId, CancellationToken ct);

    /// <summary>Saves changes.</summary>
    /// <param name="ct">Cancellation token.</param>
    public Task SaveAsync(CancellationToken ct);
}

/// <summary>Source for the list.</summary>
/// <param name="TemplateId">Source template.</param>
/// <param name="TemplateCode">Template code.</param>
/// <param name="SourceState">Gate state.</param>
/// <param name="Policy">Consent policy.</param>
/// <param name="RecalculateDependents">Queue recalculation of dependents.</param>
/// <param name="ConsumerTemplateCodes">Consumer templates (from the graph).</param>
/// <param name="StateChangedAt">Last state change, UTC.</param>
public sealed record DocumentSourceView(
    int TemplateId,
    string TemplateCode,
    DocumentSourceState SourceState,
    DocumentSourcePolicy Policy,
    bool RecalculateDependents,
    IReadOnlyList<string> ConsumerTemplateCodes,
    DateTime? StateChangedAt);

/// <summary>Facts of the selected source document.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="PeriodKind">Project periodicity.</param>
/// <param name="WorkflowMode">Version approval mode.</param>
public sealed record SourceDocumentFacts(long DocumentId, PeriodKind PeriodKind, WorkflowMode WorkflowMode);
