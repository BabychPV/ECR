// src/Ecr.Application/Documents/Opening/GetDocumentOpeningHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Periods;
using Ecr.Application.Periods.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Opening;

/// <summary>What a page needs to open a document whose link names no month.</summary>
/// <param name="PeriodKey">
/// The month it opens on: the current one of the project, for a year document the first month of that year. <c>null</c> - the project has
/// none; then only the calendar is told.
/// </param>
/// <param name="Calendar">The same as <c>GET /projects/{id}/periods</c>.</param>
/// <param name="Document">The same as <c>GET /documents/{id}?periodKey=</c> for that month; <c>null</c> - the reader sees nothing of it there.</param>
/// <param name="Tables">The same as <c>GET /documents/{id}/tables?periodKey=</c> for that month.</param>
public sealed record DocumentOpeningDto(
    int? PeriodKey, PeriodCalendarDto Calendar, DocumentSummary? Document, IReadOnlyList<DocumentTableDto> Tables);

/// <summary>
/// C06: one read instead of a chain of four (card, calendar, then card and tables of the month). The right is <c>Document.View</c>.
/// </summary>
/// <remarks>
/// It has no rules of its own: each part is made by the handler of its single read, so what a role does not see is missing here too. Only the
/// profile and the visibility of the document are asked once for all of them.
/// </remarks>
public sealed class GetDocumentOpeningHandler(
    IDocumentStore documents,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IMonthColumnRouter months,
    BuildPeriodCalendarHandler buildCalendar,
    GetPeriodCalendarHandler getCalendar,
    GetDocumentHandler getDocument,
    GetDocumentTablesHandler getTables)
{
    private const string Permission = "Document.View";

    /// <summary>Reads the month, the calendar, the card and the list of tables.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The parts.</returns>
    public async Task<DocumentOpeningDto> HandleAsync(long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        var projectId = await documents.FindProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw DocumentVisibility.NotFound(documentId);

        // Completed before it is read, as in GET /projects/{id}/periods.
        await buildCalendar.HandleAsync(projectId, ct, profile).ConfigureAwait(false);
        var calendar = await getCalendar.HandleAsync(projectId, ct, known: profile).ConfigureAwait(false);

        if (calendar.Periods.FirstOrDefault(p => p.IsCurrent)?.PeriodKey is not { } current)
        {
            return new DocumentOpeningDto(null, calendar, null, []);
        }

        var periodKey = await OpensOnAsync(documentId, calendar, current, ct).ConfigureAwait(false);
        var card = await getDocument
            .HandleAsync(documentId, periodKey, includeStepApprovers: true, ct, profile)
            .ConfigureAwait(false);
        if (card is null)
        {
            // The page asks for that month itself and shows the refusal it gets.
            return new DocumentOpeningDto(periodKey, calendar, null, []);
        }

        var tables = await getTables.HandleAsync(documentId, periodKey, ct, profile).ConfigureAwait(false);

        return new DocumentOpeningDto(periodKey, calendar, card, tables);
    }

    /// <summary>
    /// A year document has one copy a year, kept in the first month of the year. Which documents these are says <see cref="IMonthColumnRouter"/>;
    /// its first month of the year is the first one of the calendar read above.
    /// </summary>
    private async Task<int> OpensOnAsync(long documentId, PeriodCalendarDto calendar, int current, CancellationToken ct)
    {
        var month = PeriodKey.Parse(current);

        return await months.GetDocumentAsync(documentId, month, ct).ConfigureAwait(false) is { } routed
               && months.RoutesComputedVersion(routed.TemplateVersionId)
            ? calendar.Periods.Where(p => PeriodKey.Parse(p.PeriodKey).Year == month.Year).Min(p => p.PeriodKey)
            : current;
    }
}
