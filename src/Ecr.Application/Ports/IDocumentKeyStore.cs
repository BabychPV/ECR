using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>Changing a document business key (FR-3.9, right <c>Document.ChangeKey</c>).</summary>
/// <remarks>
/// A separate port for the same reason as <see cref="IDocumentDeletionStore"/>: <see cref="IDocumentStore"/>
/// has about a dozen test fakes. Both methods are called
/// inside <see cref="IUnitOfWork.ExecuteInTransactionAsync"/>.
/// </remarks>
public interface IDocumentKeyStore
{
    /// <summary>Document under <c>UPDLOCK</c> for modification; <c>null</c> — does not exist.</summary>
    public Task<Document?> FindForUpdateAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// Whether the key is taken by another project document. Reads under <c>UPDLOCK, HOLDLOCK</c>:
    /// a parallel change to the same key waits for the end of the transaction.
    /// </summary>
    public Task<bool> IsKeyTakenAsync(int projectId, string businessKey, long exceptDocumentId, CancellationToken ct);
}
