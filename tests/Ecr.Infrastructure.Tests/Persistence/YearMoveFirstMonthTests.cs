// tests/Ecr.Infrastructure.Tests/Persistence/YearMoveFirstMonthTests.cs
using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-year-move-first-month: what a move to a year template can copy into the first month. The statement looked the first month up
/// for every cell (32 million pages for 1.1 million cells). The new one gives exactly the rows of the old one, whose text is kept here,
/// and reads every cell once.
/// </summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "perf-year-move-first-month")]
public sealed class YearMoveFirstMonthTests(SqlServerFixture sql)
{
    private const int First = 202601;
    private const int SecondYear = 202702;
    private const int Rows = 24;
    private const int Columns = 8;

    private const string AnswersSql = """

        SELECT DocumentId, CopyId, TableDefId, RowKey, ColumnDefId, PeriodKey, AnchorPeriod, AnchorInstId, AnchorRowId, H,
               ValueString, ValueNumeric, ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId
        FROM   @cand;
        SELECT AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, ColumnDefId, Kinds, AnchorInstId, AnchorRowId FROM @groups;
        SELECT AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, AnchorInstId FROM @needRows;
        """;

    /// <summary>
    /// Every kind of value, empty and calculated cells, manual values over a formula, deleted rows, rows the first month lacks, a month
    /// without cells and one without rows, a copy of the sheet without a first month, a table bound to permits, rows that go and come
    /// with the version, two documents, two years, row keys of one month in another case.
    /// </summary>
    /// <param name="mapped">The columns get other ids, and the first month has values under the old and the new id.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gives_the_same_rows_as_the_old_statement(bool mapped)
    {
        var s = await ArrangeAsync();
        await RandomCellsAsync(s, seed: mapped ? 17 : 18);

        var before = await AnswersAsync(s, mapped, OldCandidatesSql);
        var after = await AnswersAsync(s, mapped, DocumentVersionMigrationStore.AnchorCandidatesSql);

        // The comparison says something only if the old answer has all of it.
        Assert.True(before[0].Count > 100, $"{before[0].Count} values");
        for (var kind = 10; kind <= 15; kind++)
        {
            Assert.Contains(before[0], r => r[kind].Length > 0);
        }

        Assert.Contains(before[0], r => r[1] != "0");      // a copy of the sheet
        Assert.Contains(before[0], r => r[8].Length == 0);  // a row the first month lacks
        Assert.Contains(before[0], r => r[8].Length > 0);
        Assert.Contains(before[1], r => r[6] == "1");
        Assert.Contains(before[1], r => r[6] != "1");       // the months disagree
        Assert.NotEmpty(before[2]);
        Assert.DoesNotContain(before[0], r => r[2] == s.PermitTableId.ToString(CultureInfo.InvariantCulture));

        Assert.Equal(2, before[0].Select(r => r[0]).Distinct().Count());   // documents
        Assert.Equal(2, before[0].Select(r => r[6]).Distinct().Count());   // years
        Assert.Contains(before[0], r => r[3].StartsWith('r'));

        Assert.Equal(Sorted(before[0]), Sorted(after[0]));
        for (var set = 1; set < before.Count; set++)
        {
            // One row for keys that differ only in case; which spelling it gets is not defined.
            Assert.Equal(Sorted(before[set], anyCase: true), Sorted(after[set], anyCase: true));
        }
    }

    /// <summary>
    /// Plan guard: a cell of the later months and a cell of the first month is read once each. The old statement read the row of the
    /// first month again for every cell.
    /// </summary>
    [Fact]
    public async Task Reads_every_cell_once()
    {
        var s = await ArrangeAsync();
        await NumbersEverywhereAsync(s);

        var cells = await CellCountAsync(s);
        var before = await CellRowsReadAsync(s, OldCandidatesSql);
        var after = await CellRowsReadAsync(s, DocumentVersionMigrationStore.AnchorCandidatesSql);

        Assert.True(cells > 500, $"{cells} cells");
        Assert.True(before > cells * 2, $"the old statement read {before} of {cells} cells: the test does not see the difference");
        Assert.InRange(after, 1, cells);
    }

    // ───────────────────────────── the document ─────────────────────────────

    private sealed record Scene(TestDocument Document, int PermitTableId, IReadOnlyList<int> PermitColumns, int UnitId, long EntryId);

    private async Task<Scene> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var d = await builder.BuildAsync(First, columnCount: Columns, rowCount: Rows);
        var now = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        foreach (var period in new[] { 202603, 202605, 202607, 202609, SecondYear, 202704, 202705 })
        {
            await builder.AddPeriodInstanceAsync(d, new PeriodKey(period));
        }

