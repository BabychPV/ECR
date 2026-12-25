// src/Ecr.Application/Ports/IApprovedContentStore.cs
namespace Ecr.Application.Ports;

/// <summary>What a sheet month is approved with (R4): its result bindings and the border between its rows and later ones.</summary>
/// <param name="BindingSetId">The stored set of bindings (<c>cfg.ApprovedBindingSet</c>).</param>
/// <param name="RowMark">Rows with a larger id were added after the approval.</param>
public sealed record ApprovedContent(int BindingSetId, long RowMark);

/// <summary>Stores the content of an approval.</summary>
public interface IApprovedContentStore
{
    /// <summary>
    /// Stores the bindings whose numbers the sheet shows now and returns what the approval has to remember: the active ones, but for a
    /// column of the whole year that another approved month decides what that one holds. Only inside the
    /// transaction of the approval, under the exclusive lock of the sheet: whoever creates rows holds the same lock before
    /// taking ids, so no row of the approved month gets an id above the mark.
    /// </summary>
    /// <param name="sheetDefId">The approved sheet.</param>
    /// <param name="documentId">Its document.</param>
    /// <param name="periodKey">The approved month.</param>
    /// <param name="sheetCopyId">Sheet copy; <c>null</c> - the original.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The set and the row mark.</returns>
    public Task<ApprovedContent> CaptureAsync(
        int sheetDefId, long documentId, int periodKey, long? sheetCopyId, CancellationToken ct);

    /// <summary>
    /// Approved sheet months that hold no bindings, so that a changed binding still reaches them. The ONE count for the health page
    /// and for whoever must not change bindings before it is zero.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountMissingAsync(CancellationToken ct);

    /// <summary>
    /// Approved sheet months without a row mark: a row added to the year later counts as theirs. The same months are left out as in
    /// <see cref="CountMissingAsync"/>.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public Task<int> CountWithoutRowMarkAsync(CancellationToken ct);
}
