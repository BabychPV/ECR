using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>Conditional formatting rules of a template version (<c>cfg.ConditionalFormatRule</c>, FR-2.6/2.7).</summary>
public interface IConditionalFormatStore
{
    /// <summary>All rules of a version, in the order column → application order.</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="tableCode">
    /// L6: only the rules of this table and rules without a table (<c>TableCode IS NULL</c>); <c>null</c> — all. A table
    /// slice must not pull thousands of rules of other tables (<c>IX_CondFmt_Table</c>).
    /// </param>
    public Task<IReadOnlyList<ConditionalFormatRule>> GetAsync(
        int templateVersionId, CancellationToken ct, string? tableCode = null);

    /// <summary>
    /// Replaces the whole rule set of a version: existing ones are deleted, new ones are added.
    /// Without an immediate write — the commit is made by the handler's <c>IUnitOfWork.SaveChangesAsync</c>.
    /// </summary>
    public Task ReplaceAsync(
        int templateVersionId, IReadOnlyList<ConditionalFormatRule> rules, CancellationToken ct);
}