        // Its first month has no instance: only opening the document creates one, from the permit.
        var bound = await builder.AddTableAsync(d, TableLayoutKind.PerPeriodInstance, monthColumns: 0, columnCount: 2, rowCount: 3);

        await using var db = builder.CreateContext();
        var tag = d.DocumentId.ToString(CultureInfo.InvariantCulture);
        var header = new RegistryDef(EcrCode.Create($"PRM_YH{tag}"), Name("Permits"), isTemporal: true);
        var list = new RegistryDef(EcrCode.Create($"PRM_YR{tag}"), Name("Rows"), isTemporal: false);
        db.RegistryDefs.AddRange(header, list);
        await db.SaveChangesAsync();
        var entry = new RegistryEntry(list.Id, EcrCode.Create("E1"), Name("Entry"));
        db.RegistryEntries.Add(entry);
        var type = new PermitTypeDef(EcrCode.Create($"YT{tag}"), Name("Type"), PermitCategory.Air, header.Id);
        db.PermitTypeDefs.Add(type);
        await db.SaveChangesAsync();
        var typeTable = new PermitTypeTable(type.Id, EcrCode.Create($"YTT{tag}"), Name("Table"), 1, list.Id);
        db.PermitTypeTables.Add(typeTable);
        await db.SaveChangesAsync();
        db.PermitSheetBindings.Add(new PermitSheetBinding(
            EcrCode.Create($"YB{tag}"), d.TemplateVersionId, bound.TableDefId, type.Id, typeTable.Id,
            PermitBindingMode.Rows, PermitSelectionRule.ByFacilityPeriodEnd, null));

