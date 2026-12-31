using System.Data;
using System.Globalization;
using System.Text;
using Ecr.Application.Common;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Reading <c>aud.CellChange</c> (and the archive <c>arc.AuditCellChange</c>, NFR-8.9.6) with direct ADO.</summary>
/// <remarks>
/// ⚠ The <c>aud.*</c> tables live outside the EF model: the log is append-only, and
/// the application account has only <c>INSERT</c> and <c>SELECT</c> on it.
/// Keeping them in a <c>DbSet</c> would give the change tracker a capability it
/// does not have in the database — and it would show up on the first <c>SaveChanges</c>.
/// </remarks>
public sealed partial class AuditReader(
    EcrDbContext db, ILogger<AuditReader>? log = null, ChangedCellMarkCache? changedCells = null,
    ICellStore? cells = null) : IAuditReader
{
    /// <summary>The length of <c>aud.CellChange.RowKey</c> from the schema (<c>11-audit-tables.sql</c>).</summary>
    private const int RowKeySize = 100;

    /// <summary>The search string length bound; the handler truncates to it, and the parameter size is computed from it.</summary>
    private const int QueryMaxLength = 100;

    /// <summary>The length of <c>aud.CellChange.Origin</c> from the schema (<c>11-audit-tables.sql</c>).</summary>
    private const int OriginSize = 32;

    /// <summary>The length of <c>aud.StructureChange.EntityType</c> from the schema (<c>11-audit-tables.sql</c>).</summary>
    private const int EntityTypeSize = 64;

    /// <inheritdoc />
    public async Task<PagedResult<CellChangeView>> ReadCellChangesAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        filter = await NarrowVisibleToWindowAsync(connection, filter, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        var where = BuildCellChangeWhere(filter, command, AuditCursor.Decode(page.Cursor, filter.Sort));

        // ⛔ P1-07: the order is BY THE TABLE'S CLUSTERED KEY `(ChangedAt, Id)`, not by `Id`. Partitions go by
        // `ChangedAt`, so `ORDER BY Id` forced the engine to read the WHOLE volume cut off by the window (up to 92 days) and
        // sort it for every page; a forward (or backward, for cell history — AN-98) index walk
        // stops after `@take` rows. `Id` is the second component: a batch is written with one `ChangedAt`.
        // ⚠ The order comes from `filter.Sort` (by default newest first; previously the general log went from the oldest, and
        // the freshest lay on the last page). "By user" sorts the window — see `AuditPaging`.
        var order = AuditPaging.Order(filter.Sort, "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");
        var outerOrder = AuditPaging.OuterOrder(filter.Sort, "a", "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");

        var whereText = where.ToString();
        command.Parameters.AddWithValue("@take", page.Limit + 1);

        var rows = await WithArchiveFallbackAsync(
            async withArchive =>
            {
                command.CommandText = withArchive
                    ? CellChangesPageSql(whereText, order, outerOrder)
                    : CellChangesHotSql(whereText, order, outerOrder);

                return await ReadCellRowsAsync(command, ct).ConfigureAwait(false);
            },
            log).ConfigureAwait(false);

        var hasMore = rows.Count > page.Limit;
        var items = rows.Take(page.Limit).Select(r => r.View).ToList();

        // ⚠ TotalCount is null here: counting what is visible to the reader is done by the HANDLER
        // (`CountCellChangesByColumnAsync` + the S6 read bounds) — the port does not know what exactly the reader sees.
        return new PagedResult<CellChangeView>(
            items,
            hasMore ? EncodeCellCursor(filter.Sort, rows[page.Limit - 1]) : null,
            TotalCount: null);
    }

    private static string EncodeCellCursor(AuditSort sort, (long Id, CellChangeView View) last)
        => AuditCursor.Encode(sort, last.View.ChangedAt, last.Id, last.View.ChangedByUserId, last.View.ChangedByDisplayName);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellChangeColumnCount>> CountCellChangesByColumnAsync(
        CellChangeFilter filter, DateTime todayStartUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        filter = await NarrowVisibleToWindowAsync(connection, filter, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ The same WHERE as in the page read (one source — BuildCellChangeWhere): the window by
        // ChangedAt cuts off partitions, and the count reads only them. Without a cursor.
        var where = BuildCellChangeWhere(filter, command, after: null);

        // ⚠ A breakdown by column, not a single number: filtering by the read bounds (S6) is the caller's prerogative,
        // and a sum from hidden columns must not even exist next to the response. One pass, no join.
        var whereText = where.ToString();
        command.Parameters.Add("@today", SqlDbType.DateTime2).Value = todayStartUtc;

        return await WithArchiveFallbackAsync(
            async withArchive =>
            {
                command.CommandText = CellChangeCountSql(whereText, withArchive);

                var counts = new List<CellChangeColumnCount>();
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    counts.Add(new CellChangeColumnCount(
                        reader.GetInt32(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
                }

                return (IReadOnlyList<CellChangeColumnCount>)counts;
            },
            log).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CellChangeColumnView>> ReadChangedColumnsAsync(CellChangeFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        // ✎ AC-8: the same path as the page: tens of thousands of visible Land document Ids are first narrowed to the log columns
        // of the window, then — by the table variable `@visibleSet` (audit-filters-live D1).
        filter = await NarrowVisibleToWindowAsync(connection, filter, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        var whereText = BuildCellChangeWhere(filter, command, after: null).ToString();

        return await WithArchiveFallbackAsync(
            async withArchive =>
            {
                command.CommandText = ChangedColumnsSql(whereText, withArchive);

                var columns = new List<CellChangeColumnView>();
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    columns.Add(new CellChangeColumnView(
                        reader.GetInt32(0),
                        StringOrNull(reader, 1),
                        LocalizedOrNull(reader, 2),
                        StringOrNull(reader, 3),
                        LocalizedOrNull(reader, 4),
                        StringOrNull(reader, 5),
                        LocalizedOrNull(reader, 6)));
                }

                return (IReadOnlyList<CellChangeColumnView>)columns;
            },
            log).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ AC-8: distinct log columns by the <see cref="BuildCellChangeWhere"/> condition (hot + archive) with structure captions.
    /// </summary>
    /// <param name="where">The condition — ONE for both tables, together with the <c>@visibleSet</c> read bounds.</param>
    /// <param name="withArchive"><c>false</c> — only the hot log.</param>
    internal static string ChangedColumnsSql(string where, bool withArchive = true)
    {
        static string Named(string source)
            => """
               SELECT x.ColumnDefId, c.Code, c.HeaderL10n, sd.Code, sd.NameL10n, td.Code, td.NameL10n
                 FROM (
               """ + "\n" + source + "\n" + """
                      ) AS x
                 LEFT JOIN cfg.ColumnDef AS c ON c.Id = x.ColumnDefId
                 LEFT JOIN cfg.TableDef AS td ON td.Id = c.TableDefId
                 LEFT JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                ORDER BY x.ColumnDefId;
               """;

        var hot = Named("SELECT DISTINCT ColumnDefId FROM aud.CellChange WHERE (" + where + ")");
        if (!withArchive)
        {
            return WithVisiblePrelude(where, hot);
        }

        var archive = Named(
            "SELECT ColumnDefId FROM aud.CellChange WHERE (" + where + ")\n"
            + "UNION\n"
            + "SELECT ColumnDefId FROM arc.AuditCellChange WHERE (" + where + ")");

        return WithVisiblePrelude(where, WithArchiveProbe(hot, archive));
    }

    /// <summary>From how many visible columns the list is first narrowed to columns that changed in the document window.</summary>
    internal const int NarrowVisibleThreshold = 500;

    /// <summary>
    /// ✎ audit-filters-live D1: the read bounds of a Land document are tens of thousands of Ids (visible columns × template versions; the live
    /// copy, document 96: 125,263), while only a few hundred columns changed in the window (114). The list is narrowed to those present in the
    /// document log over the WHOLE window (hot + archive) — the result is the same (rows outside these columns in the window do not
    /// exist), and the page and count query receive a few hundred Ids instead of 766 KB of JSON.
    /// </summary>
    /// <remarks>
    /// ⛔ It only NARROWS <see cref="CellChangeFilter.VisibleColumnIds"/> (an intersection), never widens it: a column outside
    /// the read bounds will not appear, an empty intersection gives <c>1 = 0</c>. The window is the filter's full <c>From/To</c> without
    /// the cursor, so the set is a superset of the columns of any page.
    /// </remarks>
    private async Task<CellChangeFilter> NarrowVisibleToWindowAsync(
        SqlConnection connection, CellChangeFilter filter, CancellationToken ct)
    {
        if (filter.VisibleColumnIds is not { Count: > NarrowVisibleThreshold } visible || filter.DocumentId is not { } documentId)
        {
            return filter;
        }

        await using var command = connection.CreateCommand();
        foreach (var (name, value) in new[] { ("@from", filter.From), ("@to", filter.To) })
        {
            var edge = command.Parameters.Add(name, SqlDbType.DateTime2);
            edge.Scale = 3;
            edge.Value = value;
        }

        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;
        const string hot =
            "SELECT DISTINCT ColumnDefId FROM aud.CellChange WHERE ChangedAt >= @from AND ChangedAt < @to AND DocumentId = @documentId";
        const string archive =
            "\nUNION\nSELECT ColumnDefId FROM arc.AuditCellChange WHERE ChangedAt >= @from AND ChangedAt < @to AND DocumentId = @documentId";

        var present = await WithArchiveFallbackAsync(
            async withArchive =>
            {
                command.CommandText = withArchive
                    ? "IF OBJECT_ID(N'arc.AuditCellChange', N'U') IS NOT NULL\n" + hot + archive + ";\nELSE\n" + hot + ";"
                    : hot + ";";

                var ids = new HashSet<int>();
                await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    ids.Add(reader.GetInt32(0));
                }

                return ids;
            },
            log).ConfigureAwait(false);

        return filter with
        {
            VisibleColumnIds = [.. visible.Where(present.Contains)],
            MonthColumns = filter.MonthColumns is { } months
                ? [.. months.Select(m => m with { ColumnDefIds = [.. m.ColumnDefIds.Where(present.Contains)] })]
                : null,
        };
    }

    /// <summary>Reads a log page from an already prepared command.</summary>
    private static async Task<List<(long Id, CellChangeView View)>> ReadCellRowsAsync(SqlCommand command, CancellationToken ct)
    {
        var rows = new List<(long Id, CellChangeView View)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add((
                reader.GetInt64(0),
                new CellChangeView(
                    DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                    reader.GetInt32(2),
                    reader.GetInt64(3),
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),

                    // The author is the UserId, not the SID: a local user has no SID
                    // at all (R-A2, D-86).
                    reader.GetInt32(8),
                    reader.GetString(9),
                    reader.GetBoolean(10),
                    StringOrNull(reader, 11),
                    StringOrNull(reader, 12),
                    LocalizedOrNull(reader, 13),
                    StringOrNull(reader, 14),
                    LocalizedOrNull(reader, 15),
                    reader.IsDBNull(16)
                        ? null
                        : ((Ecr.Domain.Enums.CellDataType)reader.GetByte(16)).ToString(),
                    reader.GetBoolean(17),
                    StringOrNull(reader, 18),
                    LocalizedOrNull(reader, 19),
                    StringOrNull(reader, 20),
                    LocalizedOrNull(reader, 21),
                    LocalizedOrNull(reader, 22),
                    reader.GetBoolean(23),
                    reader.GetBoolean(24),
                    reader.GetInt64(0),
                    StringOrNull(reader, 25),

                    // The column scale — so that the client shows the value by the grid rule (at least Scale digits, U-05).
                    reader.IsDBNull(26) ? null : Convert.ToInt32(reader.GetValue(26), CultureInfo.InvariantCulture),

                    // ⛔ DOCUX (b19, live walkthrough): NOT `doc.TableRow.Ordinal` — for a row added by a human it is 0, and the log said
                    // "Row 0". The number on screen is computed by Application (`CellChangeRowPositions`, slice order); here — the instance.
                    RowOrdinal: null,
                    TableInstanceId: reader.IsDBNull(27) ? null : reader.GetInt64(27),
                    RowAddedByUser: reader.GetBoolean(28),
                    AuthorStoodIn: reader.GetBoolean(29))));
        }

        return rows;
    }

    /// <summary>
    /// Performs the read with the archive; a denial of the <c>SELECT</c> permission on the archive table drops the archive, not the log.
    /// </summary>
    /// <param name="run">The read: <c>true</c> — a batch with the archive, <c>false</c> — hot only.</param>
    /// <param name="log">The log; <c>null</c> — no recording.</param>
    /// <remarks>
    /// ⛔ The archive probe reads <c>arc.AuditCellChange</c> on EVERY access to the log. A service account
    /// with a narrow permission list (<c>D-264</c>: the customer's DBA gives only <c>EXECUTE</c> on <c>arc.usp_*</c>)
    /// without <c>SELECT</c> on the archive would give a 229 denial on EVERY log read, including the hot one — a regression
    /// relative to the state before NFR-8.9.6. So a permission denial (229/230) repeats the read on the hot table only, and
    /// the absence of the archive is visible in the service log.
    ///
    /// ⚠ The safe side: falling back to hot reveals nothing extra; a repeated denial already on the hot
    /// table (someone else's permission problem) is propagated upward unchanged.
    /// </remarks>
    internal static async Task<T> WithArchiveFallbackAsync<T>(Func<bool, Task<T>> run, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(run);

        try
        {
            return await run(true).ConfigureAwait(false);
        }
        catch (SqlException ex) when (ex.Number is 229 or 230)
        {
            if (log is not null)
            {
                LogArchiveNotReadable(log, ex.Number, ex);
            }

            return await run(false).ConfigureAwait(false);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Журнал змін комірок: немає права SELECT на архів аудиту (arc.AuditCellChange), помилка SQL {Number}; читається лише гарячий журнал. Видайте SELECT службовому обліковому запису (runbook п. 7.3).")]
    private static partial void LogArchiveNotReadable(ILogger logger, int number, Exception ex);

    /// <summary>Columns of a cell change log row shared by <c>aud.CellChange</c> and <c>arc.AuditCellChange</c>.</summary>
    private const string CellChangeColumns =
        "Id, ChangedAt, PeriodKey, DocumentId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit, IsOutOfWindow, IsOverwrite, Reason, TableRowId";

    /// <summary>
    /// Archive probe: whether <c>arc.AuditCellChange</c> has at least one row in the query window.
    /// </summary>
    /// <remarks>
    /// ⚠ Only the window by <c>ChangedAt</c> — the first key of the clustered index <c>(ChangedAt, Id)</c> and the
    /// partitioning key: the probe eliminates partitions the same way the query itself does, so for a "hot only" window
    /// (archive partitions are empty, and SWITCH switches only those older than the threshold) it is a single nearly free
    /// access to empty partitions. Other narrowings (document, column, search) are NOT part of the probe:
    /// it must remain a choice between two PLANS, not a second query.
    ///
    /// ⛔ The parameters <c>@from</c>/<c>@to</c> are <c>datetime2(3)</c> (see <see cref="BuildCellChangeWhere"/>): with
    /// <c>datetime</c> (<c>AddWithValue(DateTime)</c>) <c>EXISTS</c> over a partitioned table did NOT eliminate
    /// partitions — measured <c>Scan count 19</c> versus 1; on a full archive that is a visit to each of its partitions on
    /// EVERY log query. The guard is <c>AuditReaderArchiveTests</c> (table visits ≤ 1 on a hot window).
    /// </remarks>
    internal const string ArchiveWindowProbe = "ChangedAt >= @from AND ChangedAt < @to";

    /// <summary>
    /// The text of a cell change log page (NFR-8.9.6, D-247).
    /// </summary>
    /// <param name="where">The condition from <see cref="BuildCellChangeWhere"/> — ONE for both tables.</param>
    /// <param name="order">Order by the clustered key <c>(ChangedAt, Id)</c> in the query over the table.</param>
    /// <param name="outerOrder">The same order with the <c>a.</c> prefix — for the outer query.</param>
    /// <remarks>
    /// ⛔ Two plans in one batch. A window that does not touch the archive (the probe is empty) goes VERBATIM by the former
    /// query over <c>aud.CellChange</c> alone — the hot path changes neither in plan nor in cost. A window that
    /// touches the archive is a <c>UNION ALL</c> of two tables, each branch with its own <c>TOP (@take)</c> in the same
    /// order, and the outer <c>TOP</c> takes the page from at most <c>2 × @take</c> rows: the page cost
    /// does not grow with the archive size.
    ///
    /// ⛔ <c>{where}</c> is substituted into BOTH branches verbatim, with named parameters of the same names: the read
    /// bounds (<c>VisibleColumnIds</c>, R-11), the document, search and cursor apply to the archive with the same
    /// text as to the hot log. There is no separate "archive" condition that could be forgotten or weakened.
    ///
    /// ⚠ The cursor is a <c>(ChangedAt, Id)</c> pair and does not know the hot/archive boundary: SWITCH preserves the <c>Id</c>
    /// of rows, so the pair is unique across both tables together.
    ///
    /// ⚠ <c>OBJECT_ID(...) IS NOT NULL</c> — a database where <c>12-archive-tables.sql</c> has not been run yet is read
    /// the same way as before D-247 (without the archive), rather than failing on every log access.
    /// </remarks>
    internal static string CellChangesPageSql(string where, string order, string outerOrder)
        => WithVisiblePrelude(where, WithArchiveProbe(
            HotPageBody(where, order, outerOrder),
            ArchivePageBody(where, order, outerOrder)));

    /// <summary>The "hot only" plan: a log page over <c>aud.CellChange</c> alone (as before NFR-8.9.6).</summary>
    internal static string CellChangesHotSql(string where, string order, string outerOrder)
        => WithVisiblePrelude(where, HotPageBody(where, order, outerOrder));

    /// <summary>The "hot + archive" plan: <c>UNION ALL</c> of two tables, each branch with its own <c>TOP</c>.</summary>
    internal static string CellChangesWithArchiveSql(string where, string order, string outerOrder)
        => WithVisiblePrelude(where, ArchivePageBody(where, order, outerOrder));

    private static string HotPageBody(string where, string order, string outerOrder)
        => PageWithNames(
            AuditPaging.TopPage(CellChangeColumns, "aud.CellChange", where, order),
            fromArchive: "CAST(0 AS bit)",
            outerOrder);

    private static string ArchivePageBody(string where, string order, string outerOrder)
        => PageWithNames(
            "SELECT TOP (@take) " + CellChangeColumns + ", FromArchive\n"
            + "  FROM (\n"
            + "        SELECT " + CellChangeColumns + ", FromArchive\n"
            + "          FROM (" + AuditPaging.TopPage(
                CellChangeColumns + ", CAST(0 AS bit) AS FromArchive", "aud.CellChange", where, order) + ") AS h\n"
            + "        UNION ALL\n"
            + "        SELECT " + CellChangeColumns + ", FromArchive\n"
            + "          FROM (" + AuditPaging.TopPage(
                CellChangeColumns + ", CAST(1 AS bit) AS FromArchive", "arc.AuditCellChange", where, order) + ") AS r\n"
            + "       ) AS u\n"
            + " ORDER BY " + order,
            fromArchive: "a.FromArchive",
            outerOrder);

    /// <summary>
    /// Count of changes per column (NFR-8.9.6): the same condition and the same hot/archive plan choice.
    /// </summary>
    /// <param name="where">The condition from <see cref="BuildCellChangeWhere"/>.</param>
    /// <param name="withArchive"><c>false</c> — only the hot query (the archive is not read).</param>
    internal static string CellChangeCountSql(string where, bool withArchive = true)
    {
        const string select = """
            SELECT ColumnDefId,
                   COUNT_BIG(*),
                   COUNT_BIG(CASE WHEN ChangedAt >= @today THEN 1 END),
                   COUNT_BIG(CASE WHEN Origin IN (N'Import', N'ImportOverwrite') THEN 1 END),
                   COUNT_BIG(CASE WHEN Origin = N'Recalculation' THEN 1 END)
            """;

        // ✎ C-1 (D-475): the counter counts VALUE changes — value calculation error events do not change values. The Cell changes
        // tab itself (`ReadCellChangesAsync`) shows them.
        const string valueChangesOnly = " AND Origin NOT IN (N'CalcError', N'CalcErrorResolved')";
        var hot = select + "\n  FROM aud.CellChange\n WHERE (" + where + ")" + valueChangesOnly + "\n GROUP BY ColumnDefId;";
        if (!withArchive)
        {
            return WithVisiblePrelude(where, hot);
        }

        var archive = select + "\n"
            + "  FROM (SELECT ColumnDefId, ChangedAt, Origin FROM aud.CellChange WHERE (" + where + ")" + valueChangesOnly + "\n"
            + "        UNION ALL\n"
            + "        SELECT ColumnDefId, ChangedAt, Origin FROM arc.AuditCellChange WHERE (" + where + ")" + valueChangesOnly + ") AS x\n"
            + " GROUP BY ColumnDefId;";

        return WithVisiblePrelude(where, WithArchiveProbe(hot, archive));
    }

    /// <summary>The columns the reader sees with their months, when they differ (<see cref="CellChangeFilter.MonthColumns"/>).</summary>
    internal const string MonthSetName = "@monthSet";

    private const string MonthSetPrelude =
        "DECLARE " + MonthSetName + " TABLE (Id int NOT NULL, PeriodFrom int NOT NULL, PeriodTo int NOT NULL, PRIMARY KEY (Id, PeriodFrom));\n"
        + "INSERT INTO " + MonthSetName + " (Id, PeriodFrom, PeriodTo)\n"
        + "SELECT DISTINCT CAST(c.[value] AS int), s.f, s.t\n"
        + "  FROM OPENJSON(@monthColumns) WITH (s nvarchar(max) AS JSON, c nvarchar(max) AS JSON) AS g\n"
        + " CROSS APPLY OPENJSON(g.s) WITH (f int, t int) AS s\n"
        + " CROSS APPLY OPENJSON(g.c) AS c;\n";

    /// <summary>The name of the visible columns table variable referenced by the condition from <see cref="BuildCellChangeWhere"/>.</summary>
    internal const string VisibleSetName = "@visibleSet";

    /// <summary>
    /// ✎ audit-filters-live D1: the list of visible columns is parsed from <c>@visibleColumns</c> ONCE — into a table
    /// variable with a primary key — at the start of the batch, if the condition references it.
    /// </summary>
    /// <param name="where">The condition from <see cref="BuildCellChangeWhere"/>.</param>
    /// <param name="sql">The full batch text.</param>
    internal static string WithVisiblePrelude(string where, string sql)
        => where.Contains(MonthSetName, StringComparison.Ordinal) ? MonthSetPrelude + sql
            : where.Contains(VisibleSetName, StringComparison.Ordinal)
            ? "DECLARE " + VisibleSetName + " TABLE (Id int NOT NULL PRIMARY KEY);\n"
              + "INSERT INTO " + VisibleSetName + " (Id) SELECT DISTINCT CAST([value] AS int) FROM OPENJSON(@visibleColumns);\n"
              + sql
            : sql;

    /// <summary>Choice between the "hot only" and "hot + archive" plans by the <see cref="ArchiveWindowProbe"/> probe.</summary>
    private static string WithArchiveProbe(string hot, string archive)
        => "IF OBJECT_ID(N'arc.AuditCellChange', N'U') IS NOT NULL\n"
           + "BEGIN\n"
           + "    IF EXISTS (SELECT 1 FROM arc.AuditCellChange WHERE " + ArchiveWindowProbe + ")\n"
           + "    BEGIN\n" + archive + "\n    END\n"
           + "    ELSE\n"
           + "    BEGIN\n" + hot + "\n    END\n"
           + "END\n"
           + "ELSE\n"
           + "BEGIN\n" + hot + "\nEND";

    /// <summary>
    /// <c>R-18</c>: names — AFTER selecting the page, in the outer query. The window and cursor remain over the log
    /// table itself (partition elimination), and the three LEFT JOINs touch only <c>@take</c> rows. LEFT, not
    /// INNER: a deleted author, document or column has no right to hide the very fact of a change — the log is append-only.
    /// </summary>
    private static string PageWithNames(string pageSource, string fromArchive, string outerOrder)
        => $"""
            SELECT a.Id, a.ChangedAt, a.PeriodKey, a.DocumentId, a.RowKey, a.ColumnDefId,
                   a.OldValue, a.NewValue, a.ChangedByUserId, a.Origin, a.IsLateEdit,
                   u.DisplayName, d.BusinessKey, d.NameL10n, c.Code, c.HeaderL10n, c.DataType,
                   a.IsOutOfWindow, sd.Code, sd.NameL10n, td.Code, td.NameL10n, rd.LabelL10n,
                   {fromArchive}, a.IsOverwrite, a.Reason, c.Scale, tr.TableInstanceId,
                   CAST(CASE WHEN c.TableDefId IS NOT NULL AND rk.Found IS NULL THEN 1 ELSE 0 END AS bit) AS RowAddedByUser,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM doc.OwnerStandIn AS si
                                           WHERE si.ProjectId = d.ProjectId AND si.OwnerUserId = d.CreatedByUserId
                                             AND si.StandInUserId = a.ChangedByUserId) THEN 1 ELSE 0 END AS bit) AS AuthorStoodIn
              FROM (
                    {pageSource}
                   ) AS a
              LEFT JOIN sec.[User] AS u ON u.Id = a.ChangedByUserId
              LEFT JOIN doc.TableRow AS tr
                     ON tr.PeriodKey = a.PeriodKey AND tr.Id = a.TableRowId AND tr.RowKey = a.RowKey
              LEFT JOIN doc.Document AS d ON d.Id = a.DocumentId
              LEFT JOIN cfg.ColumnDef AS c ON c.Id = a.ColumnDefId
              LEFT JOIN cfg.TableDef AS td ON td.Id = c.TableDefId
              LEFT JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
              OUTER APPLY (SELECT TOP (1) r.LabelL10n
                             FROM cfg.RowDef AS r
                            WHERE r.TableDefId = c.TableDefId AND r.RowKey = a.RowKey AND r.IsDeleted = 0) AS rd
              -- ✎ Борги 27.11 (п. 5): ключа немає серед рядків шаблону (і видалених) — рядок додала людина.
              OUTER APPLY (SELECT TOP (1) 1 AS Found
                             FROM cfg.RowDef AS r
                            WHERE r.TableDefId = c.TableDefId AND r.RowKey = a.RowKey) AS rk
             ORDER BY {outerOrder}{AuditPaging.Hint(outerOrder)};
            """;

    /// <summary>Escapes <c>LIKE</c> special characters (<c>\ % _ [</c>) under <c>ESCAPE N'\'</c>; the length is no more than the bound.</summary>
    internal static string EscapeLike(string value)
    {
        var text = value.Length > QueryMaxLength ? value[..QueryMaxLength] : value;
        return text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal)
            .Replace("[", "\\[", StringComparison.Ordinal);
    }

    /// <summary>"Owner period → column" pairs as one JSON array <c>[{"p":…,"c":…}]</c> (parameter <c>@ownerColumns</c>).</summary>
    private static string OwnerColumnsJson(IReadOnlyList<CellChangeOwnerColumns> owners)
        => "[" + string.Join(
            ",",
            owners.SelectMany(o => o.ColumnDefIds.Select(c =>
                "{\"p\":" + o.PeriodKey.ToString(CultureInfo.InvariantCulture)
                + ",\"c\":" + c.ToString(CultureInfo.InvariantCulture) + "}"))) + "]";

    /// <summary>Months and their columns as <c>[{"s":[{"f":…,"t":…}],"c":[…]}]</c> (parameter <c>@monthColumns</c>).</summary>
    private static string MonthColumnsJson(IReadOnlyList<CellChangeMonthColumns> months)
        => System.Text.Json.JsonSerializer.Serialize(
            months.Select(m => new { s = m.Spans.Select(s => new { f = s.From, t = s.To }), c = m.ColumnDefIds }));

    /// <summary>
    /// WHERE over <c>aud.CellChange</c> by the filter: the window, an optional cursor and narrowings.
    /// The parameters are added to <paramref name="command"/>.
    /// </summary>
    internal static StringBuilder BuildCellChangeWhere(
        CellChangeFilter filter, SqlCommand command, AuditPosition? after)
    {
        // ⚠ The ChangedAt window is FIRST in the WHERE not for style: it is what
        // eliminates partitions. The Id cursor is added to it, not instead of it —
        // otherwise page 20 would read the entire log.
        var where = new StringBuilder("ChangedAt >= @from AND ChangedAt < @to");

        // ⛔ NFR-8.9.6: `datetime2(3)` — the column width, not `datetime`, which `AddWithValue(DateTime)` would give.
        // With a `datetime` parameter the TWO-TABLE QUERY (hot + archive, UNION ALL) did not eliminate partitions:
        // measured 19 visits to each table instead of 1 (`AuditReaderArchiveTests`). The same lesson as with
        // `@afterAt` below and `@since` in `LastChangesSql`.
        var (windowFrom, windowTo) = AuditPaging.Window(filter.Sort, filter.From, filter.To, after);
        foreach (var (name, value) in new[] { ("@from", windowFrom), ("@to", windowTo) })
        {
            var edge = command.Parameters.Add(name, SqlDbType.DateTime2);
            edge.Scale = 3;
            edge.Value = value;
        }

        // ⚠ The cursor is the full ordering key (P1-07): by time it is the clustered key pair `(ChangedAt, Id)` (the first condition is
        // the range boundary for the seek, the second is the exact "strictly after"; without it rows with the same `ChangedAt` (a batch)
        // would be repeated or lost at the page boundary), by user — (name, UserId, ChangedAt, Id).
        // `@afterAt` is `datetime2(3)`, the column width: another precision would force converting the COLUMN.
        AuditPaging.AppendKeyset(where, filter.Sort, after, command, "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");

        // ⛔ A condition is added ONLY when there is a value, and each one with a named
        // parameter. The rule "no value in the query text" has no exceptions
        // (see the comment in ReadStructureChangesAsync below).
        //
        // ⚠ String parameters are TYPED together with the length, not via
        // AddWithValue: an untyped string goes as nvarchar(4000) and gives a separate
        // plan per value length — the same lesson as `WR-01` in No. 14.
        // Lengths are taken from the schema (`11-audit-tables.sql`: RowKey nvarchar(100),
        // Origin nvarchar(32)), not from memory.
        void And(string clause, string name, object value, SqlDbType type, int size = 0)
        {
            where.Append("\n                   AND ").Append(clause);

            var parameter = command.Parameters.Add(name, type);
            if (size > 0)
            {
                parameter.Size = size;
            }

            parameter.Value = value;
        }

        if (filter.DocumentId is { } documentId)
        {
            And("DocumentId = @documentId", "@documentId", documentId, SqlDbType.BigInt);
        }

        if (filter.RowKey is { } rowKey)
        {
            And("RowKey = @rowKey", "@rowKey", rowKey, SqlDbType.NVarChar, RowKeySize);
        }

        if (filter.ColumnDefId is { } columnDefId)
        {
            if (filter.ColumnLineage is { Count: > 1 } lineage)
            {
                // ⛔ V-4: the same cell on columns of other template versions (a project move) — the history is not cut off.
                // The list is bounded by the number of template versions; the same kind of condition as `@visibleColumns` below.
                where.Append("\n                   AND ColumnDefId IN (SELECT CAST([value] AS int) FROM OPENJSON(@columnLineage))");
                command.Parameters.Add("@columnLineage", SqlDbType.NVarChar, -1).Value =
                    "[" + string.Join(",", lineage.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";
            }
            else
            {
                And("ColumnDefId = @columnDefId", "@columnDefId", columnDefId, SqlDbType.Int);
            }
        }

        if (filter.ChangedByUserId is { } changedBy)
        {
            And("ChangedByUserId = @changedBy", "@changedBy", changedBy, SqlDbType.Int);
        }

        if (filter.PeriodKey is { } periodKey)
        {
            if (filter.OtherPeriodKeys is { Count: > 0 } otherPeriods)
            {
                // ✎ LAND-YEAR L6 (the sheet's annual log): other months of the year in which the reader sees ALL columns of
                // `@visibleColumns` — the period condition becomes "the view OR one of these months OR the owner pair"; the visible
                // columns below apply to all branches. A month with narrower bounds does not get here — it goes by pairs.
                where.Append(
                    "\n                   AND (PeriodKey = @periodKey"
                    + " OR PeriodKey IN (SELECT CAST([value] AS int) FROM OPENJSON(@otherPeriods))");
                command.Parameters.Add("@periodKey", SqlDbType.Int).Value = periodKey;
                command.Parameters.Add("@otherPeriods", SqlDbType.NVarChar, -1).Value =
                    "[" + string.Join(",", otherPeriods.Select(p => p.ToString(CultureInfo.InvariantCulture))) + "]";
                if (filter.OwnerPeriodColumns is { Count: > 0 } pairs)
                {
                    where.Append(
                        " OR EXISTS (SELECT 1 FROM OPENJSON(@ownerColumns) WITH (p int '$.p', c int '$.c') AS o"
                        + " WHERE o.p = PeriodKey AND o.c = ColumnDefId)");
                    command.Parameters.Add("@ownerColumns", SqlDbType.NVarChar, -1).Value = OwnerColumnsJson(pairs);
                }

                where.Append(')');
            }
            else if (filter.OwnerPeriodColumns is { Count: > 0 } owners)
            {
                // ⛔ Q-17 (LAND-YEAR G1/G2): changes of columns owned by another period (the year anchor / month M{m}) live
                // in the owner period. Pairs (period, column) — as ONE JSON parameter in the same query (no N+1),
                // before `TOP` and the cursor; the remaining narrowings (visible columns, document, author) apply to both branches. The list is already
                // narrowed by the handler with the read bounds — here it opens nothing beyond itself.
                And(
                    "(PeriodKey = @periodKey OR EXISTS (SELECT 1 FROM OPENJSON(@ownerColumns) WITH (p int '$.p', c int '$.c') AS o"
                    + " WHERE o.p = PeriodKey AND o.c = ColumnDefId))",
                    "@periodKey",
                    periodKey,
                    SqlDbType.Int);
                command.Parameters.Add("@ownerColumns", SqlDbType.NVarChar, -1).Value = OwnerColumnsJson(owners);
            }
            else
            {
                // AN-98: the period is a separate axis from the `ChangedAt` window; filtering on the server, BEFORE `TOP` and the cursor.
                And("PeriodKey = @periodKey", "@periodKey", periodKey, SqlDbType.Int);
            }
        }

        if (filter.Origin is { } origin)
        {
            And("Origin = @origin", "@origin", origin, SqlDbType.NVarChar, OriginSize);
        }

        if (filter.VisibleColumnIds is { } visible)
        {
            // ⛔ R-11: the read bounds are IN THE QUERY, before TOP and the cursor. Filtering after reading a page made
            // nextCursor an oracle for "there are hidden changes further" and gave an empty/shorter page with limit=1.
            // The list goes as ONE JSON parameter (OPENJSON), not by concatenating the query text.
            if (visible.Count == 0)
            {
                where.Append("\n                   AND 1 = 0");
            }
            else if (filter.MonthColumns is { } months)
            {
                // The columns differ by month: the pair decides, and the union in VisibleColumnIds opens nothing. One parse per batch
                // into a table variable with a key, as for @visibleSet.
                where.Append(
                    "\n                   AND EXISTS (SELECT 1 FROM " + MonthSetName + " AS seen WHERE seen.Id = ColumnDefId"
                    + " AND PeriodKey BETWEEN seen.PeriodFrom AND seen.PeriodTo)");
                command.Parameters.Add("@monthColumns", SqlDbType.NVarChar, -1).Value = MonthColumnsJson(months);
            }
            else
            {
                // ✎ audit-filters-live D1: the condition is on the TABLE VARIABLE @visibleSet (PK), filled by ONE
                // OPENJSON parse at the start of the batch (VisibleColumnsPrelude). The subquery `IN (… OPENJSON(@visibleColumns))`
                // was placed by the optimizer as the inner side of nested loops and parsed the JSON FOR EVERY log row:
                // live copy, document 96 (125,263 Ids with lineage, 766 KB of JSON) — over 45 s, on live — a 503 timeout.
                where.Append("\n                   AND ColumnDefId IN (SELECT Id FROM " + VisibleSetName + ")");
                command.Parameters.Add("@visibleColumns", SqlDbType.NVarChar, -1).Value =
                    "[" + string.Join(",", visible.Select(v => v.ToString(CultureInfo.InvariantCulture))) + "]";
            }
        }

        if (filter.Query is { Length: > 0 } query)
        {
            // ⛔ UI-38, C3: search by document business key, row key or column code. The value is a
            // PARAMETER, and LIKE special characters are escaped (`\` as ESCAPE): a user who typed `100%` or `[a`
            // searches for these characters literally, rather than composing a pattern. The subqueries go into the WHERE BEFORE `TOP`, so the page
            // and the count see the same set; visibility (S6) is filtered by the handler the same way as without a search.
            And(
                """
                (RowKey LIKE @q ESCAPE N'\'
                        OR DocumentId IN (SELECT Id FROM doc.Document WHERE BusinessKey LIKE @q ESCAPE N'\')
                        OR ColumnDefId IN (SELECT Id FROM cfg.ColumnDef WHERE Code LIKE @q ESCAPE N'\'))
                """,
                "@q",
                "%" + EscapeLike(query) + "%",
                SqlDbType.NVarChar,
                (2 * QueryMaxLength) + 2);
        }

        if (filter.HumanOnly)
        {
            // ⚠ A constant from the shared "human decision" list (not user input): the sheet log does not show
            // recalculation, integration and migration as "human actions".
            where.Append("\n                   AND Origin IN (" + Ecr.Application.Documents.CellChangeOrigins.HumanOriginsSql + ")");
        }

        if (filter.LateOnly)
        {
            // ⚠ A constant, not a parameter: the value comes not from outside but from
            // the filter's own form — parameterizing the literal `1` protects
            // nothing and only hides the condition from the plan reader.
            where.Append("\n                   AND IsLateEdit = 1");
        }

        return where;
    }

    /// <summary>The query text for the history of one configuration entity (Q1-05); separate so that a test measures the plan of the production text.</summary>
    /// <param name="typeParameterNames">Names of entity type parameters (<c>@t0</c>, <c>@t1</c>…).</param>
    /// <returns>T-SQL with the parameters <c>@take</c>, <c>@entityId</c> and the passed <c>@tN</c>.</returns>
    /// <remarks>
    /// ⚠ The predicate <c>EntityType IN (...) AND EntityId = @entityId</c> is served by <c>IX_StructureChange_Entity</c>
    /// (<c>11-audit-tables.sql</c>): a seek on the entity and the order <c>ChangedAt DESC, Id DESC</c> by a backward pass
    /// of the index. Without it the query did a backward scan of the clustered key <c>(ChangedAt, Id)</c> of all partitions.
    /// </remarks>
    internal static string StructureHistorySql(IReadOnlyList<string> typeParameterNames)
        => $"""
            SELECT TOP (@take)
                   s.ChangedAt, s.EntityType, s.EntityId, s.Operation,
                   s.OldJson, s.NewJson, s.ChangeReason, s.ChangedByUserId, u.DisplayName
              FROM aud.StructureChange AS s
              LEFT JOIN sec.[User] AS u ON u.Id = s.ChangedByUserId
             WHERE s.EntityType IN ({string.Join(", ", typeParameterNames)})
                   AND s.EntityId = @entityId
             ORDER BY s.ChangedAt DESC, s.Id DESC;
            """;

    /// <inheritdoc />
    public async Task<IReadOnlyList<StructureChangeView>> ReadStructureChangesAsync(
        IReadOnlyList<string> entityTypes, int entityId, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entityTypes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        if (entityTypes.Count == 0)
        {
            return [];
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⛔ Types are substituted with NAMED parameters, not by concatenating
        // strings: the list comes from code, but the rule "no value in the
        // query text" has no exceptions — the exception "it's ours here" is exactly how
        // concatenation gets into a place where the value is already foreign.
        var names = entityTypes.Select((_, i) => $"@t{i.ToString(CultureInfo.InvariantCulture)}").ToList();
        for (var i = 0; i < entityTypes.Count; i++)
        {
            command.Parameters.AddWithValue(names[i], entityTypes[i]);
        }

        command.CommandText = StructureHistorySql(names);

        command.Parameters.AddWithValue("@take", limit);
        command.Parameters.AddWithValue("@entityId", entityId);

        var rows = new List<StructureChangeView>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new StructureChangeView(
                DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt32(7),
                StringOrNull(reader, 8)));
        }

        return rows;
    }

    /// <summary>One seek in each month of the archive since <c>@since</c> (<c>IX_StructureChange_Entity</c>); it stops at the first record.</summary>
    internal const string ArchivedStructureChangeSql = """
        SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM arc.AuditStructureChange AS a
                                       WHERE a.EntityType = @type AND a.EntityId = @id AND a.ChangedAt >= @since)
                         THEN 1 ELSE 0 END AS bit);
        """;

    /// <inheritdoc />
    public Task<bool> HasArchivedStructureChangeAsync(string entityType, int entityId, DateTime since, CancellationToken ct)
        => WithArchiveFallbackAsync(
            async withArchive =>
            {
                if (!withArchive)
                {
                    return false;
                }

                await using var connection = new SqlConnection(db.Database.GetConnectionString());
                await connection.OpenAsync(ct).ConfigureAwait(false);
                await using var command = connection.CreateCommand();
                command.CommandText = ArchivedStructureChangeSql;
                command.Parameters.Add("@type", SqlDbType.NVarChar, 64).Value = entityType;
                command.Parameters.Add("@id", SqlDbType.Int).Value = entityId;
                var from = command.Parameters.Add("@since", SqlDbType.DateTime2);
                from.Scale = 3;
                from.Value = since;
                return (bool)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
            },
            log);

    /// <inheritdoc />
    public async Task<IReadOnlyList<StructureChangeView>> ReadRegistrySetSwitchesAsync(
        string registryCode, int limit, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(registryCode);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ `ISJSON` is in a CASE, not a separate WHERE condition: SQL Server does not guarantee the order of conditions,
        // and `OPENJSON` over a record of an older format would fail the entire read.
        command.CommandText = """
            SELECT TOP (@take)
                   s.ChangedAt, s.EntityType, s.EntityId, s.Operation,
                   s.OldJson, s.NewJson, s.ChangeReason, s.ChangedByUserId, u.DisplayName
              FROM aud.StructureChange AS s
              LEFT JOIN sec.[User] AS u ON u.Id = s.ChangedByUserId
             WHERE s.EntityType = N'cfg.RegistryDef'
                   AND s.EntityId = 0
                   AND EXISTS (
                       SELECT 1
                         FROM OPENJSON(CASE WHEN ISJSON(s.NewJson) = 1 THEN s.NewJson END, '$.registryCodes') AS j
                        WHERE j.type = 1 AND j.value = @code)
             ORDER BY s.ChangedAt DESC, s.Id DESC;
            """;

        command.Parameters.AddWithValue("@take", limit);
        command.Parameters.Add("@code", SqlDbType.NVarChar, 4000).Value = registryCode;

        var rows = new List<StructureChangeView>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new StructureChangeView(
                DateTime.SpecifyKind(reader.GetDateTime(0), DateTimeKind.Utc),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.GetInt32(7),
                StringOrNull(reader, 8)));
        }

        return rows;
    }

    /// <inheritdoc />
    public async Task<PagedResult<StructureChangeView>> ReadStructureJournalAsync(
        StructureChangeFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        var after = AuditCursor.Decode(page.Cursor, filter.Sort);
        var where = StructureJournalWhere(command, filter, after);
        AuditPaging.AppendKeyset(
            where, filter.Sort, after, command,
            "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");

        // ⚠ `R-18`: the author name is in the outer query, after selecting the page
        // (the same reason as in `ReadCellChangesAsync`). The order is by the clustered key `(ChangedAt, Id)` (by default
        // newest first; previously `ORDER BY Id` — oldest first).
        var order = AuditPaging.Order(filter.Sort, "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");
        var outerOrder = AuditPaging.OuterOrder(filter.Sort, "s", "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");
        command.CommandText = $"""
            SELECT s.Id, s.ChangedAt, s.EntityType, s.EntityId, s.Operation,
                   s.OldJson, s.NewJson, s.ChangeReason, s.ChangedByUserId, u.DisplayName
              FROM (
                    {AuditPaging.TopPage(JournalColumns, "aud.StructureChange", where.ToString(), order)}
                   ) AS s
              LEFT JOIN sec.[User] AS u ON u.Id = s.ChangedByUserId
             ORDER BY {outerOrder}{AuditPaging.Hint(outerOrder)};
            """;

        command.Parameters.Add("@take", SqlDbType.Int).Value = page.Limit + 1;

        var rows = new List<(long Id, StructureChangeView View)>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt64(0),
                    new StructureChangeView(
                        DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                        reader.GetString(2),
                        reader.GetInt32(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.IsDBNull(6) ? null : reader.GetString(6),
                        reader.IsDBNull(7) ? null : reader.GetString(7),
                        reader.GetInt32(8),
                        StringOrNull(reader, 9))));
            }
        }

        var hasMore = rows.Count > page.Limit;
        var items = rows.Take(page.Limit).Select(r => r.View).ToList();
        var last = hasMore ? rows[page.Limit - 1] : default;

        return new PagedResult<StructureChangeView>(
            await WithEntityLabelsAsync(connection, items, ct).ConfigureAwait(false),
            hasMore
                ? AuditCursor.Encode(filter.Sort, last.View.ChangedAt, last.Id, last.View.ChangedByUserId, last.View.ChangedByDisplayName)
                : null,
            TotalCount: null);
    }

    /// <summary>
    /// The columns of a page of the journal. The path of a project (<see cref="VersionPathRecord"/>) stays out: up to 700 KB of ids for the system; its reason
    /// says in one line what a person may want to know.
    /// </summary>
    private const string JournalColumns =
        $"Id, ChangedAt, EntityType, EntityId, Operation, OldJson, CASE WHEN EntityType = N'{VersionPathRecord.EntityType}' THEN NULL ELSE NewJson END AS NewJson, ChangeReason, ChangedByUserId";

    /// <summary>Tables whose code/key is shown instead of a number in the "Entity" column (a type without a schema prefix → table, column).</summary>
    private static readonly Dictionary<string, (string Table, string Label)> EntityLabelSources =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["ColumnDef"] = ("cfg.ColumnDef", "Code"),
            ["TableDef"] = ("cfg.TableDef", "Code"),
            ["SheetDef"] = ("cfg.SheetDef", "Code"),
            ["RowDef"] = ("cfg.RowDef", "RowKey"),
            ["RegistryDef"] = ("cfg.RegistryDef", "Code"),
            ["VersionPath"] = ("doc.Project", "Code"), // F187: Project.VersionPath

            // Acceptance 08.11 (i5): "Document period reopen · 1" said nothing — the caption is "document number · 2026-01", for a project of
            // quarters "· Q1 2026", of years "· 2026" (as `HeaderSheetLayout.PeriodLabel`).
            // The number is a subquery by the row key (not a join, to keep the query shape shared); CONCAT does not produce NULL.
            ["DocumentPeriodReopen"] = (
                "doc.DocumentPeriodReopen r",
                "CONCAT((SELECT d.BusinessKey FROM doc.Document d WHERE d.Id = r.DocumentId), N' · ', "
                + "(SELECT CASE p.PeriodKind "
                + "WHEN 1 THEN CONCAT(N'Q', r.PeriodKey % 100, N' ', r.PeriodKey / 100) "
                + "WHEN 2 THEN CONCAT(N'', r.PeriodKey / 100) "
                + "ELSE CONCAT(r.PeriodKey / 100, N'-', RIGHT(CONCAT(N'0', r.PeriodKey % 100), 2)) END "
                + "FROM doc.Document d JOIN doc.Project p ON p.Id = d.ProjectId WHERE d.Id = r.DocumentId))"),
            ["Project"] = ("doc.Project", "Code"),
            ["VersionMove"] = ("doc.Project", "Code"), // F191: Project.VersionMove
        };

    /// <summary>
    /// Page entity captions: ONE query per entity type by the PAGE keys (not the log), without a join.
    /// A deleted entity or a type outside the list — without a caption (the client will show the identifier).
    /// </summary>
    /// <remarks>
    /// ⚠ The caption is the CURRENT entity code, not the one at the time of the change: the log evidence carries <c>EntityType</c>/<c>EntityId</c>
    /// unchanged, the caption is only a reading convenience.
    /// </remarks>
    private static async Task<IReadOnlyList<StructureChangeView>> WithEntityLabelsAsync(
        SqlConnection connection, List<StructureChangeView> items, CancellationToken ct)
    {
        var labels = new Dictionary<(string Type, int Id), string>();
        var groups = items
            .Where(i => i.EntityId > 0 && EntityLabelSources.ContainsKey(TrimSchema(i.EntityType)))
            .GroupBy(i => TrimSchema(i.EntityType), StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var (table, column) = EntityLabelSources[group.Key];
            await using var command = connection.CreateCommand();

            // The table and column name come from the closed dictionary above, not from the client; keys go as one JSON parameter.
            command.CommandText =
                $"SELECT Id, {column} FROM {table} WHERE Id IN (SELECT CAST([value] AS int) FROM OPENJSON(@ids));";
            command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value =
                "[" + string.Join(",", group.Select(i => i.EntityId.ToString(CultureInfo.InvariantCulture)).Distinct()) + "]";

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                labels[(group.Key, reader.GetInt32(0))] = reader.GetString(1);
            }
        }

        var labelled = items.Select(i =>
            labels.TryGetValue((TrimSchema(i.EntityType), i.EntityId), out var label) ? i with { EntityLabel = label }
            : SnapshotCode(i) is { } code ? i with { EntityLabel = code }
            : i).ToList();

        // (j6) Permit history and month split: the caption comes from the record's own JSON (a segment could have been cancelled and deleted).
        return await WithPermitHistoryLabelsAsync(connection, labelled, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The code of a DELETED entity — from the snapshot that the log wrote at deletion time (<c>OldJson.code</c>, <c>NewJson</c>
    /// empty).
    /// </summary>
    /// <remarks>
    /// ⛔ F13 c1 (09.11): a project deletion row was read as "Project · 2 Deleted —": the current row no longer exists, and the caption
    /// fell back to the number although the code (<c>DeleteProjectHandler</c>) lay in the record itself.
    /// </remarks>
    private static string? SnapshotCode(StructureChangeView item)
    {
        if (item.NewJson is not null || string.IsNullOrWhiteSpace(item.OldJson))
        {
            return null;
        }

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(item.OldJson);

            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                   && json.RootElement.TryGetProperty("code", out var code)
                   && code.ValueKind == System.Text.Json.JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(code.GetString())
                ? code.GetString()
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string TrimSchema(string entityType)
    {
        var dot = entityType.LastIndexOf('.');

        return dot < 0 ? entityType : entityType[(dot + 1)..];
    }

    /// <inheritdoc />
    public async Task<int> CountStructureJournalAsync(StructureChangeFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM aud.StructureChange WHERE {StructureJournalWhere(command, filter)};";

        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>The shared condition of the list and the count: the export ceiling counts exactly what the list will return.</summary>
    /// <remarks>
    /// ⚠ The window FIRST (it eliminates partitions and is a prefix of the clustered key
    /// <c>(ChangedAt, Id)</c>), each narrowing — only when there is a value and only with
    /// a named TYPED parameter.
    /// </remarks>
    private static StringBuilder StructureJournalWhere(SqlCommand command, StructureChangeFilter filter, AuditPosition? after = null)
    {
        var where = new StringBuilder("ChangedAt >= @from AND ChangedAt < @to");

        if (filter.EntityType is { } entityType)
        {
            where.Append("\n                   AND EntityType = @entityType");
            command.Parameters.Add("@entityType", SqlDbType.NVarChar, EntityTypeSize).Value = entityType;
        }

        if (filter.ChangedByUserId is { } changedBy)
        {
            where.Append("\n                   AND ChangedByUserId = @changedBy");
            command.Parameters.Add("@changedBy", SqlDbType.Int).Value = changedBy;
        }

        // ⚠ `datetime2(3)` is the column width from the schema: another precision would force
        // converting the COLUMN, and the window would stop eliminating partitions.
        var (windowFrom, windowTo) = AuditPaging.Window(filter.Sort, filter.From, filter.To, after);
        foreach (var (name, value) in new[] { ("@from", windowFrom), ("@to", windowTo) })
        {
            var moment = command.Parameters.Add(name, SqlDbType.DateTime2);
            moment.Scale = 3;
            moment.Value = value;
        }

        return where;
    }

    /// <inheritdoc />
    public async Task<PagedResult<WorkflowEventView>> ReadWorkflowEventsAsync(
        WorkflowEventFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ `wf.ApprovalEvent` is not a partitioned approval events table (clustered key `Id`, there is no index on `At`):
        // the `At` window cuts rows but not pages, so a page reads the window and sorts it (Top-N sort).
        // There are dozens of events per sheet per period, so this is cheap; an `(At, Id)` index is a migration needed only at a volume
        // above ~10^6 events (see the lane/integ-audit-sort report).
        var after = AuditCursor.Decode(page.Cursor, filter.Sort);
        var where = WorkflowEventWhere(command, filter, after);

        const string userKey = "ISNULL(ByUserId, 0)";
        AuditPaging.AppendKeyset(where, filter.Sort, after, command, "At", "Id", "ByUserId", userKey);
        var order = AuditPaging.Order(filter.Sort, "At", "Id", "ByUserId", userKey);
        var outerOrder = AuditPaging.OuterOrder(filter.Sort, "a", "At", "Id", "ByUserId", userKey);

        // ⚠ Document/sheet/author names are in the outer query, after selecting the page (R-18), LEFT: a deleted
        // document or user does not hide the event itself.
        command.CommandText = $"""
            SELECT a.Id, a.At, a.Action, a.FromStatus, a.ToStatus, a.Reason, a.ByUserId, u.DisplayName,
                   a.DocumentId, d.BusinessKey, a.SheetDefId, sd.Code, a.PeriodKey, a.StepOrdinal, a.SheetCopyId,
                   CASE WHEN a.StoodInForUserId IS NOT NULL THEN ISNULL(o.DisplayName, CONCAT(N'#', a.StoodInForUserId)) END
              FROM (
                    {AuditPaging.TopPage("Id, At, Action, FromStatus, ToStatus, Reason, ByUserId, DocumentId, SheetDefId, PeriodKey, StepOrdinal, SheetCopyId, StoodInForUserId", "wf.ApprovalEvent", where.ToString(), order, at: "At", userColumn: "ByUserId")}
                   ) AS a
              LEFT JOIN sec.[User] AS u ON u.Id = a.ByUserId
              LEFT JOIN sec.[User] AS o ON o.Id = a.StoodInForUserId
              LEFT JOIN doc.Document AS d ON d.Id = a.DocumentId
              LEFT JOIN cfg.SheetDef AS sd ON sd.Id = a.SheetDefId
             ORDER BY {outerOrder}{AuditPaging.Hint(outerOrder)};
            """;

        command.Parameters.Add("@take", SqlDbType.Int).Value = page.Limit + 1;

        var rows = new List<(long Id, WorkflowEventView View)>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt64(0),
                    new WorkflowEventView(
                        DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                        ((Ecr.Domain.Entities.Workflow.ApprovalAction)reader.GetByte(2)).ToString(),
                        ((Ecr.Domain.Enums.DocumentStatus)reader.GetByte(3)).ToString(),
                        ((Ecr.Domain.Enums.DocumentStatus)reader.GetByte(4)).ToString(),
                        StringOrNull(reader, 5),
                        reader.IsDBNull(6) ? null : reader.GetInt32(6),
                        StringOrNull(reader, 7),
                        reader.GetInt64(8),
                        StringOrNull(reader, 9),
                        reader.GetInt32(10),
                        StringOrNull(reader, 11),
                        reader.GetInt32(12),
                        reader.IsDBNull(13) ? null : reader.GetInt32(13),
                        reader.IsDBNull(14) ? null : reader.GetInt64(14),
                        InPlaceOfDisplayName: StringOrNull(reader, 15))));
            }
        }

        var hasMore = rows.Count > page.Limit;
        var last = hasMore ? rows[page.Limit - 1] : default;

        return new PagedResult<WorkflowEventView>(
            rows.Take(page.Limit).Select(r => r.View).ToList(),
            hasMore
                ? AuditCursor.Encode(filter.Sort, last.View.ChangedAt, last.Id, last.View.ChangedByUserId ?? 0, last.View.ChangedByDisplayName)
                : null,
            TotalCount: null);
    }

    /// <summary>The shared condition of the list and count of security events (the window first, narrowings by typed parameters).</summary>
    private static StringBuilder SecurityEventWhere(SqlCommand command, SecurityEventFilter filter, AuditPosition? after = null)
    {
        var where = new StringBuilder("ChangedAt >= @from AND ChangedAt < @to");

        if (filter.EventType is { } eventType)
        {
            where.Append("\n                   AND EventType = @eventType");
            command.Parameters.Add("@eventType", SqlDbType.NVarChar, EntityTypeSize).Value = eventType;
        }

        if (filter.ChangedByUserId is { } changedBy)
        {
            where.Append("\n                   AND ChangedByUserId = @changedBy");
            command.Parameters.Add("@changedBy", SqlDbType.Int).Value = changedBy;
        }

        var (windowFrom, windowTo) = AuditPaging.Window(filter.Sort, filter.From, filter.To, after);
        foreach (var (name, value) in new[] { ("@from", windowFrom), ("@to", windowTo) })
        {
            var moment = command.Parameters.Add(name, SqlDbType.DateTime2);
            moment.Scale = 3;
            moment.Value = value;
        }

        return where;
    }

    /// <inheritdoc />
    public async Task<int> CountSecurityEventsAsync(SecurityEventFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE {SecurityEventWhere(command, filter)};";

        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <summary>The shared condition of the list and count of approval events.</summary>
    private static StringBuilder WorkflowEventWhere(SqlCommand command, WorkflowEventFilter filter, AuditPosition? after = null)
    {
        var where = new StringBuilder("At >= @from AND At < @to");

        if (filter.Action is { Length: > 0 } action)
        {
            // The action is stored as a number (byte); an unknown name — an empty result, not an error.
            where.Append("\n                   AND Action = @action");
            command.Parameters.Add("@action", SqlDbType.TinyInt).Value =
                Enum.TryParse<Ecr.Domain.Entities.Workflow.ApprovalAction>(action, ignoreCase: true, out var parsed)
                && Enum.IsDefined(parsed)
                    ? (byte)parsed
                    : (byte)0;
        }

        if (filter.ChangedByUserId is { } changedBy)
        {
            where.Append("\n                   AND ByUserId = @changedBy");
            command.Parameters.Add("@changedBy", SqlDbType.Int).Value = changedBy;
        }

        if (filter.DocumentId is { } documentId)
        {
            where.Append("\n                   AND DocumentId = @documentId");
            command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;
        }

        var (windowFrom, windowTo) = AuditPaging.Window(filter.Sort, filter.From, filter.To, after);
        foreach (var (name, value) in new[] { ("@from", windowFrom), ("@to", windowTo) })
        {
            var moment = command.Parameters.Add(name, SqlDbType.DateTime2);
            moment.Scale = 3;
            moment.Value = value;
        }

        return where;
    }

    /// <inheritdoc />
    public async Task<int> CountWorkflowEventsAsync(WorkflowEventFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM wf.ApprovalEvent WHERE {WorkflowEventWhere(command, filter)};";

        return (int)(await command.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    }

    /// <inheritdoc />
    public async Task<PagedResult<SecurityEventView>> ReadSecurityEventsAsync(
        SecurityEventFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ The window FIRST (eliminates partitions), narrowings — only when there is a value
        // and with a named typed parameter; the author name is in the outer query
        // after selecting the page (R-18), as in `ReadStructureJournalAsync`.
        var after = AuditCursor.Decode(page.Cursor, filter.Sort);
        var where = SecurityEventWhere(command, filter, after);

        AuditPaging.AppendKeyset(
            where, filter.Sort, after, command,
            "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");
        var order = AuditPaging.Order(filter.Sort, "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");
        var outerOrder = AuditPaging.OuterOrder(filter.Sort, "s", "ChangedAt", "Id", "ChangedByUserId", "ChangedByUserId");

        command.CommandText = $"""
            SELECT s.Id, s.ChangedAt, s.EventType, s.TargetUserId, s.TargetRoleId,
                   s.DetailsJson, s.ChangedByUserId, s.CorrelationId, u.DisplayName
              FROM (
                    {AuditPaging.TopPage("Id, ChangedAt, EventType, TargetUserId, TargetRoleId, DetailsJson, ChangedByUserId, CorrelationId", "aud.SecurityEvent", where.ToString(), order)}
                   ) AS s
              LEFT JOIN sec.[User] AS u ON u.Id = s.ChangedByUserId
             ORDER BY {outerOrder}{AuditPaging.Hint(outerOrder)};
            """;

        command.Parameters.Add("@take", SqlDbType.Int).Value = page.Limit + 1;

        var rows = new List<(long Id, SecurityEventView View)>();
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt64(0),
                    new SecurityEventView(
                        DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc),
                        reader.GetString(2),
                        reader.IsDBNull(3) ? null : reader.GetInt32(3),
                        reader.IsDBNull(4) ? null : reader.GetInt32(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.GetInt32(6),
                        StringOrNull(reader, 8),
                        reader.IsDBNull(7) ? null : reader.GetString(7))));
            }
        }

        var hasMore = rows.Count > page.Limit;
        var last = hasMore ? rows[page.Limit - 1] : default;

        // ✎ debt-1110: the site time zone for the time column (`SecurityEventView.SiteTimeZoneId`).
        var siteZone = rows.Count == 0 ? null : SiteTimeZone(await ProjectZonesAsync(connection, ct).ConfigureAwait(false));

        return new PagedResult<SecurityEventView>(
            rows.Take(page.Limit).Select(r => r.View with { SiteTimeZoneId = siteZone }).ToList(),
            hasMore
                ? AuditCursor.Encode(filter.Sort, last.View.ChangedAt, last.Id, last.View.ChangedByUserId, last.View.ChangedByDisplayName)
                : null,
            TotalCount: null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ReadSecurityEventTypesAsync(DateTime from, DateTime to, CancellationToken ct)
        => DistinctInWindowAsync("EventType", "aud.SecurityEvent", from, to, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> ReadStructureEntityTypesAsync(DateTime from, DateTime to, CancellationToken ct)
        => DistinctInWindowAsync("EntityType", "aud.StructureChange", from, to, ct);

    /// <summary>
    /// Distinct values of a log column in the <c>ChangedAt</c> window (✎ P-1124-4). <paramref name="column"/> and
    /// <paramref name="table"/> are only constants of this class, not from the request.
    /// </summary>
    private async Task<IReadOnlyList<string>> DistinctInWindowAsync(
        string column, string table, DateTime from, DateTime to, CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ The window FIRST — only the window's partitions are read, as in the list.
        command.CommandText = $"""
            SELECT DISTINCT {column}
              FROM {table}
             WHERE ChangedAt >= @from AND ChangedAt < @to
             ORDER BY {column};
            """;
        foreach (var (name, value) in new[] { ("@from", from), ("@to", to) })
        {
            var moment = command.Parameters.Add(name, SqlDbType.DateTime2);
            moment.Scale = 3;
            moment.Value = value;
        }

        var types = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            types.Add(reader.GetString(0));
        }

        return types;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditAuthorView>> ReadAuditAuthorsAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⛔ Number, name and login (SID and e-mail are not read at all, R-A2, D-86); the login goes into the response ONLY on a name
        // collision (`WithLoginsOnCollision`, AC-7).
        command.CommandText = "SELECT Id, DisplayName, UserName FROM sec.[User] ORDER BY DisplayName, Id;";

        var rows = new List<(int Id, string? Name, string Login)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = StringOrNull(reader, 1);
            rows.Add((reader.GetInt32(0), string.IsNullOrWhiteSpace(name) ? null : name, reader.GetString(2)));
        }

        return WithLoginsOnCollision(rows);
    }

    /// <summary>
    /// ✎ AC-7: the login — only for authors whose non-empty name EXACTLY (ordinally, as the client compares) matches the name
    /// of another author in the list; for the rest — <c>null</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Coordinator's decision 26.11 (security review P-1124-4): the login is needed only to tell identical names apart in
    /// "By user"; logins of people with a unique name are not disclosed by the same right. The match is ordinal, as in the client's
    /// <c>disambiguateNames</c>: "Ivan" and "ivan" are distinguished by the name itself, so the login is not needed.
    /// </remarks>
    /// <param name="rows">All users: number, name (empty — <c>null</c>), login.</param>
    internal static IReadOnlyList<AuditAuthorView> WithLoginsOnCollision(IReadOnlyList<(int Id, string? Name, string Login)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);

        var duplicated = rows
            .Where(r => r.Name is not null)
            .GroupBy(r => r.Name!, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        return [.. rows.Select(r => new AuditAuthorView(
            r.Id, r.Name, r.Name is not null && duplicated.Contains(r.Name) ? r.Login : null, AuditAuthorView.KeyOf(r.Login)))];
    }

    /// <summary>
    /// Site time zone for security events (✎ debt-1110): an event does not belong to a project, so this is the zone shared by all
    /// projects of the installation. Different zones or no project at all — <c>null</c> (the client keeps the reader's zone).
    /// ✎ p3-1110: drafts (<see cref="Ecr.Domain.Enums.ProjectStatus.Draft"/>) are not counted — on a live installation
    /// a draft in another zone gave <c>null</c>, and the log fell back to the browser zone.
    /// </summary>
    /// <param name="projects">Distinct "zone, state" pairs of projects.</param>
    public static string? SiteTimeZone(IEnumerable<(string Zone, Ecr.Domain.Enums.ProjectStatus Status)> projects)
        => Ecr.Application.Security.RoleValidityCalendar.SiteZoneOf(projects); // P-1201-LIMITS: one rule with the role dates

    /// <summary>Distinct "zone, state" pairs of projects — the <see cref="SiteTimeZone"/> rule itself discards drafts.</summary>
    private static async Task<IReadOnlyCollection<(string Zone, Ecr.Domain.Enums.ProjectStatus Status)>> ProjectZonesAsync(
        SqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT DISTINCT TimeZoneId, Status FROM doc.Project;";

        var zones = new List<(string, Ecr.Domain.Enums.ProjectStatus)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            zones.Add((reader.GetString(0), (Ecr.Domain.Enums.ProjectStatus)reader.GetByte(1)));
        }

        return zones;
    }

    /// <summary>The last change of each address exactly by its <c>ColumnDefId</c> (B49: lineage — <see cref="ReadLastChangesAsync"/>).</summary>
    private async Task<IReadOnlyDictionary<(long TableRowId, int ColumnDefId), LastCellChange>> ReadLastChangesExactAsync(
        long documentId,
        IReadOnlyCollection<(long TableRowId, int ColumnDefId)> cells,
        DateTime since,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);

        var result = new Dictionary<(long TableRowId, int ColumnDefId), LastCellChange>();

        // ⚠ Duplicates are removed HERE, rather than relying on the result dictionary:
        // a repeated address in `VALUES` is an extra probe in `CROSS APPLY`, i.e.
        // database work, not just an extra row in the response.
        var distinct = cells.Distinct().ToList();
        if (distinct.Count == 0)
        {
            return result;
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⛔ Addresses go as NAMED TYPED parameters, not by concatenating
        // numbers into the text: the rule "no value in the query text" has no
        // exceptions (the same comment as in `ReadCellChangesAsync` above), and
        // an untyped parameter would give a separate plan per batch length
        // on top of what the number of `VALUES` rows already gives (`WR-01`).
        for (var i = 0; i < distinct.Count; i++)
        {
            var index = i.ToString(CultureInfo.InvariantCulture);
            command.Parameters.Add($"@r{index}", SqlDbType.BigInt).Value = distinct[i].TableRowId;
            command.Parameters.Add($"@c{index}", SqlDbType.Int).Value = distinct[i].ColumnDefId;
        }

        command.CommandText = LastChangesSql(distinct.Count);

        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;

        // ⚠ `datetime2(3)` is exactly the column width from the schema (`11-audit-tables.sql:44`).
        // A parameter of another precision would make the DBMS convert the COLUMN, not the
        // value, and the predicate would stop being SARGable — i.e. the window for
        // which everything here is written would stop eliminating partitions.
        var sinceParameter = command.Parameters.Add("@since", SqlDbType.DateTime2);
        sinceParameter.Scale = 3;
        sinceParameter.Value = since;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[(reader.GetInt64(0), reader.GetInt32(1))] = new LastCellChange(
                DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),

                // The author is the UserId, not the SID: a local user has no SID
                // at all (R-A2, D-86).
                reader.GetInt32(3),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.GetString(4));
        }

        return result;
    }

    /// <summary>
    /// The text of the "last change of each of <paramref name="cellCount"/> cells" query.
    /// </summary>
    /// <param name="cellCount">How many addresses go into <c>VALUES</c>; the parameters are <c>@rN</c>/<c>@cN</c>.</param>
    /// <remarks>
    /// ⛔ Extracted into a separate factory NOT for readability but so that the measurement of
    /// partition elimination measures the PRODUCTION text, not its copy in a test
    /// (<c>AuditLastChangePartitionScanTests</c>). A copy would silently diverge from
    /// the original — and the measurement would stay green, proving a property of
    /// a query that no longer exists. The same technique as <c>RowStore.RowsQuery</c>
    /// for the <c>WR-05</c> guard.
    ///
    /// ⛔ `CROSS APPLY` with `TOP (1)` for EACH address, not a single `GROUP BY` over
    /// the whole document: <c>IX_CellChange_Cell (DocumentId, TableRowId,
    /// ColumnDefId, ChangedAt DESC)</c> gives the last change of a cell as the FIRST
    /// row of the probe — without sorting and without reading its entire history.
    ///
    /// ⛔ <c>a.ChangedAt &gt;= @since</c> sits inside the <c>APPLY</c>, and it is what
    /// eliminates partitions. The index is aligned to <c>ps_AuditByMonth</c>, so
    /// without this predicate the probe goes into EVERY partition — the cell address
    /// does not narrow the partition.
    ///
    /// ⚠ <c>LEFT JOIN sec.[User]</c>, not <c>INNER</c>: a deleted (or not yet
    /// created) author has no right to hide the very fact of a change — the log is append-only,
    /// while the users table lives its own life. The name then arrives as <c>null</c>, and
    /// calling it an empty string would mean saying "nobody changed it".
    ///
    /// ⚠ <c>u.DisplayName</c>, not <c>u.UserName</c>: the conflict dialog shows
    /// the person's NAME, while showing the login and SID is forbidden (R-A2, D-86).
    /// </remarks>
    public static string LastChangesSql(int cellCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cellCount);

        var tuples = Enumerable
            .Range(0, cellCount)
            .Select(i => $"(@r{i.ToString(CultureInfo.InvariantCulture)}, @c{i.ToString(CultureInfo.InvariantCulture)})");

        return $"""
            SELECT c.TableRowId, c.ColumnDefId, l.ChangedAt, l.ChangedByUserId, l.Origin, u.DisplayName
              FROM (VALUES {string.Join(", ", tuples)}) AS c(TableRowId, ColumnDefId)
             CROSS APPLY (
                   SELECT TOP (1) a.ChangedAt, a.ChangedByUserId, a.Origin
                     FROM aud.CellChange AS a
                    WHERE a.DocumentId = @documentId
                      AND a.TableRowId = c.TableRowId
                      AND a.ColumnDefId = c.ColumnDefId
                      AND a.ChangedAt >= @since
                    ORDER BY a.ChangedAt DESC
                   ) AS l
              LEFT JOIN sec.[User] AS u ON u.Id = l.ChangedByUserId;
            """;
    }

    /// <summary>Cells whose last change is outside the window exactly by the log's <c>ColumnDefId</c> (B49: lineage — <see cref="ReadOutOfWindowCellsAsync"/>).</summary>
    private async Task<IReadOnlyCollection<(long TableRowId, int ColumnDefId)>> ReadOutOfWindowCellsExactAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText = OutOfWindowCellsSql;
        command.Parameters.Add("@documentId", SqlDbType.BigInt).Value = documentId;
        command.Parameters.Add("@periodKey", SqlDbType.Int).Value = periodKey;

        var result = new List<(long TableRowId, int ColumnDefId)>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add((reader.GetInt64(0), reader.GetInt32(1)));
        }

        return result;
    }

    /// <summary>The query text of <see cref="ReadOutOfWindowCellsAsync"/>.</summary>
    /// <remarks>
    /// ⚠ Candidates are only rows with <c>IsOutOfWindow = 1</c>: they are carried by the
    /// filtered index <c>IX_CellChange_OutOfWindow</c> (key
    /// <c>DocumentId, PeriodKey, TableRowId, ColumnDefId</c>, while <c>ChangedAt</c>
    /// and <c>Id</c> are added by the clustered key itself), so the ordinary document edits,
    /// of which there are thousands, are not read by the outer part at all. The predicate is the literal
    /// <c>1</c>, not a parameter: otherwise the optimizer has no right to take the
    /// filtered index.
    ///
    /// ⚠ <c>NOT EXISTS</c> — "there is no later change of the same cell"; the probe
    /// is on <c>IX_CellChange_Cell (DocumentId, TableRowId, ColumnDefId,
    /// ChangedAt DESC)</c>. Identical <c>ChangedAt</c> values (datetime2(3), a batch)
    /// are told apart by <c>Id</c>, so exactly one row remains per cell —
    /// without <c>DISTINCT</c>.
    ///
    /// ⛔ L6-12: the lower bound <c>@since</c> is the earlier of two: the period start or
    /// the computed opening (<c>ComputedOpenAt</c>, the offset may be negative),
    /// minus a day for the site time zone. <c>EditRules</c> does not allow editing a period before opening
    /// (<c>Scheduled</c> → <c>PeriodNotOpenYet</c>), so
    /// there are no earlier edits outside the window. Until then the query on EVERY slice GET read
    /// all monthly partitions of <c>aud.CellChange</c>; now — from <c>@since</c>.
    /// The period is absent from the calendar or the bounds are not computed — there is no bound (as before).
    /// <c>later.ChangedAt &gt;= o.ChangedAt</c> in <c>NOT EXISTS</c> is logically
    /// redundant — it gives the optimizer the same partition elimination.
    /// </remarks>
    public const string OutOfWindowCellsSql = """
        DECLARE @open datetime2(3) =
            (SELECT CASE WHEN p.ComputedOpenAt < CAST(p.PeriodStart AS datetime2(3))
                         THEN p.ComputedOpenAt ELSE CAST(p.PeriodStart AS datetime2(3)) END
               FROM doc.Period AS p
               JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
              WHERE d.Id = @documentId AND p.PeriodKey = @periodKey);
        DECLARE @since datetime2(3) =
            CASE WHEN @open > '2000-01-01' THEN DATEADD(DAY, -1, @open) ELSE '0001-01-01' END;

        SELECT o.TableRowId, o.ColumnDefId
          FROM aud.CellChange AS o
         WHERE o.DocumentId = @documentId
           AND o.PeriodKey = @periodKey
           AND o.IsOutOfWindow = 1
           AND o.ChangedAt >= @since
           AND NOT EXISTS (
                 SELECT 1
                   FROM aud.CellChange AS later
                  WHERE later.DocumentId = o.DocumentId
                    AND later.TableRowId = o.TableRowId
                    AND later.ColumnDefId = o.ColumnDefId
                    AND later.ChangedAt >= o.ChangedAt
                    AND (later.ChangedAt > o.ChangedAt
                         OR (later.ChangedAt = o.ChangedAt AND later.Id > o.Id)));
        """;

    private static string? StringOrNull(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    /// <summary>Localized text from a JSON column; empty or missing — <c>null</c>.</summary>
    private static Ecr.Domain.ValueObjects.LocalizedText? LocalizedOrNull(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var text = Ecr.Domain.ValueObjects.LocalizedText.FromJson(reader.GetString(ordinal));

        return text.Values.Count == 0 ? null : text;
    }

    /// <summary>Date format for messages; not for queries.</summary>
    internal static string Format(DateTime moment)
        => moment.ToString("O", CultureInfo.InvariantCulture);
}
