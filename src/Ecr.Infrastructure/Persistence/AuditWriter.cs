using System.Data;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Audit writing to the <c>aud</c> schema.
/// </summary>
/// <remarks>
/// ⚠ Batched **deliberately**: a separate <c>INSERT</c> per cell does not
/// fit into the range-save budget (300 ms per 100 cells). One
/// multi-row <c>INSERT</c> for the whole batch is one trip to the server
/// instead of a hundred.
///
/// The audit is written in **the same transaction** as the data: a log that can
/// diverge from what it describes is not evidence.
///
/// ⚠ The file is absent from the `05-skeleton.md` §1 tree (`Q-050`); the <c>aud.*</c> tables
/// are created by `11-audit-tables.sql` (`Q-049`).
/// </remarks>
public sealed class AuditWriter(
    EcrDbContext db, StaleCountsEpoch? staleEpoch = null, Jobs.ReaderMonthMarks? readerMonths = null) : IAuditWriter
{
    /// <summary>The scale of all <c>ChangedAt</c> columns — <c>datetime2(3)</c>.</summary>
    /// <remarks>
    /// ⛔ <c>WR-01</c>. <c>AddWithValue</c> with <c>DateTime</c> gives
    /// <c>SqlDbType.DateTime</c> — the OLD type with 1/300-second resolution,
    /// while the <c>aud.*</c> columns are declared <c>datetime2(3)</c>
    /// (<c>11-audit-tables.sql:44</c>). So the change moment went to the server
    /// rounded to ~3.3 ms and was converted to <c>datetime2</c> only there. For a
    /// table partitioned BY THIS COLUMN, this is also an extra implicit conversion in
    /// every query.
    /// </remarks>
    private const byte TimestampScale = 3;

    /// <summary>Lengths of the <c>aud.*</c> string columns (<c>11-audit-tables.sql</c>).</summary>
    /// <remarks>
    /// ⛔ <c>WR-01</c>, the main cause of the plan row on the audit side.
    /// <c>AddWithValue</c> for <c>string</c> declares the parameter with a length equal to
    /// THE VALUE ITSELF: <c>@k0 nvarchar(4)</c> for <c>"R123"</c> and
    /// <c>@k0 nvarchar(5)</c> for <c>"R1234"</c>. On a batch of 150 rows this is
    /// the product of the lengths of three columns — i.e. a practically unique signature for
    /// each <c>PATCH</c>, and a separate plan for each.
    ///
    /// ⚠ The numbers are from the script that creates the tables, not from memory: <c>aud.*</c>
    /// have no domain entities and the EF migration does not create them
    /// (<c>Q-049</c>), so "look in the EF configuration" is impossible here
    /// in principle.
    /// </remarks>
    private const int RowKeyLength = 100;

    /// <summary><c>aud.CellChange.Origin</c> — <c>nvarchar(32)</c>.</summary>
    private const int OriginLength = 32;

    /// <summary><c>CorrelationId</c> in all <c>aud.*</c> tables is <c>nvarchar(64)</c>.</summary>
    private const int CorrelationIdLength = 64;

    /// <summary>✎ D-461: the length of <c>aud.CellChange.Reason</c> — the reason for a manual value in place of a formula.</summary>
    private const int ReasonLength = Domain.Entities.Documents.CellFormulaOverride.MaxReasonLength;

    /// <summary><c>EntityType</c>/<c>EventType</c> — <c>nvarchar(64)</c>.</summary>
    private const int EntityTypeLength = 64;

    /// <summary><c>Operation</c> — <c>nvarchar(32)</c>.</summary>
    private const int OperationLength = 32;

    /// <summary>
    /// String values without their own ceiling — <c>nvarchar(max)</c> in the parameter.
    /// </summary>
    /// <remarks>
    /// ⛔ These are <c>OldValue</c>/<c>NewValue</c> (the columns are
    /// <c>nvarchar(1000)</c>), <c>ChangeReason</c>, <c>*Json</c>. The column
    /// ceiling must NOT be set in the parameter here: a <c>SqlParameter</c> with
    /// a given <c>Size</c> truncates a longer value on the client, and the audit log
    /// would silently store a stub instead of what was actually written. This is
    /// literally <c>DAT-03</c> (<c>NormalizedCellStore</c>, the comment on
    /// <c>AddNullable(string)</c>), and the cost of the mistake in the log is higher: a cell
    /// can be re-read, but a false audit row cannot be refuted by anything.
    ///
    /// ⚠ For <c>WR-01</c> this is enough: <c>-1</c> is a CONSTANT signature
    /// (<c>nvarchar(max)</c>) for any value, and constancy is exactly what the plan
    /// needs.
    /// </remarks>
    private const int UnboundedLength = -1;

    /// <summary>The name of the cell log table type.</summary>
    private const string CellChangeTvpTypeName = "aud.CellChangeTvp";

    /// <summary>
    /// The shape of <c>aud.CellChangeTvp</c> — column for column with the script
    /// <c>15-cell-tvp.sql</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>WR-02</c>/<c>WR-08</c>. The types match the <c>aud.CellChange</c>
    /// columns (<c>11-audit-tables.sql</c>) exactly — otherwise
    /// SQL Server would add an implicit conversion on EVERY log row, and for
    /// <c>ChangedAt</c> it is also the partitioning column.
    ///
    /// ⛔ Two exceptions: <c>OldValue</c>/<c>NewValue</c> are declared
    /// <c>nvarchar(max)</c>, although the columns are <c>nvarchar(1000)</c>. The reason is the
    /// same that led to <see cref="UnboundedLength"/>: a descriptor with a declared
    /// length TRUNCATES a longer value on the client (<c>SqlMetaData.Adjust</c>),
    /// and the log would silently store a stub instead of what was actually written.
    /// The column stays <c>nvarchar(1000)</c> — an overlong value fails the batch
    /// on the server (2628), i.e. loudly.
    ///
    /// ⚠ <c>RowKey</c>/<c>Origin</c>/<c>CorrelationId</c>, on the contrary, are declared
    /// EXACTLY: their bound is guarded by <see cref="EnsureFits"/> before the
    /// value reaches <see cref="SqlDataRecord"/>.
    /// </remarks>
    private static readonly SqlMetaData[] CellChangeTvpShape =
    [
        new("ChangedAt", SqlDbType.DateTime2, 0, TimestampScale),
        new("PeriodKey", SqlDbType.Int),
        new("DocumentId", SqlDbType.BigInt),
        new("TableRowId", SqlDbType.BigInt),
        new("RowKey", SqlDbType.NVarChar, RowKeyLength),
        new("ColumnDefId", SqlDbType.Int),
        new("OldValue", SqlDbType.NVarChar, SqlMetaData.Max),
        new("NewValue", SqlDbType.NVarChar, SqlMetaData.Max),
        new("ChangedByUserId", SqlDbType.Int),
        new("Origin", SqlDbType.NVarChar, OriginLength),
        new("IsLateEdit", SqlDbType.Bit),
        new("CorrelationId", SqlDbType.NVarChar, CorrelationIdLength),
        new("IsOutOfWindow", SqlDbType.Bit),
        new("IsOverwrite", SqlDbType.Bit),
        new("Reason", SqlDbType.NVarChar, ReasonLength),
    ];

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ <c>WR-02</c> (and that part of <c>WR-08</c> which says "write via TVP in
    /// the same transaction"). It was: a chunk of 150 rows, 12 parameters per row,
    /// i.e. inserting 500×60 = 30,000 cells produced <b>200 sequential</b>
    /// <c>INSERT</c>s — and every chunk size compiled its own plan, because the
    /// <c>VALUES</c> list is part of the query TEXT. Now: one command, one
    /// parameter, one plan for any batch size.
    ///
    /// ⚠ The transaction did not change one bit: the command, as before, takes
    /// the context's current transaction (<see cref="CreateCommand"/>), so the log
    /// and the data are committed together. This is not an optimization "along the way" but a condition of
    /// <c>WR-08</c>.
    ///
    /// ⚠ <c>OPTIMIZE_FOR_SEQUENTIAL_KEY</c> on <c>PK_CellChange</c> —
    /// DELIBERATELY not here: this is the second half of <c>WR-08</c>, a separate schema change,
    /// and it is measured after <c>DAT-02</c>, when the recalculation audit volume
    /// drops by itself.
    /// </remarks>
    public async Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            return;
        }

        // ⛔ The length check is BEFORE sending, not inside the sequence.
        // SqlClient enumerates rows already during transmission of the command: an exception
        // from there would catch it half-sent, and instead of a clear
        // ArgumentException the caller would get a broken connection.
        foreach (var change in changes)
        {
            EnsureFits(nameof(CellChangeRecord.RowKey), change.RowKey, RowKeyLength);
            EnsureFits(nameof(CellChangeRecord.Origin), change.Origin, OriginLength);
            EnsureFits(nameof(CellChangeRecord.CorrelationId), change.CorrelationId, CorrelationIdLength);
            EnsureFits(nameof(CellChangeRecord.Reason), change.Reason, ReasonLength);
        }

        // ⛔ PSS-05: chunks ≤ NormalizedCellStore.CellWriteChunkSize in the SAME context transaction
        // (CreateCommand takes it each time): the log is committed or rolled back together with the cells, but no single
        // INSERT statement holds thousands of locks, enough for escalation to the table.
        foreach (var chunk in changes.Chunk(NormalizedCellStore.CellWriteChunkSize))
        {
            await using var command = CreateCommand();

            var rows = command.Parameters.Add("@changes", SqlDbType.Structured);
            rows.TypeName = CellChangeTvpTypeName;
            rows.Value = ToRecords(chunk);
            command.Parameters.Add("@submitted", SqlDbType.TinyInt).Value = (byte)Domain.Enums.DocumentStatus.Submitted;

            // The person who approves is shown what the journal has after the submission (AuditReader.SubmittedSheet). A write
            // takes its moment before it waits for the lock of the sheet, and another server may have another clock, so a write
            // into a submitted month is never journaled before the submission it already sees.
            // The same for a run (JournalOrder): a changed input is never journaled before the start of a run that has not read it.
            var inputs = chunk.Any(c => !CellChangeOrigins.IsNotInput(c.Origin));
            var ofOne = chunk.Where(c => !CellChangeOrigins.IsNotInput(c.Origin))
                .Select(c => (c.DocumentId, c.Address.PeriodKey.Value / 100)).Distinct().Take(2).Count() == 1;
            var months = $"SELECT DocumentId, PeriodKey, ChangedAt FROM @changes WHERE Origin NOT IN ({CellChangeOrigins.NotInputOriginsSql})";
            var enter = !inputs ? string.Empty : ofOne ? JournalOrder.EnterOne(months) : JournalOrder.Enter(months);
            var inputAt = inputs
                ? $"CASE WHEN c.Origin IN ({CellChangeOrigins.NotInputOriginsSql}) THEN c.ChangedAt ELSE {JournalOrder.Moment("c.ChangedAt", "c.DocumentId", "c.PeriodKey", ofOne)} END"
                : "c.ChangedAt";

            // What a calculation writes counts for an approved month only from the approval on, so it is never journaled before one that has not seen it.
            // An edit of a person counts from the calculation of the month (ApprovedNumbersMoment): it takes no part and pays nothing.
            var calculated = chunk.Any(c => c.Origin == CellChangeOrigins.Recalculation);
            var enterCalculated = calculated
                ? ApprovalOrder.Enter($"SELECT DocumentId FROM @changes WHERE Origin = N'{CellChangeOrigins.Recalculation}'")
                : string.Empty;
            var at = calculated
                ? $"CASE WHEN c.Origin = N'{CellChangeOrigins.Recalculation}' THEN {ApprovalOrder.Moment("c.ChangedAt", "c.DocumentId")} ELSE {inputAt} END"
                : inputAt;
            command.CommandText = $"""
                SET NOCOUNT ON;
                {enter}
                {enterCalculated}
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                     OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit, CorrelationId, IsOutOfWindow, IsOverwrite, Reason)
                SELECT CASE WHEN m.At <= s.At THEN DATEADD(MILLISECOND, 1, s.At) ELSE m.At END,
                       c.PeriodKey, c.DocumentId, c.TableRowId, c.RowKey, c.ColumnDefId,
                       c.OldValue, c.NewValue, c.ChangedByUserId, c.Origin, c.IsLateEdit, c.CorrelationId, c.IsOutOfWindow, c.IsOverwrite,
                       c.Reason
                FROM @changes AS c
                CROSS APPLY (SELECT {at} AS At) AS m
                LEFT JOIN (SELECT a.DocumentId, a.PeriodKey, MAX(a.SubmittedAt) AS At
                             FROM (SELECT DISTINCT DocumentId, PeriodKey FROM @changes) AS d
                             JOIN wf.ApprovalState AS a ON a.DocumentId = d.DocumentId AND a.PeriodKey = d.PeriodKey
                            WHERE a.Status = @submitted
                            GROUP BY a.DocumentId, a.PeriodKey) AS s
                  ON s.DocumentId = c.DocumentId AND s.PeriodKey = c.PeriodKey;
                """;

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        // A cell edit changes "result staleness": the counter cache is reset AFTER the transaction commit
        // (outside a transaction — immediately), O(1), without database round trips.
        // ⛔ AN-108 / P2-01: only the periods of these edits — an edit in 202608 does not reset the 202609 counter.
        // ⛔ D-432: a batch with only `Origin = Recalculation` marks nothing — the StaleResultsQuery predicate ignores these rows,
        // so the map does not change because of them (previously each formula recalculation raised the epoch a second time).
        // ⛔ D-432: a cell edit does NOT raise the full epoch but marks the document "dirty": a narrow query heals the map.
        staleEpoch?.MarkDirty(
            db,
            changes
                // ✎ C-1: a value calculation error event does not change the value — it does not make the document "dirty".
                .Where(c => !CellChangeOrigins.IsNotInput(c.Origin))
                .Select(c => (c.Address.PeriodKey.Value, c.DocumentId)));

        // fx-common-column-freshness: a common column of a year is journalled under the first month only. The other months that read it
        // are told in the same transaction: a submission right after the edit must not see them as up to date.
        if (readerMonths is not null)
        {
            await readerMonths
                .OnInputsWrittenAsync(
                    changes.Where(c => !CellChangeOrigins.IsNotInput(c.Origin))
                        .Select(c => (c.DocumentId, c.Address.PeriodKey.Value, c.Address.ColumnDefId, c.Address.TableRowId)),
                    ct)
                .ConfigureAwait(false);
            await readerMonths
                .OnFormulasWrittenAsync(
                    changes.Where(c => c.Origin == CellChangeOrigins.Recalculation)
                        .Select(c => (c.DocumentId, c.Address.PeriodKey.Value, c.Address.ColumnDefId, c.Address.TableRowId)),
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Translates the log into table parameter rows.</summary>
    /// <param name="changes">Log records; never empty.</param>
    /// <returns>A lazy sequence of <c>aud.CellChangeTvp</c> rows.</returns>
    /// <remarks>
    /// ⚠ One <see cref="SqlDataRecord"/> for the whole sequence — the documented
    /// form: the provider reads a row completely before asking for the next one.
    ///
    /// ⛔ Every column is assigned on EVERY row, even an empty one. Otherwise the
    /// buffer would keep the value of the PREVIOUS record, and the log would contain a
    /// row asserting someone else's change — the costliest kind of falsehood, since the
    /// log cannot be refuted by anything.
    /// </remarks>
    private static IEnumerable<SqlDataRecord> ToRecords(IReadOnlyList<CellChangeRecord> changes)
    {
        var row = new SqlDataRecord(CellChangeTvpShape);

        foreach (var c in changes)
        {
            row.SetDateTime(0, c.ChangedAt);
            row.SetInt32(1, c.Address.PeriodKey.Value);
            row.SetInt64(2, c.DocumentId);
            row.SetInt64(3, c.Address.TableRowId);
            SetText(row, 4, c.RowKey);
            row.SetInt32(5, c.Address.ColumnDefId);
            SetText(row, 6, c.OldValue);
            SetText(row, 7, c.NewValue);
            row.SetInt32(8, c.ChangedByUserId);
            SetText(row, 9, c.Origin);
            row.SetBoolean(10, c.IsLateEdit);
            SetText(row, 11, c.CorrelationId);
            row.SetBoolean(12, c.IsOutOfWindow);
            row.SetBoolean(13, c.IsOverwrite);
            SetText(row, 14, c.Reason);

            yield return row;
        }
    }

    /// <summary>A string field of the table parameter or <c>NULL</c>.</summary>
    /// <param name="row">The table parameter row.</param>
    /// <param name="ordinal">The column number.</param>
    /// <param name="value">The value or <c>null</c>.</param>
    private static void SetText(SqlDataRecord row, int ordinal, string? value)
    {
        if (value is null)
        {
            row.SetDBNull(ordinal);
        }
        else
        {
            row.SetString(ordinal, value);
        }
    }

    /// <summary>Throws if the value is longer than the column.</summary>
    /// <param name="name">The field name — for the failure text.</param>
    /// <param name="value">The value.</param>
    /// <param name="max">The column length.</param>
    /// <exception cref="ArgumentException">The value is longer than the column.</exception>
    /// <remarks>
    /// ⛔ The same check that stood in <see cref="AddText"/>, and the reason is the
    /// same — only the truncation mechanism changed from <c>SqlParameter.Size</c> to
    /// <see cref="SqlMetaData"/>. A 101-character <c>RowKey</c> would land in the log
    /// as a 100-character stub, and the audit row would point to a cell that does not exist.
    ///
    /// ⚠ Today no caller reaches the bound (<c>RowKey</c> is taken from
    /// <c>doc.TableRow.RowKey</c>, also <c>nvarchar(100)</c>; <c>Origin</c> — from a
    /// closed list). The check guards TOMORROW's caller, who
    /// will not know about this correspondence.
    /// </remarks>
    private static void EnsureFits(string name, string? value, int max)
    {
        if (value is not null && value.Length > max)
        {
            throw new ArgumentException(
                $"Value {name} is longer than the column: {value.Length} characters vs {max}.",
                nameof(value));
        }
    }

    /// <inheritdoc />
    public async Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(change);

        await using var command = CreateCommand();
        command.CommandText = """
            INSERT INTO aud.StructureChange
                (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation,
                 OldJson, NewJson, ChangeReason, ChangedByUserId, CorrelationId)
            VALUES (@t, @v, @et, @ei, @cc, @op, @oj, @nj, @cr, @u, @x);
            """;
        AddTimestamp(command, "@t", change.ChangedAt);
        AddInt32(command, "@v", change.TemplateVersionId);
        AddText(command, "@et", change.EntityType, EntityTypeLength);
        AddInt32(command, "@ei", change.EntityId);
        command.Parameters.Add("@cc", SqlDbType.TinyInt).Value = (byte)change.ChangeClass;
        AddText(command, "@op", change.Operation, OperationLength);
        AddText(command, "@oj", change.OldJson, UnboundedLength);
        AddText(command, "@nj", change.NewJson, UnboundedLength);
        AddText(command, "@cr", change.ChangeReason, UnboundedLength);
        AddInt32(command, "@u", change.ChangedByUserId);
        AddText(command, "@x", change.CorrelationId, CorrelationIdLength);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Structure change rows per one <c>INSERT</c>: 11 parameters per row, the SQL Server limit is 2100.</summary>
    private const int MaxStructureChangesPerBatch = 150;

    /// <inheritdoc />
    public async Task WriteStructureChangesAsync(IReadOnlyList<StructureChangeRecord> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);

        for (var offset = 0; offset < changes.Count; offset += MaxStructureChangesPerBatch)
        {
            var count = Math.Min(MaxStructureChangesPerBatch, changes.Count - offset);
            await using var command = CreateCommand();
            var values = new string[count];
            for (var i = 0; i < count; i++)
            {
                var change = changes[offset + i];
                ArgumentNullException.ThrowIfNull(change);
                AddTimestamp(command, $"@t{i}", change.ChangedAt);
                AddInt32(command, $"@v{i}", change.TemplateVersionId);
                AddText(command, $"@et{i}", change.EntityType, EntityTypeLength);
                AddInt32(command, $"@ei{i}", change.EntityId);
                command.Parameters.Add($"@cc{i}", SqlDbType.TinyInt).Value = (byte)change.ChangeClass;
                AddText(command, $"@op{i}", change.Operation, OperationLength);
                AddText(command, $"@oj{i}", change.OldJson, UnboundedLength);
                AddText(command, $"@nj{i}", change.NewJson, UnboundedLength);
                AddText(command, $"@cr{i}", change.ChangeReason, UnboundedLength);
                AddInt32(command, $"@u{i}", change.ChangedByUserId);
                AddText(command, $"@x{i}", change.CorrelationId, CorrelationIdLength);
                values[i] = $"(@t{i}, @v{i}, @et{i}, @ei{i}, @cc{i}, @op{i}, @oj{i}, @nj{i}, @cr{i}, @u{i}, @x{i})";
            }

            command.CommandText = $"""
                INSERT INTO aud.StructureChange
                    (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation,
                     OldJson, NewJson, ChangeReason, ChangedByUserId, CorrelationId)
                VALUES {string.Join(",\n", values)};
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);

        await using var command = CreateCommand();
        FillSecurityEvent(command, evt);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ C4. Without an open transaction — the same path as
    /// <see cref="WriteSecurityEventAsync"/>: an <c>INSERT</c> on the context
    /// connection autocommits, i.e. is already independent. With an open one — a SEPARATE
    /// connection with the same connection string: a command on the context
    /// connection must take its transaction (SqlClient refuses otherwise), and
    /// a rollback would take the attempt event with it.
    ///
    /// ⚠ A separate connection is a separate DBMS session: it does not see the uncommitted
    /// surrounding transaction and does not wait for it, because it only inserts into
    /// <c>aud.SecurityEvent</c>, where the keys of the two inserts do not intersect.
    /// </remarks>
    public async Task WriteIndependentSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);

        if (db.Database.CurrentTransaction is null)
        {
            await WriteSecurityEventAsync(evt, ct).ConfigureAwait(false);
            return;
        }

        var connectionString = db.Database.GetConnectionString()
            ?? throw new InvalidOperationException(
                "An independent audit write needs a connection string: the context was built without one.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        FillSecurityEvent(command, evt);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The text and parameters of a single security event <c>INSERT</c>.</summary>
    private static void FillSecurityEvent(SqlCommand command, SecurityEventRecord evt)
    {
        command.CommandText = """
            INSERT INTO aud.SecurityEvent
                (ChangedAt, EventType, TargetUserId, TargetRoleId, DetailsJson, ChangedByUserId, CorrelationId)
            VALUES (@t, @e, @tu, @tr, @d, @u, @x);
            """;
        AddTimestamp(command, "@t", evt.ChangedAt);
        AddText(command, "@e", evt.EventType, EntityTypeLength);
        AddNullableInt32(command, "@tu", evt.TargetUserId);
        AddNullableInt32(command, "@tr", evt.TargetRoleId);
        AddText(command, "@d", evt.DetailsJson, UnboundedLength);
        AddInt32(command, "@u", evt.ChangedByUserId);
        AddText(command, "@x", evt.CorrelationId, CorrelationIdLength);
    }

    /// <summary>
    /// The maximum number of rows per one security event <c>INSERT</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Unlike <see cref="WriteCellChangesAsync"/>, there is no TVP here
    /// (<c>aud.SecurityEventTvp</c>): that would require a new type in the schema, and
    /// batched writing for this task is a call shape, not a new schema
    /// entity. Instead of a table parameter — one multi-row <c>INSERT</c>
    /// with a query text that grows with the batch size (the signature is NOT constant, unlike
    /// the TVP path) — acceptable, because unlike cells (hundreds per
    /// range save) security events per one registry import are a handful
    /// to dozens, not hundreds. The SQL Server limit on command parameters is 2100; at
    /// 7 parameters per row that is ~300 rows, so the bound is taken with a margin and the batch
    /// is split into several sequential commands if there are more rows.
    /// </remarks>
    private const int MaxSecurityEventsPerBatch = 250;

    /// <inheritdoc />
    public async Task WriteSecurityEventsAsync(IReadOnlyList<SecurityEventRecord> events, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(events);
        if (events.Count == 0)
        {
            return;
        }

        for (var offset = 0; offset < events.Count; offset += MaxSecurityEventsPerBatch)
        {
            var count = Math.Min(MaxSecurityEventsPerBatch, events.Count - offset);
            await WriteSecurityEventsChunkAsync(events, offset, count, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One trip to the server for up to <see cref="MaxSecurityEventsPerBatch"/> events.</summary>
    private async Task WriteSecurityEventsChunkAsync(
        IReadOnlyList<SecurityEventRecord> events, int offset, int count, CancellationToken ct)
    {
        await using var command = CreateCommand();
        var values = new string[count];

        for (var i = 0; i < count; i++)
        {
            var evt = events[offset + i];
            var t = $"@t{i}";
            var e = $"@e{i}";
            var tu = $"@tu{i}";
            var tr = $"@tr{i}";
            var d = $"@d{i}";
            var u = $"@u{i}";
            var x = $"@x{i}";

            AddTimestamp(command, t, evt.ChangedAt);
            AddText(command, e, evt.EventType, EntityTypeLength);
            AddNullableInt32(command, tu, evt.TargetUserId);
            AddNullableInt32(command, tr, evt.TargetRoleId);
            AddText(command, d, evt.DetailsJson, UnboundedLength);
            AddInt32(command, u, evt.ChangedByUserId);
            AddText(command, x, evt.CorrelationId, CorrelationIdLength);

            values[i] = $"({t}, {e}, {tu}, {tr}, {d}, {u}, {x})";
        }

        command.CommandText = $"""
            INSERT INTO aud.SecurityEvent
                (ChangedAt, EventType, TargetUserId, TargetRoleId, DetailsJson, ChangedByUserId, CorrelationId)
            VALUES {string.Join(",\n", values)};
            """;

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evt);

        await using var command = CreateCommand();
        command.CommandText = """
            INSERT INTO aud.PublicationEvent
                (ChangedAt, EntityType, EntityId, ResultDiffJson, ChangeReason, ChangedByUserId)
            VALUES (@t, @et, @ei, @rd, @cr, @u);
            """;
        AddTimestamp(command, "@t", evt.ChangedAt);
        AddText(command, "@et", evt.EntityType, EntityTypeLength);
        AddInt32(command, "@ei", evt.EntityId);
        AddText(command, "@rd", evt.ResultDiffJson, UnboundedLength);
        AddText(command, "@cr", evt.ChangeReason, UnboundedLength);
        AddInt32(command, "@u", evt.ChangedByUserId);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>A command on the context connection, in the current transaction.</summary>
    private SqlCommand CreateCommand()
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            connection.Open();
        }

        var command = connection.CreateCommand();
        if (db.Database.CurrentTransaction is { } tx)
        {
            command.Transaction = (SqlTransaction)tx.GetDbTransaction();
        }

        return command;
    }

    /// <summary>A string parameter of a constant signature.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value; <c>null</c> → <c>DBNull</c>.</param>
    /// <param name="size">
    /// The column length or <see cref="UnboundedLength"/> for values without a ceiling.
    /// </param>
    /// <exception cref="ArgumentException">
    /// A value longer than the declared column.
    /// </exception>
    /// <remarks>
    /// ⛔ The length check here is MANDATORY, and without it replacing
    /// <c>AddWithValue</c> with a typed parameter would be not an optimization but a
    /// new defect: a <c>SqlParameter</c> with a given <c>Size</c> truncates a longer
    /// value ON THE CLIENT, i.e. a 101-character <c>RowKey</c> would land in the log
    /// as a 100-character stub — and the audit row would point to a cell that does not exist.
    /// <c>AddWithValue</c> did not do this (the parameter length equalled
    /// the value length, and an overlong one failed on the server with error 2628), so without
    /// this check the change would have WORSENED the behaviour. The same lesson as
    /// <c>DAT-03</c>, which is why it is repeated here rather than implied.
    ///
    /// ⚠ Today no caller reaches the bound (<c>RowKey</c> is taken from
    /// <c>doc.TableRow.RowKey</c>, also <c>nvarchar(100)</c>; <c>Origin</c> —
    /// from a closed list). The check is not designed for that: it
    /// guards TOMORROW's caller, who will not know about this correspondence.
    /// </remarks>
    private static void AddText(SqlCommand command, string name, string? value, int size)
    {
        if (size != UnboundedLength && value is not null && value.Length > size)
        {
            throw new ArgumentException(
                $"Value of parameter {name} is longer than the column: {value.Length} characters vs {size}.",
                nameof(value));
        }

        command.Parameters.Add(name, SqlDbType.NVarChar, size).Value = (object?)value ?? DBNull.Value;
    }

    /// <summary><c>datetime2(3)</c> — the type and scale of the <c>ChangedAt</c> columns.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The change moment.</param>
    private static void AddTimestamp(SqlCommand command, string name, DateTime value)
    {
        var parameter = command.Parameters.Add(name, SqlDbType.DateTime2);
        parameter.Scale = TimestampScale;
        parameter.Value = value;
    }

    /// <summary><c>int</c> with a constant signature.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value.</param>
    private static void AddInt32(SqlCommand command, string name, int value)
        => command.Parameters.Add(name, SqlDbType.Int).Value = value;

    /// <summary><c>int NULL</c> with a constant signature.</summary>
    /// <param name="command">The command.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="value">The value or <c>null</c>.</param>
    private static void AddNullableInt32(SqlCommand command, string name, int? value)
        => command.Parameters.Add(name, SqlDbType.Int).Value = value.HasValue ? value.Value : DBNull.Value;

}
