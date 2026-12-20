using Ecr.Domain.Entities.Documents;

namespace Ecr.Application.Ports;

/// <summary>Зміна бізнес-ключа документа (ФВ-3.9, право <c>Document.ChangeKey</c>).</summary>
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
    /// Чи зайнятий ключ іншим документом проєкту. Читає під <c>UPDLOCK, HOLDLOCK</c>:
    /// паралельна зміна на той самий ключ чекає кінця транзакції.
    /// </summary>
    public Task<bool> IsKeyTakenAsync(int projectId, string businessKey, long exceptDocumentId, CancellationToken ct);
}
