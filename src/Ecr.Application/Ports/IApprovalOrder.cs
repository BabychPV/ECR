// src/Ecr.Application/Ports/IApprovalOrder.cs
namespace Ecr.Application.Ports;

/// <summary>Which comes first, an approval or what a calculation writes.</summary>
public interface IApprovalOrder
{
    /// <summary>
    /// Says to the calculations of the document that an approval is being given, until the end of the transaction, and looks whether one of them has
    /// written something that is not committed yet. Waits for nobody. ⛔ After the moment of the approval was taken and before the numbers are judged:
    /// what was committed before the look is then judged, and what comes after it gets a later moment.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="at">Moment of the approval, UTC.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> - a calculation is open that this approval cannot see.</returns>
    public Task<bool> EnterAsync(long documentId, DateTime at, CancellationToken ct);
}
