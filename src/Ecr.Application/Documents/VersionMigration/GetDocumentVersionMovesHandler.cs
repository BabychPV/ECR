using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>One move of the project of the document to another version of the template (F191).</summary>
/// <param name="At">When, UTC.</param>
/// <param name="ByDisplayName">Who moved it; <c>#id</c> when the user is no longer there.</param>
/// <param name="FromVersion">Number of the version before.</param>
/// <param name="ToVersion">Number of the version after.</param>
/// <param name="FromPeriodKey">
/// The first month that moved, when it is one of the months the reader sees; <c>null</c> - it is not, or the whole project moved
/// (<paramref name="WholeProject"/>).
/// </param>
/// <param name="TypedColumns">
/// Columns with numbers people typed that the next load of a source may replace, as the move knew them: <c>SHEET.TABLE.COLUMN</c>, "old → new" where
/// the move changed the code. They are those of all documents of the project. Only columns the reader may see.
/// </param>
/// <param name="TypedColumnsOmitted">There were others: the record has a limit, or it cannot be told whether the reader may see them.</param>
/// <param name="WholeProject">The whole project moved, not from some month on.</param>
public sealed record DocumentVersionMoveDto(
    DateTime At, string ByDisplayName, string FromVersion, string ToVersion, int? FromPeriodKey, IReadOnlyList<string> TypedColumns,
    bool TypedColumnsOmitted, bool WholeProject);

/// <summary>Moves of the project of the document to other versions of the template, newest first (F191).</summary>
/// <param name="Moves">The moves since the document was created; empty - none since the system began to keep them.</param>
/// <param name="OlderOmitted">The project has older moves that are not here.</param>
public sealed record DocumentVersionMovesDto(IReadOnlyList<DocumentVersionMoveDto> Moves, bool OlderOmitted);

