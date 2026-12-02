using Ecr.Application.Documents.Dto;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ b27 documents-years: роки фільтра «Year» переліку документів одним запитом — замість N календарів проєктів, які
/// сторінка вантажила лише заради списку років. Право <c>Document.View</c>.
/// </summary>
/// <remarks>
/// ⛔ Межа та сама, що в переліку документів (<see cref="ListDocumentsHandler.HandleYearsAsync"/>: грант читання + проєктне
/// право, власні документи, документи-надання, звужена роль): рік, у якому є лише невидимі документи, не називається.
/// </remarks>
public sealed class ListDocumentYearsHandler(ListDocumentsHandler list)
{
    /// <summary>Роки видимих документів, від новішого.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<DocumentYearsResponse> HandleAsync(CancellationToken ct) => list.HandleYearsAsync(ct);
}
