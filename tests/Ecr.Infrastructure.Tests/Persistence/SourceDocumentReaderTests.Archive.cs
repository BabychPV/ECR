// tests/Ecr.Infrastructure.Tests/Persistence/SourceDocumentReaderTests.Archive.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A source document whose year lies in the archive: a reader of that year gets the same numbers as before.</summary>
public sealed partial class SourceDocumentReaderTests
{
    /// <summary>A year that has partitions of its own: only such a year can be moved.</summary>
    private const int MovedYear = 2027;
    private const int MovedPeriod = (MovedYear * 100) + Month;

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task A_source_document_of_an_archived_year_gives_the_same_numbers()
    {
        var s = await ArrangeAsync(MovedYear);
        await using var db = sql.CreateContext();
        var before = await AnswersAsync(s);
        Assert.Contains("0.81", before, StringComparison.Ordinal);

        // A source that gives approved months only: the approval stays where it was, the month goes to the archive.
        await db.Templates.Where(t => t.Code == s.TemplateCode)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SourceState, DocumentSourceState.ApprovedOnly));
        Assert.DoesNotContain("0.81", await AnswersAsync(s), StringComparison.Ordinal);
        var sheet = await db.TableInstances.Where(i => i.DocumentId == s.DocumentA)
            .Join(db.TableDefs, i => i.TableDefId, t => t.Id, (_, t) => t.SheetDefId).FirstAsync();
        var state = new ApprovalState(s.DocumentA, sheet, MovedPeriod);
        state.Submit(userId: 5, DateTime.UtcNow);
        state.Approve(userId: 6, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync();
        before = await AnswersAsync(s);
        Assert.Contains("0.81", before, StringComparison.Ordinal);
        Assert.Contains("approved parts: 1", before, StringComparison.Ordinal);

        // A move that failed leaves a copy in the archive, and the live month goes on: the copy is no answer. Its numbers and times are others here.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool,
                                       ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            SELECT c.PeriodKey, c.TableRowId, c.ColumnDefId, c.TableDefId, c.ValueString, c.ValueNumeric + 1, c.ValueDate, c.ValueBool,
                   c.ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
              FROM doc.CellValue AS c
              JOIN doc.TableRow AS r ON r.PeriodKey = c.PeriodKey AND r.Id = c.TableRowId
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {MovedPeriod} AND i.DocumentId = {s.DocumentA};
            INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, DATEADD(DAY, 1, r.ModifiedAt)
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
             WHERE i.PeriodKey = {MovedPeriod} AND i.DocumentId = {s.DocumentA};
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
              FROM doc.TableInstance WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA};
            """);
        var besideCopy = await AnswersAsync(s);
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM arc.CellValue WHERE PeriodKey = {MovedPeriod};
            DELETE FROM arc.TableRow WHERE PeriodKey = {MovedPeriod};
            DELETE FROM arc.TableInstance WHERE PeriodKey = {MovedPeriod};
            """);

        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {MovedPeriod});
            EXEC arc.usp_ArchiveYear @ProjectId = {s.ProjectA}, @PartOfYear = 1, @FromPeriodKey = {MovedPeriod}, @ToPeriodKey = {MovedPeriod};
            """);
        try
        {
            Assert.False(await db.TableInstances.AnyAsync(i => i.DocumentId == s.DocumentA), "the month is still live");
            Assert.Equal(before, await AnswersAsync(s));

            // The year is being given back and was cut off: its tables and rows are live again, their numbers are not yet.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
                  FROM arc.TableInstance WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA};
                INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, ModifiedAt)
                SELECT r.PeriodKey, r.Id, r.TableInstanceId, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.ModifiedAt
                  FROM arc.TableRow AS r
                  JOIN arc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
                 WHERE i.PeriodKey = {MovedPeriod} AND i.DocumentId = {s.DocumentA};
                """);
            var givenBackPartly = await AnswersAsync(s);
            Assert.Multiple(() => Assert.Equal(before, givenBackPartly), () => Assert.Equal(before, besideCopy));
        }
        finally
        {
            await db.Database.ExecuteSqlAsync(
                $"EXEC arc.usp_RestoreYear @ProjectId = {s.ProjectA}, @PartOfYear = 1, @FromPeriodKey = {MovedPeriod}, @ToPeriodKey = {MovedPeriod};");
        }
    }

    /// <summary>
    /// The calculated rows of a source month come from the same side as its cells. The move deletes them from the live results, so without the
    /// archive's copy the row is missing, and a name it shares with an entered row silently gives the entered number.
    /// </summary>
    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-10")]
    public async Task The_calculated_rows_of_an_archived_month_stay_the_same()
    {
        var s = await ArrangeAsync(MovedYear);
        await using var db = sql.CreateContext();
        await AddCalculatedRowAsync(s, 4.5m);
        var before = await CalculatedAsync(s);
        Assert.Equal("Density 4.50, F_Density 4.50, Vddg 0.81", before);
        var answers = new List<(string State, string Answer)>();

        // A move that failed: the archive has a copy with other numbers, the month is still live.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO arc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
              FROM doc.TableInstance WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA};
            INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
            SELECT PeriodKey, Id, ProjectId, DocumentId, Status
              FROM calc.CalculationRun WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA} AND Status = N'Current';
            INSERT INTO arc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                                               OutputCode, Value, UnitId, Kind, TableInstanceId)
            SELECT PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId, OutputCode, Value + 1, UnitId, Kind, TableInstanceId
              FROM calc.CalculationResult WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA};
            """);
        answers.Add(("copy of a failed move", await CalculatedAsync(s)));
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM arc.CalculationResult WHERE PeriodKey = {MovedPeriod};
            DELETE FROM arc.CalcSnapshotRun WHERE PeriodKey = {MovedPeriod};
            DELETE FROM arc.TableInstance WHERE PeriodKey = {MovedPeriod};
            """);
        answers.Add(("live", await CalculatedAsync(s)));

        await MoveAsync(s);
        try
        {
            Assert.False(await db.CalculationResults.AnyAsync(r => r.DocumentId == s.DocumentA && r.PeriodKey == MovedPeriod), "the results are still live");
            answers.Add(("moved", await CalculatedAsync(s)));

            // A return that was cut off before the results: the tables and rows are live again.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
                  FROM arc.TableInstance WHERE PeriodKey = {MovedPeriod} AND DocumentId = {s.DocumentA};
                """);
            answers.Add(("return that was cut off", await CalculatedAsync(s)));

            // A year moved before the archive kept results: no snapshot, the results stayed live.
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO calc.CalculationResult (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                                                    OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId)
                SELECT PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId, OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId
                  FROM arc.CalculationResult WHERE PeriodKey = {MovedPeriod};
                DELETE FROM arc.CalcSnapshotPeriod WHERE PeriodKey = {MovedPeriod};
                DELETE FROM arc.CalculationResult WHERE PeriodKey = {MovedPeriod};
                DELETE FROM arc.CalcSnapshotRun WHERE PeriodKey = {MovedPeriod};
                DELETE FROM arc.CalcSnapshotBinding WHERE PeriodKey = {MovedPeriod};
                """);
            answers.Add(("moved without a snapshot", await CalculatedAsync(s)));
        }
        finally
        {
            await ReturnAsync(s);
        }

        answers.Add(("returned", await CalculatedAsync(s)));
        Assert.Equal(answers.Select(a => $"{a.State}: {before}"), answers.Select(a => $"{a.State}: {a.Answer}"));
    }

    /// <summary>A calculated row of the source of project A with a result in the moved month; it and the entered row share the name <c>Density</c>.</summary>
    private async Task AddCalculatedRowAsync(Scene s, decimal value)
    {
        await using var db = sql.CreateContext();
        var instance = await db.TableInstances.AsNoTracking().Where(i => i.DocumentId == s.DocumentA && i.PeriodKeyValue == MovedPeriod)
            .OrderByDescending(i => i.Id).FirstAsync();
        var row = CalculatedRowFixture.Mark(new RowDef(instance.TableDefId, RowKey.Create("F_Density"), 2, Name("F_Density"), RowKind.Item));
        db.RowDefs.Add(row);
        var methodology = new Methodology(EcrCode.Create($"SRC{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Name("Density"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($$"""
            UPDATE cfg.RowDef SET ExportAliasesJson = CASE WHEN RowKey = N'F_Density' THEN N'{"Density":1}' ELSE N'{"Density":2}' END
             WHERE TableDefId = {{instance.TableDefId}};
            """);
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, DateTime.UtcNow);
        db.MethodologyVersions.Add(version);
        var run = new CalculationRun(s.ProjectA, MovedPeriod, triggeredByUserId: null, DateTime.UtcNow, s.DocumentA);
        run.Complete("Succeeded", DateTime.UtcNow, "{}", errorMessage: null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO calc.CalculationResult
                (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId)
            VALUES (NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {MovedPeriod}, {s.DocumentA},
                    N'F_Density', {MonthCode}, CAST({value} AS decimal(34,16)), {unit}, {instance.Id});
            """);
    }

    private async Task<string> CalculatedAsync(Scene s, SourceDocumentCompositionCache? cache = null)
    {
        await using var db = sql.CreateContext();
        var data = await new SourceDocumentReader(db, new CalculationResultStore(db, new TestClock(DateTime.UtcNow)), cache)
            .GetAsync(s.ProjectA, s.TemplateCode, MovedYear, CancellationToken.None);
        return data is null
            ? "no document"
            : string.Join(", ", data.Values.OrderBy(v => v.Row, StringComparer.Ordinal).Select(v => FormattableString.Invariant($"{v.Row} {v.Value:0.00}")));
    }

    private async Task MoveAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {MovedPeriod});
            EXEC arc.usp_ArchiveYear @ProjectId = {s.ProjectA}, @PartOfYear = 1, @FromPeriodKey = {MovedPeriod}, @ToPeriodKey = {MovedPeriod};
            """);
    }

    private async Task ReturnAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"EXEC arc.usp_RestoreYear @ProjectId = {s.ProjectA}, @PartOfYear = 1, @FromPeriodKey = {MovedPeriod}, @ToPeriodKey = {MovedPeriod};");
    }

    private async Task<string> AnswersAsync(Scene s)
    {
        await using var db = sql.CreateContext();
        var reader = Reader(db);
        var data = await reader.GetAsync(s.ProjectA, s.TemplateCode, MovedYear, CancellationToken.None);
        var ids = await reader.SourceDocumentIdsAsync(s.ProjectA, s.TemplateCode, MovedYear, CancellationToken.None);
        var changed = await reader.LastChangedAtAsync(s.ProjectA, s.TemplateCode, MovedYear, CancellationToken.None);
        var parts = await reader.ApprovedPartsAsync(s.ProjectA, s.TemplateCode, MovedYear, CancellationToken.None);
        var values = data is null
            ? "no document"
            : string.Join(", ", data.Values.Select(v => FormattableString.Invariant($"{v.Month} {v.Table} {v.Row} {v.Value:0.00}")));
        return FormattableString.Invariant($"values: {values}; documents: {string.Join(",", ids ?? [])}; changed: {changed:O}; approved parts: {parts.Count}");
    }
}