/// <summary>F191: the moves that touched the month (or the year) the reader has open. Right <c>Document.View</c>.</summary>
/// <remarks>
/// ⛔ Refused exactly as the card of the document is: the same <c>404</c> for a document of others and for a missing one.
///
/// A move before the document was created did not touch it and is not shown. A move whose record went to the archive of the journal is not shown either:
/// only the live journal is read, and <c>OlderOmitted</c> says so (B18).
///
/// ⛔ The name of a column the reader may not see is not told, and not that there was one. A code of a version the project has left may belong to a
/// column that is closed under its present code: it is shown only to one from whom nothing in the document is hidden, others learn that the list is
/// not whole.
/// </remarks>
public sealed class GetDocumentVersionMovesHandler(
    IAuditReader audit,
    IRepository<Document, long> documents,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IMonthColumnRouter? monthRouter = null,

    // The sheets of the document, for the months of a year; `null` - factories of tests.
    IDocumentStore? sheets = null)
{
    /// <summary>The right of reading the document; <see cref="DocumentVisibility.RequireCardAsync"/> checks it.</summary>
    public const string Permission = ListDocumentsHandler.Permission;

    /// <summary>The most moves in one answer (<c>OlderOmitted</c> says there are more).</summary>
    public const int MaxMoves = 20;

    private static readonly string[] RecordTypes = [VersionMoveRecord.EntityType];

    /// <summary>The moves of the template of this document that touched the open month.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="year">A document of the year layout: the moves that touched any month of the year the reader may see.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<DocumentVersionMovesDto> HandleAsync(long documentId, int periodKey, bool year, CancellationToken ct)
    {
        var key = PeriodKey.Parse(periodKey);
        var profile = await DocumentVisibility
            .RequireCardAsync(access, currentUser, documentId, periodKey, Permission, ct).ConfigureAwait(false);
        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw DocumentVisibility.NotFound(documentId);

        var records = await audit.ReadStructureChangesAsync(RecordTypes, projectId, MaxMoves + 1, ct).ConfigureAwait(false);

        // One command: the template and the age of the document.
        var document = await documents.FindAsync(documentId, ct).ConfigureAwait(false) ?? throw DocumentVisibility.NotFound(documentId);

        // Newest first: when the first one that is left out is older than the document, all that are left out are. So is all that went to the archive.
        var cut = records.Count > MaxMoves;
        var olderOmitted = cut
            ? records[MaxMoves].ChangedAt >= document.CreatedAt
            : await audit.HasArchivedStructureChangeAsync(VersionMoveRecord.EntityType, projectId, document.CreatedAt, ct).ConfigureAwait(false);
        if (records.Count == 0)
        {
            return new DocumentVersionMovesDto([], olderOmitted);
        }

        var calendar = year ? await YearDocumentPeriods.ResolveAsync(monthRouter, documentId, key, ct).ConfigureAwait(false) : null;
        var months = calendar is null
            ? [periodKey]
            : await DocumentVisibility.VisiblePeriodsAsync(access, profile, sheets, documentId, calendar, ct).ConfigureAwait(false);

        List<(StructureChangeView Entry, VersionMoveRecord Move)> touched = [];
        foreach (var entry in records.SkipLast(cut ? 1 : 0))
        {
            if (entry.ChangedAt >= document.CreatedAt
                && VersionMoveRecord.Read(entry.NewJson) is { } move
                && (document.TemplateId is { } own ? own == move.TemplateId : move.IsMain)
                && months.Any(m => m >= move.FromPeriodKey))
            {
                touched.Add((entry, move));
            }
        }

        var limits = touched.Exists(t => t.Move.TypedColumns.Count > 0)
            ? await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)
            : null;
        var names = limits is null ? null : new ReadableNames(limits, touched.SelectMany(t => t.Move.TypedColumns));

        // The first months too are named by the rule of every answer that names months; no command for a reader without limits.
        var firstMonths = await DocumentVisibility
            .VisiblePeriodsAsync(
                access, profile, sheets, documentId, [.. touched.Select(t => t.Move.FromPeriodKey).Where(m => m != 0).Distinct()], ct, (limits, null))
            .ConfigureAwait(false);

        return new DocumentVersionMovesDto([.. touched.Select(t => Shown(t.Entry, t.Move, months, firstMonths, names))], olderOmitted);
    }

    private static DocumentVersionMoveDto Shown(
        StructureChangeView entry, VersionMoveRecord move, IReadOnlyList<int> months, IReadOnlyList<int> firstMonths, ReadableNames? names)
    {
        List<string> columns = [];
        var omitted = move.TypedColumnCount > move.TypedColumns.Count;
        foreach (var column in move.TypedColumns)
        {
            var readable = names?.CanRead(column, months.Where(m => m >= move.FromPeriodKey));
            if (readable is true)
            {
                columns.Add(column);
            }

            omitted |= readable is null;
        }

        return new DocumentVersionMoveDto(
            entry.ChangedAt, entry.ChangedByDisplayName ?? "#" + entry.ChangedByUserId.ToString(CultureInfo.InvariantCulture),
            move.FromVersion, move.ToVersion, firstMonths.Contains(move.FromPeriodKey) ? move.FromPeriodKey : null, columns, omitted,
            WholeProject: move.FromPeriodKey == 0);
    }

    /// <summary>Which of the kept names the reader may see. The names are found in the structure of the document once.</summary>
    private sealed class ReadableNames
    {
        private readonly DocumentReadScope _limits;
        private readonly Dictionary<(string Sheet, string Table, string Column), List<int>> _columns = [];

        public ReadableNames(DocumentReadScope limits, IEnumerable<string> kept)
        {
            _limits = limits;
            foreach (var address in kept.SelectMany(VersionMoveRecord.AddressesOf))
            {
                if (Parts(address) is { } parts)
                {
                    _columns.TryAdd(parts, []);
                }
            }

            foreach (var sheet in limits.Snapshot.Sheets)
            {
                foreach (var table in sheet.Tables)
                {
                    foreach (var column in table.Columns)
                    {
                        if (_columns.TryGetValue((sheet.Code, table.Code, column.Code), out var ids))
                        {
                            ids.Add(column.Id);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Whether the name may be shown in one of these months at least: every column of it that the document has is readable. <c>null</c> - the
        /// document has none of them, and something in it is hidden from the reader, so it cannot be told.
        /// </summary>
        public bool? CanRead(string kept, IEnumerable<int> months)
        {
            List<int> ids = [];
            foreach (var address in VersionMoveRecord.AddressesOf(kept))
            {
                if (Parts(address) is { } parts && _columns.TryGetValue(parts, out var found))
                {
                    ids.AddRange(found);
                }
            }

            foreach (var month in months)
            {
                var limits = _limits.InPeriod(new PeriodKey(month));
                if (ids.Count == 0 ? HidesNothing(limits) : ids.TrueForAll(limits.CanReadColumn))
                {
                    return true;
                }
            }

            return ids.Count == 0 ? null : false;
        }

        private static bool HidesNothing(DocumentReadScope limits)
            => limits.HiddenSheetIds().Count == 0 && limits.HiddenTableIds().Count == 0 && limits.HiddenColumnIds().Count == 0;

        private static (string Sheet, string Table, string Column)? Parts(string address)
            => address.Split('.') is [var sheet, var table, var column] ? (sheet, table, column) : null;
    }
}