        var second = new Document(d.ProjectId, $"SECOND{tag}", 1, now);
        db.Documents.Add(second);
        await db.SaveChangesAsync();
        db.DocumentSheets.Add(new DocumentSheet(second.Id, d.SheetDefId));
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, {second.Id}, TableDefId, CreatedAt, ModifiedAt
              FROM doc.TableInstance WHERE DocumentId = {d.DocumentId} AND TableDefId = {d.TableDefId};
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, n.Id, r.RowKey, NULL, r.Ordinal, 0, 0, r.ModifiedAt
              FROM doc.TableInstance o
              JOIN doc.TableRow r ON r.PeriodKey = o.PeriodKey AND r.TableInstanceId = o.Id
              JOIN doc.TableInstance n ON n.PeriodKey = o.PeriodKey AND n.TableDefId = o.TableDefId AND n.DocumentId = {second.Id}
             WHERE o.DocumentId = {d.DocumentId} AND o.TableDefId = {d.TableDefId};
            """);

        var original = await db.DocumentSheets.FirstOrDefaultAsync(x => x.DocumentId == d.DocumentId);
        if (original is null)
        {
            original = new DocumentSheet(d.DocumentId, d.SheetDefId);
            db.DocumentSheets.Add(original);
            await db.SaveChangesAsync();
        }

        var copy = original.CreateCopy(2);
        db.DocumentSheets.Add(copy);
        await db.SaveChangesAsync();

        // Rows know their template row, but for every fifth. July has no rows. The bound table moves to March. Rows 2 and 7 are deleted
        // in March, row 3 in January; January never had row 4. May has its keys in small letters. The copy has March and May, not January.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE r SET RowDefId = rd.Id
              FROM doc.TableRow r JOIN doc.TableInstance ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
              JOIN cfg.RowDef rd ON rd.TableDefId = ti.TableDefId AND rd.RowKey = r.RowKey
             WHERE ti.DocumentId IN ({d.DocumentId}, {second.Id}) AND ti.TableDefId = {d.TableDefId} AND r.Ordinal % 5 <> 0;

            UPDATE r SET RowKey = LOWER(r.RowKey)
              FROM doc.TableRow r JOIN doc.TableInstance ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
             WHERE ti.DocumentId = {d.DocumentId} AND ti.PeriodKey = 202605;

            DELETE r FROM doc.TableRow r JOIN doc.TableInstance ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
             WHERE ti.DocumentId = {d.DocumentId} AND (ti.PeriodKey = 202607 OR (ti.PeriodKey = {First} AND r.Ordinal = 4) OR ti.TableDefId = {bound.TableDefId});
            DELETE doc.TableInstance WHERE DocumentId = {d.DocumentId} AND TableDefId = {bound.TableDefId};

            UPDATE r SET IsDeleted = 1
              FROM doc.TableRow r JOIN doc.TableInstance ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
             WHERE ti.DocumentId = {d.DocumentId}
               AND ((ti.PeriodKey = 202603 AND r.Ordinal IN (2, 7)) OR (ti.PeriodKey = {First} AND r.Ordinal = 3));

            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, NEXT VALUE FOR doc.TableInstanceSeq, DocumentId, TableDefId, CreatedAt, ModifiedAt, {copy.Id}
              FROM doc.TableInstance WHERE DocumentId = {d.DocumentId} AND TableDefId = {d.TableDefId} AND PeriodKey IN (202603, 202605);
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt)
            SELECT 202603, NEXT VALUE FOR doc.TableInstanceSeq, {d.DocumentId}, {bound.TableDefId}, {now}, {now};

            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT n.PeriodKey, NEXT VALUE FOR doc.TableRowSeq, n.Id, CONCAT(N'X', v.i), NULL, v.i, 0, 0, {now}
              FROM doc.TableInstance n CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6)) v(i)
             WHERE n.DocumentId = {d.DocumentId} AND (n.SheetCopyId = {copy.Id} OR n.TableDefId = {bound.TableDefId});
            """);

        var unit = await db.Units.OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        return new Scene(d, bound.TableDefId, bound.ColumnDefIds, unit, entry.Id);
    }

    /// <summary>A mixture of all kinds, the same for the same seed. September has no cells.</summary>
    private async Task RandomCellsAsync(Scene s, int seed)
    {
        var random = new Random(seed);
        await using var db = sql.CreateContext();
        foreach (var (row, period, instance, table) in await RowsAsync(db, s))
        {
            if (period == 202609)
            {
                continue;
            }

            foreach (var column in table == s.PermitTableId ? s.PermitColumns : s.Document.ColumnDefIds)
            {
                // Few different values, so that months often agree and sometimes don't. The first month is mostly empty.
                var small = random.Next(1, 3);
                var kind = period is First or SecondYear && random.Next(3) > 0 ? 0 : random.Next(0, 12);
                CellValueData? data = kind switch
                {
                    1 or 2 => new CellValueData { ValueNumeric = small + 0.5m },
                    3 or 4 => new CellValueData { ValueString = small == 1 ? "a" : "a " },
                    5 => new CellValueData { ValueDate = new DateTime(2026, 2, small, 3, 4, 5, DateTimeKind.Unspecified) },
                    6 => new CellValueData { ValueBool = small == 1 },
                    7 => new CellValueData { ValueRegistryEntryId = s.EntryId },
                    8 => new CellValueData { ValueUnitId = s.UnitId },
                    9 => new CellValueData { IsEmpty = true },
                    10 => new CellValueData { ValueNumeric = small, IsCalculated = true },
                    11 => new CellValueData { ValueNumeric = small },
                    _ => null,
                };
                if (data is null)
                {
                    continue;
                }

                var address = new CellAddress(new PeriodKey(period), row, column);
                db.CellValues.Add(new CellValue(address, table, data));
                if (kind == 11)
                {
                    db.CellFormulaOverrides.Add(new CellFormulaOverride(address, instance, "by hand", 1, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)));
                }
            }
        }

        await db.SaveChangesAsync();
    }

    /// <summary>The first month has half of the columns, the later months all.</summary>
    private async Task NumbersEverywhereAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        foreach (var (row, period, _, table) in await RowsAsync(db, s))
        {
            if (table == s.PermitTableId)
            {
                continue;
            }

            foreach (var column in s.Document.ColumnDefIds.Take(period is First or SecondYear ? Columns / 2 : Columns))
            {
                db.CellValues.Add(new CellValue(new CellAddress(new PeriodKey(period), row, column), table, new CellValueData { ValueNumeric = 1m }));
            }
        }

        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS doc.CellValue; UPDATE STATISTICS doc.TableRow;");
    }

    private static async Task<List<(long Row, int Period, long Instance, int Table)>> RowsAsync(EcrDbContext db, Scene s)
        => [.. (await (
                from i in db.TableInstances.AsNoTracking()
                join r in db.TableRows.AsNoTracking() on new { P = i.PeriodKeyValue, I = i.Id } equals new { P = r.PeriodKeyValue, I = r.TableInstanceId }
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                where d.ProjectId == s.Document.ProjectId
                orderby r.PeriodKeyValue, r.Id
                select new { r.Id, r.PeriodKeyValue, Instance = i.Id, i.TableDefId }).ToListAsync())
            .Select(r => (r.Id, r.PeriodKeyValue, r.Instance, r.TableDefId))];

    private async Task<int> CellCountAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        var rows = (await RowsAsync(db, s)).Select(r => r.Row).ToList();
        return await db.CellValues.CountAsync(c => c.PeriodKeyValue >= First && c.PeriodKeyValue <= 202712 && rows.Contains(c.TableRowId));
    }

    // ───────────────────────────── the statement ─────────────────────────────

    private static List<string> Sorted(List<string[]> rows, bool anyCase = false)
        => [.. rows.Select(r => string.Join('|', r)).Select(r => anyCase ? r.ToUpperInvariant() : r).Order(StringComparer.Ordinal)];

    private async Task<List<List<string[]>>> AnswersAsync(Scene s, bool mapped, string candidates)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = Command(connection, s, mapped, candidates);
        await using var reader = await command.ExecuteReaderAsync();
        var sets = new List<List<string[]>>();
        do
        {
            var rows = new List<string[]>();
            while (await reader.ReadAsync())
            {
                rows.Add([.. Enumerable.Range(0, reader.FieldCount).Select(i => reader.IsDBNull(i)
                    ? string.Empty
                    : reader.GetValue(i) switch
                    {
                        byte[] hash => Convert.ToHexString(hash),
                        DateTime at => at.ToString("O", CultureInfo.InvariantCulture),
                        var value => Convert.ToString(value, CultureInfo.InvariantCulture)!,
                    })]);
            }

            sets.Add(rows);
        }
        while (await reader.NextResultAsync());

        Assert.Equal(3, sets.Count);
        return sets;
    }

    private static SqlCommand Command(SqlConnection connection, Scene s, bool mapped, string candidates)
    {
        var d = s.Document;
        var half = Columns / 2;
        var columns = mapped
            ? d.ColumnDefIds.Take(half).Select((c, i) => new { o = c, n = d.ColumnDefIds[half + i], t = d.TableDefId })
            : d.ColumnDefIds.Select(c => new { o = c, n = c, t = d.TableDefId });
        var tables = new[] { d.TableDefId, s.PermitTableId };

        var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = DocumentVersionMigrationStore.Prelude + DocumentVersionMigrationStore.AnchorScopeSql + candidates + AnswersSql;
        void Json(string name, object value) => command.Parameters.Add(name, System.Data.SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(value);
        command.Parameters.AddWithValue("@projectId", d.ProjectId);
        command.Parameters.Add("@templateId", System.Data.SqlDbType.Int).Value = DBNull.Value;
        command.Parameters.AddWithValue("@isPrimary", true);
        command.Parameters.Add("@fromPeriod", System.Data.SqlDbType.Int).Value = 0;
        Json("@sheets", new[] { new { o = d.SheetDefId, n = d.SheetDefId } });
        Json("@tables", tables.Select(t => new { o = t, n = t }));
        Json("@columns", columns);
        Json("@monthColumns", Array.Empty<object>());
        // The template row 9 is not in the new version, the row 4 (absent from January) is a new one there.
        Json("@rows", d.RowDefIds.Where((_, i) => i != 8).Select(r => new { o = r, n = r }));
        Json("@headers", Array.Empty<object>());
        Json("@newRows", new[] { new { t = d.TableDefId, d = d.RowDefIds[3], k = "R4", s = 4 } });
        Json("@anchorColumns", (mapped ? d.ColumnDefIds.Skip(half) : d.ColumnDefIds).Concat(s.PermitColumns));
        command.Parameters.AddWithValue("@apply", false);
        command.Parameters.Add("@now", System.Data.SqlDbType.DateTime2).Value = DBNull.Value;
        return command;
    }

    /// <summary>Rows of <c>doc.CellValue</c> read by the actual plan.</summary>
    private async Task<long> CellRowsReadAsync(Scene s, string candidates)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using (var set = connection.CreateCommand())
        {
            set.CommandText = "SET STATISTICS XML ON;";
            await set.ExecuteNonQueryAsync();
        }

        long cells = 0;
        var plans = 0;
        await using var command = Command(connection, s, mapped: false, candidates);
        await using var reader = await command.ExecuteReaderAsync();
        do
        {
            var isPlan = reader.FieldCount == 1 && reader.GetName(0).Contains("Showplan", StringComparison.Ordinal);
            while (await reader.ReadAsync())
            {
                if (!isPlan)
                {
                    continue;
                }

                plans++;
                var plan = XDocument.Parse(reader.GetString(0));
                var ns = plan.Root!.Name.Namespace;
                cells += plan.Descendants(ns + "RelOp")
                    // The table of this access itself, not of the operators below it.
                    .Where(o => (string?)o.Elements().Elements(ns + "Object").FirstOrDefault()?.Attribute("Table") == "[CellValue]")
                    .Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread")
                    .Sum(t => (long?)t.Attribute("ActualRowsRead") ?? (long?)t.Attribute("ActualRows") ?? 0);
            }
        }
        while (await reader.NextResultAsync());

        Assert.True(plans > 0, "no actual plan returned");
        return cells;
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>The statement as it was until 23.12.2026: it defines the right answer.</summary>
    private const string OldCandidatesSql = """
        DECLARE @cand TABLE (
            DocumentId bigint NOT NULL, CopyId bigint NOT NULL, TableDefId int NOT NULL, RowKey nvarchar(100) NOT NULL,
            ColumnDefId int NOT NULL, PeriodKey int NOT NULL, AnchorPeriod int NOT NULL,
            AnchorInstId bigint NULL, AnchorRowId bigint NULL, H binary(32) NOT NULL,
            ValueString nvarchar(1000) NULL, ValueNumeric decimal(34, 16) NULL, ValueDate datetime2(3) NULL, ValueBool bit NULL,
            ValueRegistryEntryId int NULL, ValueUnitId int NULL);
        INSERT @cand (DocumentId, CopyId, TableDefId, RowKey, ColumnDefId, PeriodKey, AnchorPeriod, AnchorInstId, AnchorRowId, H,
                      ValueString, ValueNumeric, ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId)
        SELECT mi.DocumentId, mi.CopyId, mi.TableDefId, r.RowKey, k.Col, cv.PeriodKey, mi.AnchorPeriod, ai.Id, ar.Id,
               CAST(HASHBYTES('SHA2_256', CONCAT(
                   N's', LEN(cv.ValueString), N':', cv.ValueString,
                   N'|n', CONVERT(nvarchar(64), cv.ValueNumeric),
                   N'|d', CONVERT(nvarchar(30), cv.ValueDate, 126),
                   N'|b', CONVERT(nvarchar(1), cv.ValueBool),
                   N'|r', cv.ValueRegistryEntryId,
                   N'|u', cv.ValueUnitId)) AS binary(32)),
               cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId
        FROM   @monthInst mi
        JOIN   doc.TableRow r       ON r.PeriodKey = mi.PeriodKey AND r.TableInstanceId = mi.Id
        JOIN   doc.CellValue cv     ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id
        LEFT JOIN @columnMap cm     ON cm.o = cv.ColumnDefId
        CROSS APPLY (SELECT COALESCE(cm.n, cv.ColumnDefId) AS Col) k
        JOIN   @anchorCols ac       ON ac.n = k.Col
        LEFT JOIN @anchorInst ai    ON ai.PeriodKey = mi.AnchorPeriod AND ai.DocumentId = mi.DocumentId
                                   AND ai.CopyId = mi.CopyId AND ai.TableDefId = mi.TableDefId
        LEFT JOIN doc.TableRow ar   ON ar.PeriodKey = ai.PeriodKey AND ar.TableInstanceId = ai.Id
                                   AND ar.RowKey = r.RowKey AND ar.IsDeleted = 0
        WHERE  r.IsDeleted = 0
          AND  (r.RowDefId IS NULL OR EXISTS (SELECT 1 FROM @rowMap m WHERE m.o = r.RowDefId OR m.n = r.RowDefId))
          -- Таблиця з прив'язкою дозволу без екземпляра якоря — екземпляр створить відкриття (див. @missingInst).
          AND  NOT (ai.Id IS NULL
                    AND NOT EXISTS (SELECT 1 FROM @missingInst x WHERE x.AnchorPeriod = mi.AnchorPeriod AND x.DocumentId = mi.DocumentId
                                      AND x.CopyId = mi.CopyId AND x.TableDefId = mi.TableDefId)
                    AND EXISTS (SELECT 1 FROM cfg.PermitSheetBinding b WHERE b.SheetTableDefId = mi.TableDefId AND b.IsActive = 1 AND b.Mode = 0))
          AND  cv.IsEmpty = 0
          AND  cv.IsCalculated = 0
          AND  NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride fo
                           WHERE fo.PeriodKey = cv.PeriodKey AND fo.TableRowId = cv.TableRowId AND fo.ColumnDefId = cv.ColumnDefId)
          -- Значення якоря (на цільовій колонці або ще на вихідній, до важкої частини) — недоторканне.
          AND  NOT EXISTS (SELECT 1 FROM doc.CellValue av
                           WHERE av.PeriodKey = ar.PeriodKey AND av.TableRowId = ar.Id AND av.IsEmpty = 0
                             AND (av.ColumnDefId = k.Col
                                  OR EXISTS (SELECT 1 FROM @columnMap x WHERE x.n = k.Col AND x.o = av.ColumnDefId)))
        OPTION (RECOMPILE);

        DECLARE @groups TABLE (AnchorPeriod int NOT NULL, DocumentId bigint NOT NULL, CopyId bigint NOT NULL, TableDefId int NOT NULL,
                               RowKey nvarchar(100) NOT NULL, ColumnDefId int NOT NULL, Kinds int NOT NULL,
                               AnchorInstId bigint NULL, AnchorRowId bigint NULL,
                               PRIMARY KEY (AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, ColumnDefId));
        INSERT @groups (AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, ColumnDefId, Kinds, AnchorInstId, AnchorRowId)
        SELECT AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, ColumnDefId, COUNT(DISTINCT H), MAX(AnchorInstId), MAX(AnchorRowId)
        FROM   @cand
        GROUP BY AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, ColumnDefId;

        -- Рядки й екземпляри, яких бракує якорю: для КОЖНОЇ таблиці (документ × копія × таблиця × якір), куди крок копіює
        -- хоч одне значення, — усі живі RowKey пізніших місяців, яких немає серед живих рядків якоря (фіксована таблиця
        -- отримує всі свої рядки, а не лише заповнені). Рядки, які heavy-частина знімає, і рядки кроку нових рядків
        -- (@newRows, з'являються лише в T2) не беруться — план до й після важкої частини однаковий.
        DECLARE @needRows TABLE (AnchorPeriod int NOT NULL, DocumentId bigint NOT NULL, CopyId bigint NOT NULL, TableDefId int NOT NULL,
                                 RowKey nvarchar(100) NOT NULL, AnchorInstId bigint NULL, RowDefId int NULL, Ordinal int NULL,
                                 PRIMARY KEY (AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey));
        INSERT @needRows (AnchorPeriod, DocumentId, CopyId, TableDefId, RowKey, AnchorInstId)
        SELECT DISTINCT mi.AnchorPeriod, mi.DocumentId, mi.CopyId, mi.TableDefId, r.RowKey, ai.Id
        FROM   (SELECT DISTINCT AnchorPeriod, DocumentId, CopyId, TableDefId FROM @groups WHERE Kinds = 1) t
        JOIN   @monthInst mi        ON mi.AnchorPeriod = t.AnchorPeriod AND mi.DocumentId = t.DocumentId
                                   AND mi.CopyId = t.CopyId AND mi.TableDefId = t.TableDefId
        JOIN   doc.TableRow r       ON r.PeriodKey = mi.PeriodKey AND r.TableInstanceId = mi.Id AND r.IsDeleted = 0
        LEFT JOIN @anchorInst ai    ON ai.PeriodKey = mi.AnchorPeriod AND ai.DocumentId = mi.DocumentId
                                   AND ai.CopyId = mi.CopyId AND ai.TableDefId = mi.TableDefId
        WHERE  (r.RowDefId IS NULL OR EXISTS (SELECT 1 FROM @rowMap m WHERE m.o = r.RowDefId OR m.n = r.RowDefId))
          AND  NOT EXISTS (SELECT 1 FROM OPENJSON(@newRows) WITH (d int) nw WHERE nw.d = r.RowDefId)
          AND  NOT EXISTS (SELECT 1 FROM doc.TableRow ar
                           WHERE ar.PeriodKey = ai.PeriodKey AND ar.TableInstanceId = ai.Id AND ar.RowKey = r.RowKey AND ar.IsDeleted = 0)
          -- Фіксовані рядки екземпляра, який створює крок (a′), заводяться разом із ним (у сухому прогоні їх ще немає).
          AND  NOT EXISTS (SELECT 1 FROM @missingInst x
                           JOIN   cfg.RowDef rd ON rd.TableDefId = x.TableDefId AND rd.IsDeleted = 0
                           WHERE  x.AnchorPeriod = mi.AnchorPeriod AND x.DocumentId = mi.DocumentId AND x.CopyId = mi.CopyId
                             AND  x.TableDefId = mi.TableDefId AND rd.RowKey = r.RowKey);

        """;
}
