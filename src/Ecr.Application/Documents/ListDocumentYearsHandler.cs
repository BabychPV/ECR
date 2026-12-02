using Ecr.Application.Common;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;

namespace Ecr.Application.Documents;

/// <summary>
/// ✎ b27 documents-years: роки фільтра «Year» переліку документів одним запитом — замість N календарів проєктів, які
/// сторінка вантажила лише заради списку років. Право <c>Document.View</c>.
/// </summary>
/// <remarks>
/// ⛔ Межа та сама, що в переліку документів (<see cref="ListDocumentsHandler.ReadableProjects(AccessProfile, string)"/>:
/// грант читання + проєктне право): рік, у якому є періоди лише невидимих проєктів, не називається.
/// </remarks>
public sealed class ListDocumentYearsHandler(
    IProjectYearsReader years, IAccessDecisionService access, ICurrentUser currentUser)
{
    /// <summary>Роки видимих проєктів, від новішого.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task<DocumentYearsResponse> HandleAsync(CancellationToken ct)
    {
        var profile = await ListDocumentsHandler
            .ProfileAsync(access, currentUser, ListDocumentsHandler.Permission, ct)
            .ConfigureAwait(false);
        var visibleProjects = ListDocumentsHandler.ReadableProjects(profile, ListDocumentsHandler.Permission);

        return new DocumentYearsResponse(await years.ListYearsAsync(visibleProjects, ct).ConfigureAwait(false));
    }
}
