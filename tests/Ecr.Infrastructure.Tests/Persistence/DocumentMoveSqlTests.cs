// tests/Ecr.Infrastructure.Tests/Persistence/DocumentMoveSqlTests.cs
using System.Data;
using System.Diagnostics;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// b14 document-move T1 (D-579): <c>tools/document-move</c> на справжньому SQL Server на синтетичному відтворенні фактів
/// дизайну §0: місячний LANDUI (січень–вересень закриті, жовтень Grace, листопад Open, грудень Scheduled) з документом
/// Land і прив'язаним шаблоном HSE400; річний HSE400_2026 з документом «рік + місячні колонки», де ВСІ місяці лежать в
/// одному екземплярі 202601, і актуальним прогоном з F_ на ньому. Текст скрипта складає та сама бібліотека, що й
/// обгортка (<c>DocumentMove.Lib.ps1</c> через PowerShell) — одне джерело.
/// </summary>
/// <remarks>
/// МУТАЦІЇ (локально, 26.11): у Move-Document.sql не переключати calc.CalculationRun документа — червоні «Apply…»
/// (projectMismatch → 51814) і «Паритет…» (F_ зникають з читання складу).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "b14-document-move-T1")]
public sealed class DocumentMoveSqlTests(SqlServerFixture sql) : IAsyncLifetime
{
    /// <summary>Бокові бази pre-image цього тесту — прибираються в <see cref="DisposeAsync"/>.</summary>
    private readonly HashSet<string> _preImages = [];

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        // The move needs an administrator and the tests make user 1 one. In this database user 1 is svc-integration, and other tests
        // prove that it writes WITHOUT any role: what is given here is taken back.
        await ExecAsync("DELETE ra FROM sec.RoleAssignment ra JOIN sec.Role r ON r.Id = ra.RoleId WHERE ra.UserId = 1 AND r.Code = N'SystemAdministrator';");

        foreach (var db in _preImages)
        {
            await ExecAsync($"IF DB_ID(N'{db}') IS NOT NULL BEGIN ALTER DATABASE [{db}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{db}]; END", master: true);
        }
    }

    private const int Jan = 202601;
    private static readonly DateTime Now = new(2026, 11, 26, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Apply_річний_документ_переноситься_в_місячний_проєкт_місяці_у_власних_періодах()
    {
        var w = await ArrangeAsync();

        var report = Report(await MoveAsync(w, "Apply"));

        Assert.Equal(1, Int(report, "RunsRekeyed"));
        Assert.Equal(0, Int(report, "Q17Conflicts"));
        Assert.Equal(10, Int(report, "Q17InstancesCreated"));           // 202602..202611 (грудень без даних)
        Assert.Equal(20, Int(report, "Q17CopiesWritten"));              // 2 рядки × M02..M11
        Assert.Equal(16, Int(report, "Q17WrittenToLocked"));            // лютий–вересень закриті: системне перенесення
        Assert.Equal(20, Int(report, "NonOwnerCopiesRemoved"));         // січневі копії M02..M11
        Assert.Equal(0, Int(report, "NonOwnerCopiesLeft"));
        Assert.Equal(0, Int(report, "OwnerMismatch"));
        Assert.Equal(0, Int(report, "ProjectMismatch"));
        Assert.Equal(1, Int(report, "TemplateIdWasNull"));

        await using var db = Db();
        var doc = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == w.DocumentId);
        Assert.Equal(w.TargetProjectId, doc.ProjectId);
        Assert.Equal(w.TemplateId, doc.TemplateId);
        Assert.All(await db.CalculationRuns.AsNoTracking().Where(r => r.DocumentId == w.DocumentId).ToListAsync(),
            r => Assert.Equal(w.TargetProjectId, r.ProjectId));

        // Кожне місячне значення — у своєму періоді, рівне вихідному; інших копій немає.
        var cells = await MonthCellsAsync(w);
        Assert.Equal(22, cells.Count);
        Assert.All(cells, c =>
        {
            Assert.Equal((2026 * 100) + c.Month, c.Period);
            Assert.Equal(Value(c.Row, c.Month), c.Value);
        });

        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'DocumentMovedToProject' AND CorrelationId = N'{w.Correlation}'"));
        Assert.Equal(40, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {w.DocumentId} AND Origin = N'Migration' AND CorrelationId = N'{w.Correlation}'"));
    }

    [Fact]
    public async Task Preview_звітує_те_саме_що_Apply_і_нічого_не_змінює()
    {
        var w = await ArrangeAsync();
        var before = await StateAsync(w);

        var preview = Report(await MoveAsync(w, "Preview"));

        Assert.Equal(before, await StateAsync(w));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM aud.SecurityEvent WHERE CorrelationId = N'{w.Correlation}'"));

        var apply = Report(await MoveAsync(w, "Apply"));
        foreach (var column in new[]
                 {
                     "RunsRekeyed", "Q17Conflicts", "Q17CopiesWritten", "Q17WrittenToLocked", "Q17InstancesCreated",
                     "Q17RowsCreated", "NonOwnerCopiesRemoved", "NonOwnerCopiesLeft", "OwnerMismatch", "ProjectMismatch",
                     "CellsBefore", "CellsAfter", "ChecksumBefore", "ChecksumAfter",
                 })
        {
            Assert.Equal(preview[column], apply[column]);
        }
    }

    [Theory]
    [InlineData("sameProject")]
    [InlineData("keyClash")]
    [InlineData("singleDocument")]
    [InlineData("versionMismatch")]
    [InlineData("periodMissing")]
    [InlineData("workflowKindMismatch")]
    [InlineData("archived")]
    [InlineData("jobsRunning")]
    [InlineData("projectRuns")]
    [InlineData("archivedStatus")]
    [InlineData("versionMismatchOwner")]
    [InlineData("otherYear")]
    [InlineData("templateNotInTarget")]
    [InlineData("columnRenames")]
    [InlineData("pendingDelayed")]
    [InlineData("unknownReference")]
    [InlineData("instanceBound")]
    [InlineData("instanceBoundStyle")]
    [InlineData("instanceBoundPermitPart")]
    [InlineData("instanceBoundRowLock")]
    [InlineData("instanceBoundDiscussion")]
    public async Task Відмова_нічого_не_змінює(string blocker)
    {
        var w = await ArrangeAsync();
        await BreakAsync(w, blocker);
        var before = await StateAsync(w);
        // T3-4: з колонкою ліміту (AccessOwnerFoundation) замість singleDocument діє documentLimit.
        var code = blocker == "singleDocument" && await HasLimitColumnAsync() ? "documentLimit" : blocker;
        try
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply", target: blocker == "sameProject" ? w.SourceCode : null));

            Assert.Equal(51810, error.Number);
            Assert.Contains(code.StartsWith("instanceBound", StringComparison.Ordinal) ? "instanceBound" : code.Replace("Status", string.Empty, StringComparison.Ordinal).Replace("Owner", string.Empty, StringComparison.Ordinal), error.Message, StringComparison.Ordinal);
            Assert.Equal(before, await StateAsync(w));
        }
        finally
        {
            await ExecAsync("DELETE FROM itg.JobProgress WHERE JobId LIKE N'b14move-%';");
            await ExecAsync($"DELETE FROM calc.CalculationRun WHERE ProjectId = {w.SourceProjectId} AND DocumentId IS NULL;");
            await ExecAsync("DELETE FROM itg.PendingDelayedJob WHERE JobId LIKE N'b14move-%';");
            await ExecAsync($"DELETE FROM calc.FormulaError WHERE DocumentId = {w.DocumentId};");
            await ExecAsync($"DROP TABLE IF EXISTS dbo.MvUnknown_{w.DocumentId};");
        }
    }

    /// <summary>
    /// The project is monthly, so the column of March moves from the instance of January to the period of March. The relocation carries cells
    /// only: a value that waits there has no place after the move, so the move is refused and the value goes on waiting. No month is
    /// approved here, so nothing has to be reopened: the source is to be collected again.
    /// </summary>
    [Fact]
    public async Task A_value_that_waits_in_a_column_that_moves_to_another_period_refuses_the_move()
    {
        var w = await ArrangeAsync();
        await WaitAsync(w, "R1", w.MonthColumns[2], "41.5");
        var before = await StateAsync(w);
        var waiting = await WaitingAsync(w);
        Assert.NotEqual(0, waiting);
        try
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"));
            Assert.Equal(51810, error.Number);
            Assert.Contains("waitingValues (", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("unknownReference", error.Message, StringComparison.Ordinal);
            Assert.Contains("The target project is monthly", error.Message, StringComparison.Ordinal);
            Assert.Contains("Not held back by an approved period: 1.", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("Reopen for edits", error.Message, StringComparison.Ordinal);
            Assert.Equal(before, await StateAsync(w));
            Assert.Equal(waiting, await WaitingAsync(w));
        }
        finally
        {
            await ExecAsync($"DELETE FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId};");
        }

        // Settled: nothing else stood in the way.
        await MoveAsync(w, "Apply");
        Assert.Equal(w.TargetProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
    }

    /// <summary>
    /// The values that wait for an approved month go with the document: every line once, on its cell, with its value, months and decision.
    /// </summary>
    [Fact]
    public async Task The_waiting_values_move_with_the_document_and_none_is_lost_or_doubled()
    {
        var w = await ArrangeAsync(layout: TableLayoutKind.PerPeriodInstance);
        await ExecAsync($"""
            UPDATE doc.Project SET PeriodKind = {(int)PeriodKind.Monthly} WHERE Id = {w.SourceProjectId};
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt) VALUES ({w.DocumentId}, {w.SheetDefId}, {Jan}, 2, '2026-11-20');
            """);
        await WaitAsync(w, "R1", w.MonthColumns[0], "41.5");
        await WaitAsync(w, "R2", w.MonthColumns[0], value: null);
        await ExecAsync($"UPDATE ext.WaitingCellValue SET LeftAt = '2026-11-27', LeftByUserId = 1, LeftApproved = N'40' WHERE DocumentId = {w.DocumentId} AND RowKey = N'R1';");
        try
        {
            var waiting = await WaitingAsync(w);
            var before = await StateAsync(w);

            Assert.Equal(2, Int(Report(await MoveAsync(w, "Preview")), "WaitingValuesKept"));
            Assert.Equal(waiting, await WaitingAsync(w));
            Assert.Equal(before, await StateAsync(w));

            Assert.Equal(2, Int(Report(await MoveAsync(w, "Apply")), "WaitingValuesKept"));

            Assert.Equal(w.TargetProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
            Assert.Equal(waiting, await WaitingAsync(w));

            // Each still hangs on a cell of the document and on the approved month that holds it back.
            Assert.Equal(2, await ScalarAsync($"""
                SELECT COUNT(*) FROM ext.WaitingCellValue x
                  JOIN doc.TableInstance i ON i.PeriodKey = x.PeriodKey AND i.Id = x.TableInstanceId AND i.DocumentId = x.DocumentId AND i.TableDefId = x.TableDefId
                  JOIN wf.ApprovalState a ON a.DocumentId = x.DocumentId AND a.SheetDefId = JSON_VALUE(x.BlockersJson, '$[0].sheetDefId') AND a.PeriodKey = {Jan} AND a.Status = 2
                 WHERE x.DocumentId = {w.DocumentId}
                """));
        }
        finally
        {
            await ExecAsync($"DELETE FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId};");
        }
    }

    /// <summary>
    /// Months move to their own periods, and the column of January is in its own already: the value that waits there goes along. The way
    /// back keeps it too, also with another value since; a value that began to wait after the move may hang on an instance that the way
    /// back deletes, so it is refused.
    /// </summary>
    [Fact]
    public async Task A_value_that_waits_in_its_own_period_moves_with_a_relocated_document_and_comes_back_with_it()
    {
        var w = await ArrangeAsync();
        await WaitAsync(w, "R1", w.MonthColumns[0], "41.5");
        try
        {
            await PreImageAsync(w);
            var waiting = await WaitingAsync(w);
            Assert.Equal(1, Int(Report(await MoveAsync(w, "Apply")), "WaitingValuesKept"));
            Assert.Equal(waiting, await WaitingAsync(w));

            await WaitAsync(w, "R2", w.MonthColumns[0], "42.5");
            Assert.Equal(51839, (await ReverseErrorAsync(w)).Number);
            await ExecAsync($"""
                DELETE FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId} AND RowKey = N'R2';
                UPDATE ext.WaitingCellValue SET Value = N'43.5', LastSeenAt = '2026-11-28' WHERE DocumentId = {w.DocumentId};
                """);
            waiting = await WaitingAsync(w);

            await RunAsync(await ComposeAsync("Reverse", w));

            Assert.Equal(w.SourceProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
            Assert.Equal(waiting, await WaitingAsync(w));
        }
        finally
        {
            await ExecAsync($"DELETE FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId};");
        }
    }

    /// <summary>
    /// The refusal speaks the language of the person who moves: which values wait and where, which approved month holds them and what to do.
    /// MUTATION: take the language of the default instead of the user's in <c>Move-Document.sql</c> - ru and kz are red.
    /// </summary>
    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    [InlineData("kz")]
    public async Task The_refusal_names_the_waiting_values_the_month_that_holds_them_and_the_next_step(string language)
    {
        var w = await ArrangeWaitingAsync();
        await ExecAsync($"""
            DELETE FROM sec.UserPreference WHERE UserId = 1 AND [Key] = 'language';
            INSERT INTO sec.UserPreference (UserId, [Key], ValueJson, UpdatedAt) VALUES (1, 'language', N'"{language}"', SYSUTCDATETIME());
            """);
        try
        {
            var message = (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"))).Message;

            Assert.Contains("waitingValues (", message, StringComparison.Ordinal);
            Assert.Contains(await TextAsync("refused", language, ("count", "2")), message, StringComparison.Ordinal);
            Assert.Contains(await TextAsync("relocated", language), message, StringComparison.Ordinal);
            Assert.Contains(await TextAsync("reopen", language, ("months", $"Air-{language} 2026-01")), message, StringComparison.Ordinal);
            var first = await TextAsync(
                "cell", language, ("sheet", $"Air-{language}"), ("table", $"Flares-{language}"), ("row", "R1"), ("column", $"March-{language}"),
                ("month", "2026-01"), ("value", "41.5"));
            var second = await TextAsync(
                "cell", language, ("sheet", $"Air-{language}"), ("table", $"Flares-{language}"), ("row", "R2"), ("column", $"March-{language}"),
                ("month", "2026-01"), ("value", await TextOfAsync("issues.waiting.empty", language)));
            Assert.Contains(await TextAsync("cells", language, ("cells", $"{first}; {second}")), message, StringComparison.Ordinal);
        }
        finally
        {
            await ExecAsync($"""
                DELETE FROM sec.UserPreference WHERE UserId = 1 AND [Key] = 'language';
                DELETE FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId};
                """);
        }
    }

    /// <summary>The message of SQL Server is short: a long list is cut and says so, and what to do is always whole.</summary>
    [Fact]
    public async Task A_long_list_of_waiting_values_says_how_many_of_them_it_shows()
    {
        var w = await ArrangeWaitingAsync();
        for (var i = 1; i <= 40; i++)
        {
            await WaitAsync(w, $"W{i}", w.MonthColumns[2], new string('9', 200));
        }

        try
        {
            var message = (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"))).Message;

            Assert.Contains("waitingValues (", message, StringComparison.Ordinal);
            Assert.Contains(await TextAsync("refused", "en", ("count", "42")), message, StringComparison.Ordinal);
            Assert.Contains(await TextAsync("reopen", "en", ("months", "Air-en 2026-01")), message, StringComparison.Ordinal);
            Assert.Matches(@"\(The first [1-9]\d? of 42\)\)", message);
        }
        finally
        {
            await ExecAsync($"DELETE FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId};");
        }
    }

    /// <summary>The script has its own English text for a database without the keys; it is the text of the seed.</summary>
    [Fact]
    public async Task The_English_texts_of_the_script_are_those_of_the_seed()
    {
        var move = await File.ReadAllTextAsync(ToolPath("Move-Document.sql"));
        await using var db = Db();
        var texts = await db.Database
            .SqlQuery<string>($"SELECT [Key] + N'|' + Value AS Value FROM sys_ecr.UiString WHERE LanguageCode = N'en' AND [Key] LIKE N'documentMove.waiting.%'")
            .ToListAsync();

        Assert.NotEmpty(texts);
        Assert.All(texts, t =>
        {
            var parts = t.Split('|', 2);
            Assert.Contains($"('{parts[0]}', N'{parts[1].Replace("'", "''", StringComparison.Ordinal)}')", move, StringComparison.Ordinal);
        });
    }

    /// <summary>
    /// A monthly document that keeps all months in the instance of January, and January is approved: in the column of March a value of the
    /// source waits in R1, and in R2 the source clears the cell.
    /// </summary>
    private async Task<World> ArrangeWaitingAsync()
    {
        var w = await ArrangeAsync();
        static string Named(string name) => $$"""{"en":"{{name}}-en","ru":"{{name}}-ru","kz":"{{name}}-kz"}""";
        await ExecAsync($"""
            UPDATE doc.Project SET PeriodKind = {(int)PeriodKind.Monthly} WHERE Id = {w.SourceProjectId};
            UPDATE cfg.SheetDef SET NameL10n = N'{Named("Air")}' WHERE Id = {w.SheetDefId};
            UPDATE cfg.TableDef SET NameL10n = N'{Named("Flares")}' WHERE Id = {w.TableDefId};
            UPDATE cfg.ColumnDef SET HeaderL10n = N'{Named("March")}' WHERE Id = {w.MonthColumns[2]};
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt) VALUES ({w.DocumentId}, {w.SheetDefId}, {Jan}, 2, '2026-11-20');
            """);
        await WaitAsync(w, "R1", w.MonthColumns[2], "41.5");
        await WaitAsync(w, "R2", w.MonthColumns[2], value: null);
        return w;
    }

    private Task WaitAsync(World w, string rowKey, int columnDefId, string? value)
        => ExecAsync($$"""
            DECLARE @blockers nvarchar(max) = N'[{"sheetDefId":{{w.SheetDefId}},"copyId":null,"periods":[{{Jan}}],"shared":false}]';
            INSERT INTO ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason,
                                              BlockersJson, BlockersHash, Since, LastSeenAt)
            VALUES ({{Jan}}, {{w.Instance}}, N'{{rowKey}}', {{columnDefId}}, 1, {{w.DocumentId}}, {{w.TableDefId}},
                    {{(value is null ? "NULL" : $"N'{value}'")}}, 1, @blockers, CAST(HASHBYTES('SHA2_256', @blockers) AS binary(32)), '2026-11-26', '2026-11-26');
            """);

    private Task<long> WaitingAsync(World w)
        => ScalarAsync($"""
            SELECT ISNULL(SUM(CAST(CHECKSUM(PeriodKey, TableInstanceId, RowKey, ColumnDefId, Value, BlockersJson, Since, LastSeenAt, LeftAt, LeftByUserId, CAST(RowVersion AS binary(8))) AS bigint)), 0)
                   + 1000000 * COUNT(*)
              FROM ext.WaitingCellValue WHERE DocumentId = {w.DocumentId}
            """);

    private async Task<string> TextAsync(string name, string language, params (string Name, string Value)[] values)
        => values.Aggregate(
            await TextOfAsync($"documentMove.waiting.{name}", language),
            (text, v) => text.Replace($"{{{v.Name}}}", v.Value, StringComparison.Ordinal));

    private async Task<string> TextOfAsync(string key, string language)
    {
        await using var db = Db();
        return Assert.Single(await db.Database
            .SqlQuery<string>($"SELECT Value FROM sys_ecr.UiString WHERE [Key] = {key} AND LanguageCode = {language}")
            .ToListAsync());
    }

    [Fact]
    public async Task Конфлікт_Q17_відмовляє_і_нічого_не_змінює()
    {
        // Окремий екземпляр 202603 документа з ІНШИМ значенням M3, ніж січнева копія: Q-17 — конфлікт, перенесення — ні.
        var w = await ArrangeAsync();
        await ExtraInstanceAsync(w, 202603, w.MonthColumns[2], 99m);
        var before = await StateAsync(w);

        var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"));

        Assert.Equal(51811, error.Number);
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact]
    public async Task Невласна_копія_що_відрізняється_від_власника_відмовляє()
    {
        // Власник березня є, але його рядок видалено: Q-17 туди не пише, а січнева копія M3 лишилась би — 51812.
        var w = await ArrangeAsync();
        await ExtraInstanceAsync(w, 202603, w.MonthColumns[0], 1m);
        await ExecAsync($"UPDATE r SET IsDeleted = 1 FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {w.DocumentId} AND r.PeriodKey = 202603;");
        var before = await StateAsync(w);

        Assert.Equal(51812, (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"))).Number);
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact]
    public async Task Apply_відмовляє_коли_документ_змінився_після_pre_image_або_зайнятий_правкою()
    {
        // Огляд M-1: (a) переноситься лише стан pre-image; (b) замки продукту (SheetEditGate) — ті самі імена.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        await ExecAsync($"UPDATE doc.CellValue SET ValueNumeric = ValueNumeric + 1 WHERE PeriodKey = {Jan} AND TableRowId = {w.Rows[0]} AND ColumnDefId = {w.MonthColumns[1]};");
        Assert.Equal(51816, (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"))).Number);

        var busy = await ArrangeAsync();
        await PreImageAsync(busy);
        await using var holder = new SqlConnection(sql.ConnectionString);
        await holder.OpenAsync();
        await using var tx = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var cmd = holder.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"EXEC sp_getapplock @Resource = N'{SheetEditGate.StructureResourceOf(busy.DocumentId)}', @LockMode = 'Shared', @LockOwner = 'Transaction';";
            await cmd.ExecuteNonQueryAsync();
        }

        Assert.Equal(51819, (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(busy, "Apply", lockTimeoutMs: 500))).Number);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Apply_без_причини_і_скрипт_без_обгортки_відмовляють()
    {
        var w = await ArrangeAsync();

        Assert.Equal(51806, (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply", reason: ""))).Number);

        var raw = await File.ReadAllTextAsync(ToolPath("Move-Document.sql"));
        Assert.Equal(51803, (await Assert.ThrowsAsync<SqlException>(() => RunAsync(raw))).Number);
    }

    [Fact]
    public async Task Паритет_склад_HSE400_для_Land_і_результати_Land_до_й_після_перенесення_однакові()
    {
        var w = await ArrangeAsync();
        var compositionBefore = await CompositionAsync(w);
        var landBefore = await LandChecksumAsync(w);
        Assert.Contains(compositionBefore, r => r.Value == FValue(5));   // F_ з прогону видно

        await MoveAsync(w, "Apply");

        Assert.Equal(compositionBefore, await CompositionAsync(w));
        Assert.Equal(landBefore, await LandChecksumAsync(w));

        // Контроль необхідності переключення прогонів: прогін, лишений на старому проєкті, ховає F_ від читання.
        await ExecAsync($"UPDATE calc.CalculationRun SET ProjectId = {w.SourceProjectId} WHERE DocumentId = {w.DocumentId};");
        Assert.DoesNotContain(await CompositionAsync(w), r => r.Value == FValue(5));
        await ExecAsync($"UPDATE calc.CalculationRun SET ProjectId = {w.TargetProjectId} WHERE DocumentId = {w.DocumentId};");
    }

    [Fact]
    public async Task Reverse_після_перерахунку_й_reopen_повертає_документ_як_у_pre_image()
    {
        var w = await ArrangeAsync();
        var preImage = $"EcrMovePre_{w.Correlation}";
        try
        {
            var manifest = await PreImageAsync(w);
            Assert.Equal(w.DocumentId, Convert.ToInt64(manifest.Tables[0].Rows[0]["DocumentId"], CultureInfo.InvariantCulture));
            var before = await StateAsync(w);
            var statusBefore = await RunStatusAsync(w);
            var compositionBefore = await CompositionAsync(w);

            await MoveAsync(w, "Apply");

            // W-5 після перенесення: прогін 202603 з результатом, document reopen 202601, D-560 прибрав старий прогін.
            await PostMoveRecalcAsync(w);
            Assert.NotEqual(before, await StateAsync(w));

            var preview = await RunAsync(await ComposeAsync("ReversePreview", w));
            Assert.Equal("Preview", preview.Tables[^1].Rows[0]["ReverseReport"]);
            Assert.NotEqual(before, await StateAsync(w));

            var reverse = (await RunAsync(await ComposeAsync("Reverse", w))).Tables[^1].Rows[0];
            Assert.Equal(1, Convert.ToInt32(reverse["DeletedRuns"], CultureInfo.InvariantCulture));
            Assert.Equal(1, Convert.ToInt32(reverse["RestoredRuns"], CultureInfo.InvariantCulture));
            Assert.Equal(1, Convert.ToInt32(reverse["DeletedReopens"], CultureInfo.InvariantCulture));
            Assert.Equal(before, await StateAsync(w));
            Assert.Equal(statusBefore, await RunStatusAsync(w));            // огляд M-7: статус прогону
            Assert.Equal(compositionBefore, await CompositionAsync(w));     // і склад, який читає Land

            // Після Reverse документ знову переноситься; погодження після перенесення — Reverse відмовляє (51839).
            await MoveAsync(w, "Apply");
            await using (var db = Db())
            {
                db.ApprovalStates.Add(new Ecr.Domain.Entities.Workflow.ApprovalState(w.DocumentId, w.SheetDefId, 202611));
                await db.SaveChangesAsync();
            }

            Assert.Equal(51839, (await Assert.ThrowsAsync<SqlException>(async () => await RunAsync(await ComposeAsync("Reverse", w)))).Number);
        }
        finally
        {
            await ExecAsync($"IF DB_ID(N'{preImage}') IS NOT NULL BEGIN ALTER DATABASE [{preImage}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{preImage}]; END", master: true);
        }
    }

    [Fact]
    public async Task Reverse_відмовляє_коли_є_правки_після_перенесення_і_AcceptLoss_потребує_причини_й_числа_з_ReversePreview()
    {
        // AC-24/AC-31: справжні правки людини після Apply (комірка змінена, комірка додана, рядок видалено) — 3 втрати.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        await MoveAsync(w, "Apply");
        var row = await RowAsync(w, 202603, 0);
        await ExecAsync($"""
            UPDATE doc.CellValue SET ValueNumeric = 777 WHERE PeriodKey = 202603 AND TableRowId = {row} AND ColumnDefId = {w.MonthColumns[2]};
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES (202603, {row}, {w.MonthColumns[11]}, {w.TableDefId}, 12, 0, 0);
            UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = 202605 AND Id = {await RowAsync(w, 202605, 1)};
            """);

        // ReversePreview показує втрати числом і переліком; нічого не змінює.
        var preview = await RunAsync(await ComposeAsync("ReversePreview", w));
        Assert.Equal(3, Int(preview.Tables[^1].Rows[0], "LostChanges"));
        Assert.Equal("cellAdded 1, cellChanged 1, rowChanged 1", preview.Tables[^1].Rows[0]["LostKinds"]);
        Assert.Contains("REFUSES", (string)preview.Tables[^1].Rows[0]["Verdict"], StringComparison.Ordinal);
        Assert.Equal(3, preview.Tables.Cast<DataTable>().Single(t => t.Columns.Contains("ReverseLoss")).Rows.Count);

        var refused = await ReverseErrorAsync(w);
        Assert.Equal(51840, refused.Number);
        Assert.Contains("3 change(s)", refused.Message, StringComparison.Ordinal);
        Assert.Contains("cellChanged 202603", refused.Message, StringComparison.Ordinal);

        // Свідома згода без причини, без числа чи з іншим числом — відмова; правки людини на місці.
        Assert.Equal(51841, (await ReverseErrorAsync(w, "short", 3)).Number);
        Assert.Equal(51843, (await ReverseErrorAsync(w, "b14 test: accept loss of three edits")).Number);
        Assert.Equal(51843, (await ReverseErrorAsync(w, "b14 test: accept loss of three edits", 2)).Number);
        Assert.Equal(w.TargetProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
        Assert.Equal(777, await CellAsync(w, 202603, 0, 2));

        var reverse = (await RunAsync(await ComposeAsync("Reverse", w, reverseReason: "b14 test: accept loss of three edits", expectedLost: 3))).Tables[^1].Rows[0];
        Assert.Equal("Apply", reverse["ReverseReport"]);
        Assert.Equal(3, Int(reverse, "LostChanges"));
        Assert.Equal(w.SourceProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.SecurityEvent WHERE EventType = N'DocumentMoveReversed' AND CorrelationId = N'{w.Correlation}' "
            + "AND JSON_VALUE(DetailsJson, '$.acceptLoss') = N'true' AND JSON_VALUE(DetailsJson, '$.lostChanges') = N'3' "
            + "AND JSON_VALUE(DetailsJson, '$.acceptLossReason') = N'b14 test: accept loss of three edits'"));
    }

    [Fact]
    public async Task Reverse_відмовляє_51842_для_неперенесеного_і_вже_поверненого_документа()
    {
        // AC-27: pre-image знято, Apply не було, людина працює далі — Reverse не чіпає її правки.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        await EditCellAsync(w, Jan, 0, 0, 555m);

        foreach (var mode in new[] { "ReversePreview", "Reverse" })
        {
            var script = await ComposeAsync(mode, w);
            Assert.Equal(51842, (await Assert.ThrowsAsync<SqlException>(() => RunAsync(script))).Number);
        }

        Assert.Equal(555m, await CellAsync(w, Jan, 0, 0));

        // Уже повернений: подія перенесення в журналі лишилась, але останній рух — відкат.
        var back = await ArrangeAsync();
        await PreImageAsync(back);
        await MoveAsync(back, "Apply");
        await RunAsync(await ComposeAsync("Reverse", back));
        await EditCellAsync(back, Jan, 0, 0, 556m);

        Assert.Equal(51842, (await ReverseErrorAsync(back)).Number);
        Assert.Equal(51842, (await ReverseErrorAsync(back, "b14 test: accept loss does not matter", 0)).Number);
        Assert.Equal(556m, await CellAsync(back, Jan, 0, 0));

        // Перенесений ІНШИМ CorrelationId: останній рух документа — не Apply цього pre-image.
        var other = await ArrangeAsync();
        await PreImageAsync(other);
        await MoveAsync(other, "Apply");
        await RunAsync(await ComposeAsync("Reverse", other));
        var second = other with { Correlation = other.Correlation + "-2" };
        await PreImageAsync(second);
        await MoveAsync(second, "Apply");

        Assert.Equal(51842, (await ReverseErrorAsync(other)).Number);
        Assert.Equal(other.TargetProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {other.DocumentId}"));
    }

    [Theory]
    [InlineData("cellChanged", 51840)]
    [InlineData("cellCleared", 51840)]
    [InlineData("cellRemoved", 51840)]
    [InlineData("rowAdded", 51840)]
    [InlineData("rowSoftDeleted", 51840)]
    [InlineData("rowRemoved", 51840)]
    [InlineData("emptyRowRemoved", 51840)]
    [InlineData("instanceRemoved", 51840)]
    [InlineData("styleAdded", 51840)]
    [InlineData("styleChanged", 51840)]
    [InlineData("styleRemoved", 51840)]
    [InlineData("overrideAdded", 51840)]
    [InlineData("overrideChanged", 51840)]
    [InlineData("overrideRemoved", 51840)]
    [InlineData("reopen", 51840)]
    [InlineData("sheetCopy", 51839)]
    [InlineData("approval", 51839)]
    [InlineData("assignment", 51839)]
    [InlineData("assignmentRecipient", 51839)]
    [InlineData("discussion", 51839)]
    [InlineData("discussionSheetCode", 51839)]
    [InlineData("rowLock", 51839)]
    public async Task Reverse_бачить_кожен_вид_правки_після_перенесення_і_нічого_не_затирає(string path, int expected)
    {
        // AC-28: справжня зміна рядка/комірки/стилю… без жодного запису аудиту: порівнюється стан, а не журнал.
        var w = await ArrangeAsync();
        await BeforeMoveAsync(w, path);
        await PreImageAsync(w);
        await MoveAsync(w, "Apply");
        await UserChangeAsync(w, path, path is "overrideChanged" or "overrideRemoved" ? Jan : 202603);
        var changed = await FingerprintAsync(w);

        var error = await ReverseErrorAsync(w);

        Assert.Equal(expected, error.Number);
        Assert.Equal(changed, await FingerprintAsync(w));
    }

    [Theory]
    [InlineData("rowSoftDeleted")]
    [InlineData("rowAdded")]
    [InlineData("styleAdded")]
    [InlineData("overrideAdded")]
    [InlineData("reopen")]
    public async Task Apply_відмовляє_51816_коли_між_pre_image_і_Apply_змінилось_те_що_поверне_Reverse(string path)
    {
        // AC-28: інакше зміна увійшла б у післяпереносний стан, а Reverse мовчки повернув би pre-image.
        // Рядок, стиль, ручне значення, reopen контрольної суми комірок не змінюють.
        var w = await ArrangeAsync(layout: TableLayoutKind.PerPeriodInstance);
        await PreImageAsync(w);
        await UserChangeAsync(w, path, Jan);
        var before = await FingerprintAsync(w);

        Assert.Equal(51816, (await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"))).Number);
        Assert.Equal(before, await FingerprintAsync(w));
    }

    [Fact]
    public async Task Reverse_бачить_правку_що_почалась_до_перенесення_а_записалась_після()
    {
        // AC-29: PATCH бере ChangedAt ДО очікування замка — правка з ранішим часом комітиться після перенесення.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        var startedAt = (DateTime)(await RunAsync("SELECT CONVERT(datetime2(3), SYSUTCDATETIME());")).Tables[0].Rows[0][0];
        await Task.Delay(50);
        await MoveAsync(w, "Apply");
        await EditCellAsync(w, 202603, 0, 2, 888m);
        await AuditAsync(w, 202603, await RowAsync(w, 202603, 0), w.MonthColumns[2], "UserEdit", "late-commit", startedAt);
        Assert.Equal(1, await ScalarAsync(
            $"SELECT COUNT(*) FROM aud.CellChange c WHERE c.CorrelationId = N'late-commit' AND c.DocumentId = {w.DocumentId} AND c.ChangedAt < "
            + $"(SELECT MAX(e.ChangedAt) FROM aud.SecurityEvent e WHERE e.EventType = N'DocumentMovedToProject' AND e.CorrelationId = N'{w.Correlation}')"));

        Assert.Equal(51840, (await ReverseErrorAsync(w)).Number);
        Assert.Equal(888m, await CellAsync(w, 202603, 0, 2));
    }

    [Fact]
    public async Task Reverse_не_рахує_втратою_вихід_перерахунку_й_системні_рядки()
    {
        // AC-30: W-5 пише обчислені комірки й події помилок (Recalculation, CalcError, CalcErrorResolved); читання грудня
        // створює екземпляр із дзеркалом рядка якоря; W-5 reopen — за своєю причиною. Нічого з цього не втрата.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        var before = await StateAsync(w);
        await MoveAsync(w, "Apply");
        var row = await RowAsync(w, 202603, 0);
        await ExtraInstanceAsync(w, 202612, w.MonthColumns[11], 5m, isCalculated: true);
        await ExecAsync($"""
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES (202603, {row}, {w.MonthColumns[11]}, {w.TableDefId}, 3, 1, 0);
            UPDATE doc.CellValue SET ValueNumeric = 4, IsCalculated = 1 WHERE PeriodKey = 202603 AND TableRowId = {row} AND ColumnDefId = {w.MonthColumns[2]};
            INSERT doc.DocumentPeriodReopen (DocumentId, PeriodKey, OpenUntil, Reason, OpenedByUserId, OpenedAt)
            VALUES ({w.DocumentId}, {Jan}, DATEADD(day, 1, SYSUTCDATETIME()), N'b14 move: recalc HSE400 by month', 1, SYSUTCDATETIME());
            """);
        foreach (var origin in new[] { "Recalculation", "CalcError", "CalcErrorResolved" })
        {
            await AuditAsync(w, 202603, row, w.MonthColumns[2], origin, "w5-recalc");
        }

        Assert.Equal(0, Int((await RunAsync(await ComposeAsync("ReversePreview", w))).Tables[^1].Rows[0], "LostChanges"));

        // Та сама комірка, але її вводила людина після перенесення — це вже втрата.
        await AuditAsync(w, 202603, row, w.MonthColumns[2], "UserEdit", "user");
        Assert.Equal("cellRemoved 1", (await RunAsync(await ComposeAsync("ReversePreview", w))).Tables[^1].Rows[0]["LostKinds"]);

        await RunAsync(await ComposeAsync("Reverse", w, reverseReason: "b14 test: one user edit", expectedLost: 1));
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact]
    public async Task Reverse_правка_й_повернення_W6_не_втрата()
    {
        // AC-31: перевірка W-6 «правка комірки й повернення» не робить AcceptLoss рутиною.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        var before = await StateAsync(w);
        await MoveAsync(w, "Apply");
        var was = await CellAsync(w, 202603, 0, 2);
        foreach (var value in new[] { 999m, was })
        {
            await EditCellAsync(w, 202603, 0, 2, value);
            await AuditAsync(w, 202603, await RowAsync(w, 202603, 0), w.MonthColumns[2], "UserEdit", "w6");
        }

        var reverse = (await RunAsync(await ComposeAsync("Reverse", w))).Tables[^1].Rows[0];

        Assert.Equal(0, Int(reverse, "LostChanges"));
        Assert.Equal(before, await StateAsync(w));
    }

    [Fact]
    public async Task Reverse_не_SysAdmin_отримує_51817_і_нічого_не_змінюється()
    {
        // AC-32: роль перевіряє SQL і в Reverse (README обіцяє для всіх команд).
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        await MoveAsync(w, "Apply");
        var plainUser = await PlainUserAsync();
        var before = await FingerprintAsync(w);

        foreach (var mode in new[] { "ReversePreview", "Reverse" })
        {
            var script = await ComposeAsync(mode, w, userId: plainUser);
            Assert.Equal(51817, (await Assert.ThrowsAsync<SqlException>(() => RunAsync(script))).Number);
        }

        Assert.Equal(before, await FingerprintAsync(w));
    }

    [Fact]
    public async Task Ліміт_документів_шаблону_NULL_вимикає_і_документ_на_проєкт_а_значення_діє()
    {
        // AC-25 (огляд LOW 4, Move-Document.sql T3-4): коли колонка cfg.Template.MaxDocumentsPerProject уже є, вона заміняє
        // булевий SingleDocumentPerProject. NULL = «без ліміту» (AC-5: ліміт вмикає access-owner 3b ПІСЛЯ перенесення) —
        // перенесення в проєкт, де вже є документ цього шаблону, дозволене; значення 1 — відмова documentLimit.
        var addedColumn = await ScalarAsync("SELECT CASE WHEN COL_LENGTH(N'cfg.Template', N'MaxDocumentsPerProject') IS NULL THEN 1 ELSE 0 END") == 1;
        if (addedColumn)
        {
            await ExecAsync("ALTER TABLE cfg.Template ADD MaxDocumentsPerProject int NULL;");
        }

        try
        {
            var open = await ArrangeAsync();
            await BreakAsync(open, "singleDocument");   // у цілі вже є документ шаблону, SingleDocumentPerProject = 1
            await ExecAsync($"UPDATE cfg.Template SET MaxDocumentsPerProject = NULL WHERE Id = {open.TemplateId};");

            var report = Report(await MoveAsync(open, "Apply"));

            Assert.Equal(1, Int(report, "RunsRekeyed"));
            Assert.Equal(open.TargetProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {open.DocumentId}"));

            var limited = await ArrangeAsync();
            await BreakAsync(limited, "singleDocument");
            await ExecAsync($"UPDATE cfg.Template SET MaxDocumentsPerProject = 1 WHERE Id = {limited.TemplateId};");

            var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(limited, "Apply"));
            Assert.Equal(51810, error.Number);
            Assert.Contains("documentLimit", error.Message, StringComparison.Ordinal);
            Assert.Equal(limited.SourceProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {limited.DocumentId}"));
        }
        finally
        {
            // Колонку скидаємо лише якщо її додав цей тест: з міграцією AccessOwnerFoundation (d0d13b5a7) вона вже є
            // (NULL там теж «без ліміту», CK >= 1); шаблони тесту одноразові, наявні дані не чіпаємо.
            if (addedColumn)
            {
                await ExecAsync("ALTER TABLE cfg.Template DROP COLUMN MaxDocumentsPerProject;");
            }
        }
    }

    [Fact]
    public async Task Не_SysAdmin_отримує_51817_і_нічого_не_змінюється()
    {
        // AC-26 (огляд LOW 5, огляд M-5): SQL перевіряє роль SystemAdministrator сам, а не лише обгортка.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        var plainUser = await PlainUserAsync();
        var before = await StateAsync(w);
        foreach (var mode in new[] { "Preview", "Apply" })
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, mode, userId: plainUser));
            Assert.Equal(51817, error.Number);
        }

        Assert.Equal(before, await StateAsync(w));
        Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM aud.SecurityEvent WHERE CorrelationId = N'{w.Correlation}'"));
    }

    [Fact]
    public async Task Документ_екземпляр_на_період_переноситься_без_зміни_комірок()
    {
        // HSE401 93: таблиця «екземпляр на період», усі дані в 202601 — переноситься лише ключ проєкту і прогони.
        var w = await ArrangeAsync(layout: TableLayoutKind.PerPeriodInstance);
        var before = await CellChecksumAsync(w);

        var report = Report(await MoveAsync(w, "Apply"));

        Assert.Equal(0, Int(report, "Q17CopiesWritten"));
        Assert.Equal(0, Int(report, "NonOwnerCopiesRemoved"));
        Assert.Equal(report["ChecksumBefore"], report["ChecksumAfter"]);
        Assert.Equal(before, await CellChecksumAsync(w));
    }

    [Fact]
    public async Task Статуси_рядків_прогонів_переносяться_й_повертаються_Reverse()
    {
        // AC-42: calc.CalculationRowStatus (R3RowCalculationStatus) з'являється після першого перерахунку.
        var w = await ArrangeAsync();
        await RowStatusAsync(w, w.RunId, "R1", 1);
        await RowStatusAsync(w, w.RunId, "R2", 2);
        await PreImageAsync(w);
        var before = await StateAsync(w);
        var statuses = await RowStatusesAsync(w);

        await MoveAsync(w, "Apply");
        Assert.Equal(statuses, await RowStatusesAsync(w));   // їдуть за прогоном без змін

        // W-5: D-560 прибрав прогін pre-image зі статусами, новий прогін має свої.
        await PostMoveRecalcAsync(w);
        var newRun = await ScalarAsync($"SELECT MAX(Id) FROM calc.CalculationRun WHERE DocumentId = {w.DocumentId}");
        await RowStatusAsync(w, newRun, "R1", 1);
        Assert.NotEqual(statuses, await RowStatusesAsync(w));

        await RunAsync(await ComposeAsync("Reverse", w));

        Assert.Equal(before, await StateAsync(w));
        Assert.Equal(statuses, await RowStatusesAsync(w));
    }

    [Theory]
    [InlineData("grant", false)]
    [InlineData("scopedToTarget", false)]
    [InlineData("narrowedToTarget", false)]
    [InlineData("validToToday", false)]
    [InlineData("inactiveRoleDeny", false)]
    [InlineData("none", true)]
    [InlineData("readOnly", true)]
    [InlineData("scopedToOther", true)]
    [InlineData("brokenScope", true)]
    [InlineData("expired", true)]
    [InlineData("deny", true)]
    [InlineData("inactive", true)]
    public async Task Ціль_у_режимі_власника_вимагає_ролі_власника_а_передачі_їдуть_за_документом(string access, bool refused)
    {
        // AC-42/AC-43 (AccessOwnerFoundation): рольові гранти діють лише у власних документах — власник без рівня Write
        // лишив би документ нічиїм. Область призначення — як AccessProfile.MayOwnDocumentsIn.
        var w = await ArrangeAsync();
        await BeforeMoveAsync(w, "assignment");
        var owner = await OwnerAsync(w, access);
        await ExecAsync($"UPDATE doc.Project SET DocumentAccessMode = 1 WHERE Id = {w.TargetProjectId};");

        var before = await FingerprintAsync(w);
        if (refused)
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"));
            Assert.Equal(51810, error.Number);
            Assert.Contains("ownerAccess", error.Message, StringComparison.Ordinal);
            Assert.Equal(before, await FingerprintAsync(w));
            return;
        }

        var report = Report(await MoveAsync(w, "Apply"));

        Assert.Equal(1, Int(report, "ToAccessMode"));
        Assert.Equal(access == "inactiveRoleDeny", report["OwnerWarning"] is string s && s.Contains("INACTIVE role", StringComparison.Ordinal));
        Assert.Equal(owner, await ScalarAsync($"SELECT CreatedByUserId FROM doc.Document WHERE Id = {w.DocumentId}"));
        Assert.Equal(1, await ScalarAsync($"SELECT COUNT(*) FROM doc.EditAssignment a JOIN doc.EditAssignmentRecipient r ON r.AssignmentId = a.Id WHERE a.DocumentId = {w.DocumentId}"));
    }

    [Theory]
    [InlineData("grant", false)]
    [InlineData("none", true)]
    [InlineData("readOnly", true)]
    public async Task Ціль_Legacy_не_відмовляє_але_попереджає_про_власника(string access, bool warned)
    {
        // AC-43: план — перенос, ПОТІМ режим власника; проблему видно вже в Preview.
        var w = await ArrangeAsync();
        var owner = await OwnerAsync(w, access);

        foreach (var mode in new[] { "Preview", "Apply" })
        {
            var report = Report(await MoveAsync(w, mode));

            Assert.Equal(0, Int(report, "ToAccessMode"));
            Assert.Equal(owner, Int(report, "OwnerUserId"));
            Assert.Equal(warned, report["OwnerWarning"] is string);
        }
    }

    [Theory]
    [InlineData("jobsRunning")]
    [InlineData("pendingDelayed")]
    public async Task Reverse_відмовляє_коли_черга_не_порожня(string blocker)
    {
        // AC-43: перерахунок, що йде чи чекає, дописав би в повернутий документ.
        var w = await ArrangeAsync();
        await PreImageAsync(w);
        var before = await StateAsync(w);
        await MoveAsync(w, "Apply");
        var moved = await FingerprintAsync(w);
        await BreakAsync(w, blocker);
        try
        {
            foreach (var mode in new[] { "ReversePreview", "Reverse" })
            {
                var script = await ComposeAsync(mode, w);
                var error = await Assert.ThrowsAsync<SqlException>(() => RunAsync(script));
                Assert.Equal(51810, error.Number);
                Assert.Contains(blocker, error.Message, StringComparison.Ordinal);
                Assert.Contains($"b14move-{w.Correlation}", error.Message, StringComparison.Ordinal);
            }

            Assert.Equal(moved, await FingerprintAsync(w));
        }
        finally
        {
            await ExecAsync("DELETE FROM itg.JobProgress WHERE JobId LIKE N'b14move-%'; DELETE FROM itg.PendingDelayedJob WHERE JobId LIKE N'b14move-%';");
        }

        await RunAsync(await ComposeAsync("Reverse", w));   // черга порожня — Reverse іде
        Assert.Equal(before, await StateAsync(w));
    }

    /// <summary>Новий власник документа з роллю в цілі за сценарієм <paramref name="access"/>.</summary>
    private async Task<int> OwnerAsync(World w, string access)
    {
        var owner = await PlainUserAsync();
        var role = $"MV{w.Correlation}";
        var scope = access switch
        {
            "scopedToTarget" => $"N'{{\"projects\":[{w.TargetProjectId}]}}'",
            "narrowedToTarget" => $"N'{{\"projects\":[{w.TargetProjectId}],\"sheets\":[\"F1\"]}}'",
            "scopedToOther" => $"N'{{\"projects\":[{w.SourceProjectId}]}}'",
            "brokenScope" => "N'{}'",
            _ => "NULL",
        };
        var validTo = access switch { "expired" => "'2020-01-01'", "validToToday" => "CONVERT(date, SYSUTCDATETIME())", _ => "NULL" };
        await ExecAsync($"""
            UPDATE doc.Document SET CreatedByUserId = {owner} WHERE Id = {w.DocumentId};
            INSERT sec.Role (Code, NameL10n) VALUES (N'{role}', N'{Json("en", role)}');
            DECLARE @role int = SCOPE_IDENTITY();
            INSERT sec.ResourceGrant (RoleId, ResourceKind, ResourceId, Level, IsDeny) VALUES (@role, 0, {w.TargetProjectId}, {(access == "readOnly" ? 1 : 2)}, 0);
            """);
        if (access != "none")
        {
            await ExecAsync($"INSERT sec.RoleAssignment (RoleId, UserId, ScopeJson, ValidTo) SELECT Id, {owner}, {scope}, {validTo} FROM sec.Role WHERE Code = N'{role}';");
        }

        if (access is "deny" or "inactiveRoleDeny")
        {
            await ExecAsync($"""
                INSERT sec.Role (Code, NameL10n, IsActive) VALUES (N'{role}D', N'{Json("en", role)}', {(access == "deny" ? 1 : 0)});
                DECLARE @deny int = SCOPE_IDENTITY();
                INSERT sec.ResourceGrant (RoleId, ResourceKind, ResourceId, Level, IsDeny) VALUES (@deny, 0, {w.TargetProjectId}, 0, 1);
                INSERT sec.RoleAssignment (RoleId, UserId) VALUES (@deny, {owner});
                """);
        }

        if (access == "inactive")
        {
            await ExecAsync($"UPDATE sec.[User] SET IsActive = 0 WHERE Id = {owner};");
        }

        return owner;
    }

    [Theory]
    [InlineData("readerInSource", true)]
    [InlineData("readerInTarget", false)]
    [InlineData("ownSourceInSource", true)]
    [InlineData("ownSourceInTarget", true)]
    [InlineData("ownSourceNowhere", false)]
    public async Task Пряме_посилання_на_документ_шаблону_не_змінює_джерело_мовчки(string path, bool refused)
    {
        // AC-42 (Hse400DirectReference): посилання знаходить документ шаблону лише у проєкті читача.
        var w = await ArrangeAsync();
        if (path is "readerInSource" or "readerInTarget")
        {
            // Читач — окремий документ іншого шаблону з екземпляром; його формула посилається на шаблон, що переноситься.
            var reader = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(Jan, columnCount: 1, rowCount: 1);
            await ExecAsync($"UPDATE doc.Document SET TemplateId = {reader.TemplateId}, ProjectId = {(path == "readerInSource" ? w.SourceProjectId : w.TargetProjectId)}, BusinessKey = N'READER-{w.Correlation}' WHERE Id = {reader.DocumentId};");
            await DirectReferenceAsync(reader.TableDefId, reader.ColumnDefIds[0], w.TemplateId);
        }
        else
        {
            var provider = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(Jan, columnCount: 1, rowCount: 1);
            await DirectReferenceAsync(w.TableDefId, w.MonthColumns[0], provider.TemplateId);
            if (path != "ownSourceNowhere")
            {
                await ExecAsync($"UPDATE doc.Document SET TemplateId = {provider.TemplateId}, ProjectId = {(path == "ownSourceInSource" ? w.SourceProjectId : w.TargetProjectId)}, BusinessKey = N'PROV-{w.Correlation}' WHERE Id = {provider.DocumentId};");
            }
        }

        if (refused)
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => MoveAsync(w, "Apply"));
            Assert.Equal(51810, error.Number);
            Assert.Contains("directReference", error.Message, StringComparison.Ordinal);
            Assert.Equal(w.SourceProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
            return;
        }

        await MoveAsync(w, "Apply");
        Assert.Equal(w.TargetProjectId, await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"));
    }

    /// <summary>
    /// AC-42: що Move/PreImage/Reverse роблять з кожною таблицею, прив'язаною до документа. Нова таблиця зі стовпцем
    /// DocumentId/TableInstanceId/TableRowId/CalculationRunId (чи FK на таку) — червоний тест, доки її тут не класифіковано.
    /// </summary>
    private static readonly Dictionary<string, string> TableClasses = new(StringComparer.Ordinal)
    {
        // повертає Reverse з pre-image (звіряється зі станом після перенесення або це вихід розрахунку)
        ["doc.TableInstance"] = "Restored", ["doc.TableRow"] = "Restored", ["doc.CellValue"] = "Restored", ["doc.CellStyle"] = "Restored",
        ["doc.CellFormulaOverride"] = "Restored", ["calc.CalculationRun"] = "Restored", ["calc.CalculationResult"] = "Restored",
        ["calc.CalculationStep"] = "Restored", ["calc.CalculationInput"] = "Restored", ["calc.CalculationIssue"] = "Restored",
        ["calc.CalculationRowStatus"] = "Restored", ["calc.FormulaError"] = "Restored", ["doc.DocumentPeriodReopen"] = "Restored",

        // Reverse не чіпає, але відмовляє, якщо змінилось після перенесення
        ["wf.ApprovalState"] = "Compared", ["wf.ApprovalEvent"] = "Compared", ["doc.EditAssignment"] = "Compared",
        ["doc.EditAssignmentRecipient"] = "Compared", ["doc.RowLock"] = "Compared", ["doc.CellPermitPart"] = "Compared",
        ["doc.PermitSegment"] = "Compared", ["doc.TableDiscussion"] = "Compared", ["doc.TableDiscussionMessage"] = "Compared",
        ["doc.TableDiscussionMention"] = "Compared", ["doc.DocumentSheet"] = "Compared", ["calc.SubmissionSnapshot"] = "Compared",
        ["ext.SourceEventLink"] = "Counted", ["ext.RowWindowValue"] = "Counted",
        // ✎ D-603: значення PI комірок — за екземпляром, як ext.RowWindowValue (документ їх несе, синк перезгортає).
        ["ext.CellSourceValue"] = "Counted",
        // fx-held-back-values: the lines go with the document unchanged; the way back compares which cells wait.
        ["ext.WaitingCellValue"] = "Counted",

        // їде за документом, ні Move, ні Reverse не пишуть: шапка, індекс пошуку, позначка читання, результат перевірки, журнали
        // integ-recalc-coalesce: позначка «змінено під час перерахунку» — ключ DocumentId; Move відмовляє при живих задачах, тож
        // позначка лишається лише від упалого процесу, і прибиральник доробляє перерахунок документа вже в цільовому проєкті.
        ["doc.DocumentHeaderValue"] = "Follows", ["doc.DocumentIndexValue"] = "Follows", ["doc.TableDiscussionRead"] = "Follows",
        // R4: hidden rows of an approved month hang on the approval and the row, both keep their ids; empty until part 3 writes them.
        ["wf.ApprovedHiddenRow"] = "Follows",
        // F384: an entry of the project left behind gives nothing in the new one (the right asks for the project), so the choice may go along.
        ["doc.OwnerStandInDocument"] = "Follows",
        // Late columns hang on the approval and the column; the move between projects keeps the template version, so both ids stay.
        ["wf.ApprovedLateColumn"] = "Follows",
        ["wf.ValidationResult"] = "Follows", ["ext.SourceEventMap"] = "Follows", ["ext.SourceEventFieldMap"] = "Follows", ["ext.SourceEventValueMap"] = "Follows",
        ["doc.SheetPeriodWaiver"] = "Follows", ["itg.JobProgress"] = "Follows", ["itg.JobRunHistory"] = "Follows", ["itg.DocumentRecalcMark"] = "Follows", ["aud.CellChange"] = "Follows", ["aud.RowChange"] = "Follows",

        // архів незмінний (B69): будь-який рядок документа — відмова перенесення
        ["arc.AuditCellChange"] = "Archive", ["arc.CalculationResult"] = "Archive", ["arc.CalculationStep"] = "Archive",
        ["arc.CellChange"] = "Archive", ["arc.CellPermitPart"] = "Archive", ["arc.TableInstance"] = "Archive",
        ["arc.CellFormulaOverride"] = "Archive", ["arc.TableRow"] = "Archive", ["arc.CellStyle"] = "Archive", ["arc.CellValue"] = "Archive", ["arc.CalcSnapshotRun"] = "Archive",
    };

    /// <summary>Класифіковані таблиці без жодного зі сканованих стовпців: прив'язані лише через FK, у переліку Move їх немає.</summary>
    private static readonly HashSet<string> ChildOnly = new(StringComparer.Ordinal) { "doc.EditAssignmentRecipient", "ext.SourceEventFieldMap", "ext.SourceEventValueMap", "wf.ApprovedLateColumn" };

    [Fact]
    public async Task Кожна_таблиця_прив_язана_до_документа_чи_проєкту_класифікована()
    {
        var move = await File.ReadAllTextAsync(ToolPath("Move-Document.sql"));
        var reverse = await File.ReadAllTextAsync(ToolPath("Reverse-Move.sql"));
        var preImage = await File.ReadAllTextAsync(ToolPath("Export-PreImage.sql"));
        var knownDoc = NamesOf(move, "INSERT @MvKnownDoc VALUES");
        var knownProject = NamesOf(move, "INSERT @MvKnownPrj VALUES");

        // 1. Перелік скрипта = класифікація (список сам себе не «підправить»).
        Assert.Equal(
            TableClasses.Keys.Except(ChildOnly).Order(StringComparer.Ordinal).ToList(),
            knownDoc.Order(StringComparer.Ordinal).ToList());

        // 2. Жодної невідомої таблиці в схемі: ті самі стовпці, що сканує Move, і зовнішні ключі на класифіковані таблиці.
        var byColumn = await TablesAsync("""
            SELECT DISTINCT s.name + N'.' + t.name, CASE WHEN c.name = N'ProjectId' THEN N'P' ELSE N'D' END
            FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0 AND t.temporal_type <> 1 AND s.name <> N'dbo'
              AND c.name IN (N'DocumentId', N'TableInstanceId', N'TableRowId', N'CalculationRunId', N'ProjectId')
            """);
        Assert.Empty(byColumn.Where(x => x.Kind == "D" && !knownDoc.Contains(x.Name)).Select(x => x.Name));
        Assert.Empty(byColumn.Where(x => x.Kind == "P" && !knownProject.Contains(x.Name)).Select(x => x.Name));

        var byKey = await TablesAsync("""
            SELECT DISTINCT ps.name + N'.' + pt.name, rs.name + N'.' + rt.name
            FROM sys.foreign_keys f JOIN sys.tables pt ON pt.object_id = f.parent_object_id JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
            JOIN sys.tables rt ON rt.object_id = f.referenced_object_id JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
            WHERE ps.name <> N'dbo'
            """);
        Assert.Empty(byKey.Where(x => (x.Kind == "doc.Document" || TableClasses.ContainsKey(x.Kind)) && !TableClasses.ContainsKey(x.Name)).Select(x => $"{x.Name} -> {x.Kind}"));
        Assert.Empty(byKey.Where(x => x.Kind == "doc.Project" && !knownProject.Contains(x.Name)).Select(x => x.Name));

        // 3. Клас виконується у скриптах: відновлюване є в pre-image і Reverse, звірене — у стані після перенесення.
        foreach (var (table, cls) in TableClasses)
        {
            var flat = table.Replace('.', '_');
            if (cls == "Restored")
            {
                Assert.Contains($"N'{flat}'", preImage, StringComparison.Ordinal);
                Assert.True(
                    reverse.Contains($"N'{table}'", StringComparison.Ordinal) || table is "doc.DocumentPeriodReopen",
                    $"Reverse не відновлює {table}");
                Assert.Contains(table, reverse, StringComparison.Ordinal);
            }
            else if (cls == "Compared")
            {
                Assert.Contains($"(N'{table}', ", move, StringComparison.Ordinal);
                Assert.Contains($"(N'{table}', N'", reverse, StringComparison.Ordinal);
            }
            else if (cls == "Counted")
            {
                Assert.Contains($"FROM {table} ", reverse, StringComparison.Ordinal);
                Assert.Contains($"FROM {table} ", preImage, StringComparison.Ordinal);
            }
        }

        // 4. FK на прогін: Reverse видаляє дочірні рядки ДО calc.CalculationRun (547).
        var runDelete = reverse.IndexOf("DELETE FROM calc.CalculationRun ", StringComparison.Ordinal);
        Assert.True(runDelete > 0);
        foreach (var child in byKey.Where(x => x.Kind == "calc.CalculationRun").Select(x => x.Name))
        {
            var at = reverse.IndexOf($"DELETE FROM {child} ", StringComparison.Ordinal);
            Assert.True(at > 0 && at < runDelete, $"{child} не видаляється до calc.CalculationRun");
        }
    }

    private static HashSet<string> NamesOf(string script, string marker)
    {
        var start = script.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, marker);
        var block = script[start..script.IndexOf(';', start)];
        // ⚠ Схема може мати підкреслення (sys_ecr.ProjectRolloverRecipient) — інакше її таблиця мовчки випадала б з переліку.
        return [.. System.Text.RegularExpressions.Regex.Matches(block, @"N'([a-z_]+\.[A-Za-z]+)'").Select(m => m.Groups[1].Value)];
    }

    private async Task<List<(string Name, string Kind)>> TablesAsync(string query)
        => [.. (await RunAsync(query)).Tables[0].Rows.Cast<DataRow>().Select(r => ((string)r[0], (string)r[1]))];

    private Task RowStatusAsync(World w, long run, string rowKey, int reason)
        => ExecAsync($"INSERT calc.CalculationRowStatus (CalculationRunId, TableInstanceId, RowKey, MethodologyId, DocumentId, PeriodKey, Reason) VALUES ({run}, {w.Instance}, N'{rowKey}', 7, {w.DocumentId}, {Jan}, {reason});");

    private Task<long> RowStatusesAsync(World w)
        => ScalarAsync($"SELECT ISNULL(SUM(CAST(CHECKSUM(CalculationRunId, TableInstanceId, RowKey, MethodologyId, PeriodKey, Reason) AS bigint)), 0) + 1000000 * COUNT(*) FROM calc.CalculationRowStatus WHERE DocumentId = {w.DocumentId}");

    private Task DirectReferenceAsync(int tableDefId, int columnDefId, int sourceTemplateId)
        => ExecAsync($"""
            INSERT cfg.FormulaDef (TableDefId, Scope, ColumnDefId, Expression) VALUES ({tableDefId}, 0, {columnDefId}, N'DOCVALUE(''X'', ''T'', ''V'')');
            INSERT cfg.FormulaDependency (SourceKind, FormulaDefId, DependsOnKind, SourceTemplateId, SortOrder) VALUES (0, SCOPE_IDENTITY(), 6, {sourceTemplateId}, 0);
            """);

    private static string Json(string key, string value) => $"{{\"{key}\":\"{value}\"}}";

    // ─────────────────────────────── світ ───────────────────────────────

    private sealed record World(
        TestDocumentBuilder Builder, long DocumentId, int TemplateId, int SourceProjectId, string SourceCode, int TargetProjectId,
        string TargetCode, long Instance, IReadOnlyList<long> Rows, IReadOnlyList<int> MonthColumns, int TableDefId,
        long RunId, long LandDocumentId, string Correlation, string FRowKey, string TemplateCode, int SheetDefId, int LandVersionId);

    private static decimal Value(int row, int month) => (row * 100) + month + 0.25m;

    private static decimal FValue(int month) => 1000 + month;

    private async Task<World> ArrangeAsync(TableLayoutKind layout = TableLayoutKind.MonthsInColumns)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(Jan, columnCount: 1, rowCount: 2, layoutKind: layout, monthColumns: 12);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        await using var db = Db();
        var source = await db.Projects.SingleAsync(p => p.Id == doc.ProjectId);
        var templateCode = await db.Templates.Where(t => t.Id == doc.TemplateId).Select(t => t.Code).SingleAsync();
        await ExecAsync($"""
            UPDATE doc.Project SET PeriodKind = {(int)PeriodKind.Yearly} WHERE Id = {doc.ProjectId};
            UPDATE cfg.TemplateVersion SET Layout = {(int)TemplateLayout.YearWithMonthColumns} WHERE Id = {doc.TemplateVersionId};
            UPDATE cfg.Template SET SingleDocumentPerProject = 1 WHERE Id = {doc.TemplateId};
            UPDATE itg.JobProgress SET State = N'Failed' WHERE State IN (N'Queued', N'Running');
            IF NOT EXISTS (SELECT 1 FROM sec.RoleAssignment ra JOIN sec.Role r ON r.Id = ra.RoleId WHERE ra.UserId = 1 AND r.Code = N'SystemAdministrator' AND ra.ScopeJson IS NULL AND (ra.ValidTo IS NULL OR ra.ValidTo > SYSUTCDATETIME()))
                INSERT sec.RoleAssignment (RoleId, UserId) SELECT Id, 1 FROM sec.Role WHERE Code = N'SystemAdministrator';
            """);

        // F_-рядок у шаблоні (розрахунковий рядок HSE400; значень у комірках немає — лише результати прогону).
        var fKey = $"F_R1_{doc.TableDefId}";
        db.RowDefs.Add(CalculatedRowFixture.Mark(new RowDef(doc.TableDefId, RowKey.Create(fKey), 10, Name(fKey), RowKind.Item)));

        // Місячний LANDUI: основний шаблон — Land, HSE400 прив'язано (doc.ProjectTemplate), календар 2026 зі станами §0.
        var land = new Template(EcrCode.Create($"LND{tag}"), Name("Land"), 1, Now);
        db.Templates.Add(land);
        await db.SaveChangesAsync();
        var landVersion = new TemplateVersion(land.Id, $"1.0.0.{tag}", 1, Now);
        db.TemplateVersions.Add(landVersion);
        await db.SaveChangesAsync();
        var target = new Project(
            EcrCode.Create($"LANDUI{tag}"), Name("LANDUI"), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31),
            landVersion.Id, PeriodKind.Monthly, source.PeriodPolicyId, "Asia/Atyrau");
        db.Projects.Add(target);
        await db.SaveChangesAsync();
        for (var m = 1; m <= 12; m++)
        {
            var period = new Period(target.Id, PeriodKey.Create(2026, m), (byte)m, new DateOnly(2026, m, 1), new DateOnly(2026, m, DateTime.DaysInMonth(2026, m)));
            if (m <= 11)
            {
                period.AdvanceTo(PeriodState.Open, Now);
            }

            if (m <= 10)
            {
                period.AdvanceTo(PeriodState.Grace, Now);
            }

            if (m <= 9)
            {
                period.AdvanceTo(PeriodState.Closed, Now);
            }

            db.Periods.Add(period);
        }

        var landDoc = new Document(target.Id, $"LAND{tag}", 1, Now);
        db.Documents.Add(landDoc);
        await db.SaveChangesAsync();
        await ExecAsync($"INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId) VALUES ({target.Id}, {doc.TemplateId}, {doc.TemplateVersionId});");

        // Усі місяці M01..M11 — в одному екземплярі 202601 (як doc 98 на live).
        var values = new List<string>();
        for (var r = 0; r < doc.RowIds.Count; r++)
        {
            for (var m = 1; m <= 11; m++)
            {
                values.Add(string.Create(CultureInfo.InvariantCulture,
                    $"({Jan}, {doc.RowIds[r]}, {doc.MonthColumnDefIds[m - 1]}, {doc.TableDefId}, {Value(r + 1, m)}, 0, 0)"));
            }
        }

        await ExecAsync("INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES "
                        + string.Join(", ", values) + ";");

        // Актуальні прогони: HSE400 (F_ на січневому екземплярі, всі місяці) і Land (510 результатів на live — тут 3).
        var methodology = new Methodology(EcrCode.Create($"MV{tag}"), Name("HSE400"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, Now);
        db.MethodologyVersions.Add(version);
        var run = new CalculationRun(doc.ProjectId, Jan, null, Now, doc.DocumentId);
        run.Complete("Succeeded", Now, "{}", errorMessage: null);
        run.MakeCurrent();
        var landRun = new CalculationRun(target.Id, 202611, null, Now, landDoc.Id);
        landRun.Complete("Succeeded", Now, "{}", errorMessage: null);
        landRun.MakeCurrent();
        db.CalculationRuns.AddRange(run, landRun);
        await db.SaveChangesAsync();

        // Коди виходів F_ = коди місячних колонок (як у HSE400: результат місяця m — у колонці M{m}).
        var monthCodes = await db.ColumnDefs.AsNoTracking().Where(c => doc.MonthColumnDefIds.Contains(c.Id))
            .ToDictionaryAsync(c => (int)c.MonthNumber!, c => c.Code);
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var results = new List<string>();
        for (var m = 1; m <= 11; m++)
        {
            results.Add(string.Create(CultureInfo.InvariantCulture,
                $"(NEXT VALUE FOR calc.CalculationResultSeq, {run.Id}, {version.Id}, {Jan}, {doc.DocumentId}, N'{fKey}', N'{monthCodes[m]}', {FValue(m)}, {unit}, {doc.TableInstanceId})"));
        }

        for (var i = 1; i <= 3; i++)
        {
            results.Add(string.Create(CultureInfo.InvariantCulture,
                $"(NEXT VALUE FOR calc.CalculationResultSeq, {landRun.Id}, {version.Id}, 202611, {landDoc.Id}, N'LR{i}', N'E{i}', {i * 7.5m}, {unit}, NULL)"));
        }

        await ExecAsync("INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId, TableInstanceId) VALUES "
                        + string.Join(", ", results) + ";");

        return new World(
            builder, doc.DocumentId, doc.TemplateId, doc.ProjectId, source.Code, target.Id, target.Code, doc.TableInstanceId, doc.RowIds,
            doc.MonthColumnDefIds, doc.TableDefId, run.Id, landDoc.Id, $"b14t{tag}", fKey, templateCode, doc.SheetDefId, landVersion.Id);
    }

    private async Task BreakAsync(World w, string blocker)
    {
        switch (blocker)
        {
            case "sameProject":
                break;
            case "keyClash":
            case "singleDocument":
            {
                // keyClash — той самий ключ під основним шаблоном цілі (Land); singleDocument — інший ключ, шаблон HSE400.
                await using var db = Db();
                var key = await db.Documents.Where(d => d.Id == w.DocumentId).Select(d => d.BusinessKey).SingleAsync();
                db.Documents.Add(blocker == "keyClash"
                    ? new Document(w.TargetProjectId, key, 1, Now)
                    : new Document(w.TargetProjectId, $"OTHER-{w.Correlation}", 1, Now, w.TemplateId));
                await db.SaveChangesAsync();
                if (blocker == "singleDocument" && await HasLimitColumnAsync())
                {
                    await ExecAsync($"UPDATE cfg.Template SET MaxDocumentsPerProject = 1 WHERE Id = {w.TemplateId};");
                }

                break;
            }

            case "versionMismatch":
            {
                // Ціль на ІНШІЙ версії шаблону HSE400, ніж джерело (спершу migrate-version, потім перенесення).
                await using var db = Db();
                var other = new TemplateVersion(w.TemplateId, $"9.9.9.{w.Correlation[^4..]}", 1, Now);
                db.TemplateVersions.Add(other);
                await db.SaveChangesAsync();
                await ExecAsync($"UPDATE doc.ProjectTemplate SET CurrentTemplateVersionId = {other.Id} WHERE ProjectId = {w.TargetProjectId} AND TemplateId = {w.TemplateId};");
                break;
            }
            case "periodMissing":
                await ExecAsync($"DELETE FROM doc.Period WHERE ProjectId = {w.TargetProjectId} AND PeriodKey = 202605;");
                break;
            case "workflowKindMismatch":
            {
                await using var db = Db();
                db.ApprovalStates.Add(new Ecr.Domain.Entities.Workflow.ApprovalState(w.DocumentId, w.SheetDefId, Jan));
                await db.SaveChangesAsync();
                break;
            }

            case "archivedStatus":   // огляд M-3: ProjectStatus.Archived = 4
                await ExecAsync($"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived} WHERE Id = {w.SourceProjectId};");
                break;
            case "versionMismatchOwner":   // огляд M-4: інша версія лише з 202603 (період-власник, якого ще немає)
            {
                await using var db = Db();
                var other = new TemplateVersion(w.TemplateId, $"9.9.8.{w.Correlation[^4..]}", 1, Now);
                db.TemplateVersions.Add(other);
                await db.SaveChangesAsync();
                await ExecAsync($"INSERT doc.ProjectTemplateVersion (ProjectId, FromPeriodKey, TemplateVersionId, TemplateId) VALUES ({w.TargetProjectId}, {Jan}, (SELECT CurrentTemplateVersionId FROM doc.ProjectTemplate WHERE ProjectId = {w.TargetProjectId} AND TemplateId = {w.TemplateId}), {w.TemplateId}), ({w.TargetProjectId}, 202603, {other.Id}, {w.TemplateId});");
                break;
            }

            case "otherYear":
                await ExecAsync($"UPDATE doc.Project SET PeriodStart = '2027-01-01', PeriodEnd = '2027-12-31' WHERE Id = {w.TargetProjectId};");
                break;
            case "templateNotInTarget":
                await ExecAsync($"DELETE FROM doc.ProjectTemplate WHERE ProjectId = {w.TargetProjectId} AND TemplateId = {w.TemplateId};");
                break;
            case "columnRenames":
                await ExecAsync($"INSERT cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({w.MonthColumns[0]}, {w.MonthColumns[1]}, 0); INSERT cfg.ColumnRenameProject (FromColumnDefId, ToColumnDefId, ProjectId) VALUES ({w.MonthColumns[0]}, {w.MonthColumns[1]}, {w.SourceProjectId});");
                break;
            case "archived":
                await ExecAsync($"UPDATE doc.Project SET IsArchiving = 1 WHERE Id = {w.SourceProjectId};");
                break;
            case "jobsRunning":
            {
                await using var db = Db();
                db.JobProgresses.Add(new Ecr.Domain.Entities.Integration.JobProgress($"b14move-{w.Correlation}", "Recalc", Now));
                await db.SaveChangesAsync();
                break;
            }

            case "projectRuns":
            {
                await using var db = Db();
                db.CalculationRuns.Add(new CalculationRun(w.SourceProjectId, Jan, null, Now));
                await db.SaveChangesAsync();
                break;
            }

            case "pendingDelayed":   // v2 AC-10: відкладена постановка (D582) спрацює після старту воркера
                await ExecAsync($"INSERT itg.PendingDelayedJob (JobId, JobCode, Payload, DueAt, CreatedByUserId, Revision, CreatedAt) VALUES (N'b14move-{w.Correlation}', N'Recalc', N'{{\"documentId\":{w.DocumentId}}}', '2026-11-27', NULL, 0, '2026-11-26');");
                break;
            case "unknownReference":   // v2 AC-10/AC-17: нова таблиця з DocumentId, якої перенесення не знає
                await ExecAsync($"CREATE TABLE dbo.MvUnknown_{w.DocumentId} (Id int IDENTITY PRIMARY KEY, DocumentId bigint NOT NULL); INSERT dbo.MvUnknown_{w.DocumentId} (DocumentId) VALUES ({w.DocumentId});");
                break;
            case "instanceBound":   // v2 AC-17: помилка формули на січневому екземплярі, який Q-17 розкладає по місяцях
                await ExecAsync($"INSERT calc.FormulaError (DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, ColumnDefId, FormulaDefId, Kind, ErrorCode, Since) SELECT {w.DocumentId}, {Jan}, {w.Instance}, {w.TableDefId}, r.Id, r.RowKey, {w.MonthColumns[0]}, 1, N'Error', N'DIV0', '2026-11-26' FROM doc.TableRow r WHERE r.Id = {w.Rows[0]};");
                break;
            case "instanceBoundStyle":   // AC-43: стиль M02 на січневому рядку Q-17 не переносить
                await ExecAsync($"INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedAt, UpdatedByUserId) VALUES ({Jan}, {w.Rows[0]}, {w.MonthColumns[1]}, '#FFEE00', 0, SYSUTCDATETIME(), 1);");
                break;
            case "instanceBoundPermitPart":
                await ExecAsync($"INSERT cfg.RegistryDef (Code, NameL10n) VALUES (N'MVR{w.Correlation}', N'{Json("en", "r")}'); DECLARE @entry int = SCOPE_IDENTITY(); INSERT dic.RegistryEntry (RegistryDefId, Code, DisplayL10n, CreatedAt, CreatedByUserId) VALUES (@entry, N'P1', N'{Json("en", "p")}', SYSUTCDATETIME(), 1); SET @entry = SCOPE_IDENTITY(); INSERT doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo) VALUES ({Jan}, {w.DocumentId}, {w.TableDefId}, N'R1', {w.MonthColumns[1]}, 1, @entry, '2026-02-01', '2026-02-10');");
                break;
            case "instanceBoundRowLock":
                await ExecAsync($"INSERT doc.RowLock (DocumentId, PeriodKey, SheetCode, TableCode, RowKey, LockFrom, LockUntil, OwnerUserId, CreatedAt) SELECT {w.DocumentId}, {Jan}, sd.Code, td.Code, N'R1', '2026-01-01', '2099-01-01', 1, SYSUTCDATETIME() FROM cfg.TableDef td JOIN cfg.SheetDef sd ON sd.Id = td.SheetDefId WHERE td.Id = {w.TableDefId};");
                break;
            case "instanceBoundDiscussion":
                await ExecAsync($"INSERT doc.TableDiscussionMessage (DocumentId, TableDefCode, PeriodKey, AuthorUserId, Body, CreatedAt) SELECT {w.DocumentId}, Code, {Jan}, 1, N'about February', SYSUTCDATETIME() FROM cfg.TableDef WHERE Id = {w.TableDefId};");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(blocker), blocker, null);
        }
    }

    private async Task ExtraInstanceAsync(World w, int period, int column, decimal value, bool isCalculated = false)
    {
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None);
        await ExecAsync($"""
            INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt) VALUES ({period}, {instance}, {w.DocumentId}, {w.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME());
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT {period}, {row}, {instance}, RowKey, RowDefId, Ordinal, 0, 0, SYSUTCDATETIME() FROM doc.TableRow WHERE PeriodKey = {Jan} AND Id = {w.Rows[0]};
            INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {row}, {column}, {w.TableDefId}, {value.ToString(CultureInfo.InvariantCulture)}, {(isCalculated ? 1 : 0)}, 0);
            """);
    }

    /// <summary>W-5 на копії: новий актуальний прогін 202603, D-560 прибрав старий, document reopen січня.</summary>
    private async Task PostMoveRecalcAsync(World w)
    {
        long newRun;
        await using (var db = Db())
        {
            var run = new CalculationRun(w.TargetProjectId, 202603, null, Now, w.DocumentId);
            run.Complete("Succeeded", Now, "{}", errorMessage: null);
            run.MakeCurrent();
            db.CalculationRuns.Add(run);
            await db.SaveChangesAsync();
            newRun = run.Id;
        }

        await ExecAsync($"""
            DECLARE @run bigint = {newRun};
            INSERT calc.CalculationResult (Id, CalculationRunId, MethodologyVersionId, PeriodKey, DocumentId, SourceRowKey, OutputCode, Value, UnitId)
            SELECT NEXT VALUE FOR calc.CalculationResultSeq, @run, MethodologyVersionId, 202603, DocumentId, SourceRowKey, OutputCode, Value, UnitId
            FROM calc.CalculationResult WHERE CalculationRunId = {w.RunId} AND OutputCode LIKE N'%3[_]%';
            DELETE FROM calc.CalculationResult WHERE CalculationRunId = {w.RunId};
            DELETE FROM calc.CalculationRowStatus WHERE CalculationRunId = {w.RunId};
            DELETE FROM calc.CalculationRun WHERE Id = {w.RunId};
            INSERT doc.DocumentPeriodReopen (DocumentId, PeriodKey, OpenUntil, Reason, OpenedByUserId, OpenedAt)
            VALUES ({w.DocumentId}, {Jan}, DATEADD(day, 1, SYSUTCDATETIME()), N'b14 move: recalc HSE400 by month', 1, SYSUTCDATETIME());
            """);
    }

    /// <summary>Що має існувати до перенесення, щоб змінити на місці після нього.</summary>
    /// <summary>
    /// R4: a move stays inside one database and keeps the ids of rows and sheets, so an approved month keeps its bindings, its row mark and
    /// the rows hidden in it. MUTATION: clear them in <c>Move-Document.sql</c> - red.
    /// </summary>
    [Fact]
    public async Task An_approved_month_keeps_its_content_when_the_document_moves()
    {
        var w = await ArrangeAsync(layout: TableLayoutKind.PerPeriodInstance);
        await ExecAsync($"""
            UPDATE doc.Project SET PeriodKind = {(int)PeriodKind.Monthly} WHERE Id = {w.SourceProjectId};
            INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash) VALUES ({w.SheetDefId}, HASHBYTES('SHA2_256', N'move'));
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedBindingSetId, ApprovedRowMark)
            VALUES ({w.DocumentId}, {w.SheetDefId}, 202611, 2, '2026-11-20', SCOPE_IDENTITY(), 123456);
            INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId) VALUES (SCOPE_IDENTITY(), 77);
            """);

        await MoveAsync(w, "Apply");

        Assert.Equal(1, await ScalarAsync($"""
            SELECT COUNT(*) FROM wf.ApprovalState a JOIN cfg.ApprovedBindingSet s ON s.Id = a.ApprovedBindingSetId AND s.SheetDefId = a.SheetDefId
              JOIN wf.ApprovedHiddenRow h ON h.ApprovalStateId = a.Id AND h.TableRowId = 77
             WHERE a.DocumentId = {w.DocumentId} AND a.ApprovedRowMark = 123456 AND s.ContentHash = HASHBYTES('SHA2_256', N'move')
            """));
    }

    /// <summary>R4: a row hidden in an approved month stays hidden and recorded after the way back too, so reopening still finds it.</summary>
    [Fact]
    public async Task Reverse_keeps_the_hidden_rows_of_an_approved_month_and_their_records()
    {
        var w = await ArrangeAsync();
        var preImage = $"EcrMovePre_{w.Correlation}";
        var hidden = $"""
            SELECT COUNT(*) FROM wf.ApprovalState a JOIN wf.ApprovedHiddenRow h ON h.ApprovalStateId = a.Id
              JOIN doc.TableRow r ON r.PeriodKey = {Jan} AND r.Id = h.TableRowId AND r.IsDeleted = 1 AND r.RowKey = N'HIDDEN'
             WHERE a.DocumentId = {w.DocumentId} AND a.ApprovedRowMark = 123456
            """;
        await ExecAsync($"""
            UPDATE doc.Project SET PeriodKind = {(int)PeriodKind.Monthly} WHERE Id = {w.SourceProjectId};
            INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash) VALUES ({w.SheetDefId}, HASHBYTES('SHA2_256', N'reverse'));
            INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ApprovedBindingSetId, ApprovedRowMark)
            VALUES ({w.DocumentId}, {w.SheetDefId}, 202611, 2, '2026-11-20', SCOPE_IDENTITY(), 123456);
            DECLARE @state bigint = SCOPE_IDENTITY(), @row bigint = NEXT VALUE FOR doc.TableRowSeq;
            INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            VALUES ({Jan}, @row, {w.Instance}, N'HIDDEN', 9, 1, 0, SYSUTCDATETIME());
            INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId) VALUES (@state, @row);
            """);
        try
        {
            await PreImageAsync(w);
            await MoveAsync(w, "Apply");
            Assert.Equal(1, await ScalarAsync(hidden));

            await RunAsync(await ComposeAsync("Reverse", w));

            Assert.Equal(1, await ScalarAsync(hidden));
        }
        finally
        {
            await ExecAsync($"IF DB_ID(N'{preImage}') IS NOT NULL BEGIN ALTER DATABASE [{preImage}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{preImage}]; END", master: true);
        }
    }

    private async Task BeforeMoveAsync(World w, string path)
    {
        switch (path)
        {
            case "approval":   // погодження переноситься лише між однаковими видами періодів
                await ExecAsync($"UPDATE doc.Project SET PeriodKind = {(int)PeriodKind.Monthly} WHERE Id = {w.SourceProjectId};");
                await using (var db = Db())
                {
                    db.ApprovalStates.Add(new Ecr.Domain.Entities.Workflow.ApprovalState(w.DocumentId, w.SheetDefId, 202611));
                    await db.SaveChangesAsync();
                }

                break;
            case "assignment":
            case "assignmentRecipient":
                await ExecAsync($"""
                    INSERT doc.EditAssignment (DocumentId, SliceKey, DelegatedByUserId, HandoffId, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, Level)
                    VALUES ({w.DocumentId}, N'*', 1, NEWID(), SYSUTCDATETIME(), 1, SYSUTCDATETIME(), 1, 2);
                    INSERT doc.EditAssignmentRecipient (AssignmentId, UserId, Status, AssignedAt, AssignedByUserId, StatusChangedAt)
                    SELECT Id, 1, 0, SYSUTCDATETIME(), 1, SYSUTCDATETIME() FROM doc.EditAssignment WHERE DocumentId = {w.DocumentId};
                    """);
                break;
            case "emptyRowRemoved":   // рядок без комірок: його зникнення видно лише за самим рядком
                await ExecAsync($"INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt) VALUES ({Jan}, NEXT VALUE FOR doc.TableRowSeq, {w.Instance}, N'EMPTY', 98, 0, 0, SYSUTCDATETIME());");
                break;
            case "discussion":
            case "discussionSheetCode":
                await ExecAsync($"INSERT doc.TableDiscussionMessage (DocumentId, TableDefCode, PeriodKey, AuthorUserId, Body, CreatedAt) VALUES ({w.DocumentId}, N'T', {Jan}, 1, N'before', SYSUTCDATETIME());");
                break;
            case "rowLock":
                await ExecAsync($"INSERT doc.RowLock (DocumentId, PeriodKey, SheetCode, TableCode, RowKey, LockFrom, LockUntil, OwnerUserId, CreatedAt) VALUES ({w.DocumentId}, {Jan}, N'S', N'T', N'R1', '2026-11-01', '2026-12-01', 1, SYSUTCDATETIME());");
                break;
            case "styleChanged":
            case "styleRemoved":
                await ExecAsync($"INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedAt, UpdatedByUserId) VALUES ({Jan}, {w.Rows[0]}, {w.MonthColumns[0]}, '#FFEE00', 0, SYSUTCDATETIME(), 1);");
                break;
            case "overrideChanged":
            case "overrideRemoved":   // на екземплярі, який розкладає Q-17, перенесення відмовляє (instanceBound): беремо «екземпляр на період»
                await ExecAsync($"""
                    UPDATE cfg.TableDef SET LayoutKind = {(int)TableLayoutKind.PerPeriodInstance} WHERE Id = {w.TableDefId};
                    INSERT doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt)
                    VALUES ({Jan}, {w.Rows[0]}, {w.MonthColumns[0]}, {w.Instance}, N'before move', 1, '2026-11-01');
                    """);
                break;
            default:
                break;
        }
    }

    /// <summary>Справжня правка людини: рядки продукту, не записи аудиту.</summary>
    private async Task UserChangeAsync(World w, string path, int period)
    {
        // Рядок і місячна комірка, які є в цьому періоді (після Apply 202603 — екземпляр-власник M03).
        var row = await RowAsync(w, period, 0);
        var column = w.MonthColumns[(period % 100) - 1];
        var instance = await ScalarAsync($"SELECT TableInstanceId FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {row}");
        var cell = $"PeriodKey = {period} AND TableRowId = {row} AND ColumnDefId = {column}";
        var janCell = $"PeriodKey = {Jan} AND TableRowId = {w.Rows[0]} AND ColumnDefId = {w.MonthColumns[0]}";
        var change = path switch
        {
            "cellChanged" => $"UPDATE doc.CellValue SET ValueNumeric = 777 WHERE {cell};",
            "cellCleared" => $"UPDATE doc.CellValue SET ValueNumeric = NULL, IsEmpty = 1 WHERE {cell};",
            "cellRemoved" => $"DELETE FROM doc.CellValue WHERE {cell};",
            "rowAdded" => $"INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt) VALUES ({period}, NEXT VALUE FOR doc.TableRowSeq, {instance}, N'USER_NEW', 99, 0, 0, SYSUTCDATETIME());",
            "rowSoftDeleted" => $"UPDATE doc.TableRow SET IsDeleted = 1 WHERE PeriodKey = {period} AND Id = {row};",
            "rowRemoved" => $"DELETE FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = {row}; DELETE FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {row};",
            "emptyRowRemoved" => $"DELETE FROM doc.TableRow WHERE PeriodKey = {Jan} AND TableInstanceId = {w.Instance} AND RowKey = N'EMPTY';",
            "instanceRemoved" => $"DELETE cv FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId WHERE r.PeriodKey = {period} AND r.TableInstanceId = {instance}; DELETE FROM doc.TableRow WHERE PeriodKey = {period} AND TableInstanceId = {instance}; DELETE FROM doc.TableInstance WHERE PeriodKey = {period} AND Id = {instance};",
            "styleAdded" => $"INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, IsBold, UpdatedAt, UpdatedByUserId) VALUES ({period}, {row}, {column}, '#00FF00', 1, SYSUTCDATETIME(), 1);",
            "styleChanged" => $"UPDATE doc.CellStyle SET BackgroundHex = '#00FF00' WHERE {janCell};",
            "styleRemoved" => $"DELETE FROM doc.CellStyle WHERE {janCell};",
            "overrideAdded" => $"INSERT doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetByUserId, SetAt) VALUES ({period}, {row}, {column}, {instance}, N'after move', 1, SYSUTCDATETIME());",
            "overrideChanged" => $"UPDATE doc.CellFormulaOverride SET Reason = N'changed after move' WHERE {janCell};",
            "overrideRemoved" => $"DELETE FROM doc.CellFormulaOverride WHERE {janCell};",
            "reopen" => $"INSERT doc.DocumentPeriodReopen (DocumentId, PeriodKey, OpenUntil, Reason, OpenedByUserId, OpenedAt) VALUES ({w.DocumentId}, 202604, DATEADD(day, 1, SYSUTCDATETIME()), N'user: correct April', 1, SYSUTCDATETIME());",
            "sheetCopy" => $"""
                DECLARE @original bigint = (SELECT TOP (1) Id FROM doc.DocumentSheet WHERE DocumentId = {w.DocumentId} AND SheetDefId = {w.SheetDefId} AND CopyOfId IS NULL);
                IF @original IS NULL BEGIN INSERT doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOrdinal) VALUES ({w.DocumentId}, {w.SheetDefId}, 1, 1); SET @original = SCOPE_IDENTITY(); END;
                INSERT doc.DocumentSheet (DocumentId, SheetDefId, IsIncluded, CopyOfId, CopyOrdinal) VALUES ({w.DocumentId}, {w.SheetDefId}, 1, @original, 2);
                DECLARE @copy bigint = SCOPE_IDENTITY();
                INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
                VALUES ({period}, NEXT VALUE FOR doc.TableInstanceSeq, {w.DocumentId}, {w.TableDefId}, SYSUTCDATETIME(), SYSUTCDATETIME(), @copy);
                """,
            "approval" => $"UPDATE wf.ApprovalState SET Status = 2, ApprovedAt = SYSUTCDATETIME(), ApprovedByUserId = 1 WHERE DocumentId = {w.DocumentId};",
            "assignment" => $"UPDATE doc.EditAssignment SET Note = N'after move' WHERE DocumentId = {w.DocumentId};",
            "assignmentRecipient" => $"UPDATE r SET Status = 1, FilledAt = SYSUTCDATETIME() FROM doc.EditAssignmentRecipient r JOIN doc.EditAssignment a ON a.Id = r.AssignmentId WHERE a.DocumentId = {w.DocumentId};",
            "discussion" => $"UPDATE doc.TableDiscussionMessage SET Body = N'edited after move' WHERE DocumentId = {w.DocumentId};",
            "discussionSheetCode" => $"UPDATE doc.TableDiscussionMessage SET SheetCode = N'S2' WHERE DocumentId = {w.DocumentId};",
            "rowLock" => $"UPDATE doc.RowLock SET LockUntil = '2026-12-15' WHERE DocumentId = {w.DocumentId};",
            _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
        };
        var before = await FingerprintAsync(w);
        await ExecAsync(change);
        Assert.NotEqual(before, await FingerprintAsync(w));   // правка справді щось змінила
    }

    private async Task<bool> HasLimitColumnAsync()
        => await ScalarAsync("SELECT CASE WHEN COL_LENGTH(N'cfg.Template', N'MaxDocumentsPerProject') IS NULL THEN 0 ELSE 1 END") == 1;

    private Task AuditAsync(World w, int period, long row, int column, string origin, string correlation, DateTime? at = null)
        => ExecAsync($"""
            INSERT aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit, CorrelationId, IsOutOfWindow, IsOverwrite)
            VALUES ({(at is { } t ? $"'{t.ToString("yyyy-MM-ddTHH:mm:ss.fff", CultureInfo.InvariantCulture)}'" : "SYSUTCDATETIME()")}, {period}, {w.DocumentId}, {row}, N'R1', {column}, N'1', N'2', 1, N'{origin}', 0, N'{correlation}', 0, 0);
            """);

    /// <summary>Id рядка <paramref name="row"/> (за ключем січневого рядка) в екземплярі періоду.</summary>
    private Task<long> RowAsync(World w, int period, int row)
        => ScalarAsync($"SELECT r.Id FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {w.DocumentId} AND r.PeriodKey = {period} AND i.SheetCopyId IS NULL AND r.RowKey = (SELECT RowKey FROM doc.TableRow WHERE PeriodKey = {Jan} AND Id = {w.Rows[row]})");

    private async Task EditCellAsync(World w, int period, int row, int month, decimal value)
        => await ExecAsync($"UPDATE doc.CellValue SET ValueNumeric = {value.ToString(CultureInfo.InvariantCulture)} WHERE PeriodKey = {period} AND TableRowId = {await RowAsync(w, period, row)} AND ColumnDefId = {w.MonthColumns[month]};");

    private async Task<decimal> CellAsync(World w, int period, int row, int month)
        => Convert.ToDecimal((await RunAsync($"SELECT CAST(ValueNumeric AS decimal(20, 6)) FROM doc.CellValue WHERE PeriodKey = {period} AND TableRowId = {await RowAsync(w, period, row)} AND ColumnDefId = {w.MonthColumns[month]};")).Tables[0].Rows[0][0], CultureInfo.InvariantCulture);

    private async Task<SqlException> ReverseErrorAsync(World w, string? reason = null, int? expectedLost = null)
    {
        var script = await ComposeAsync("Reverse", w, reverseReason: reason, expectedLost: expectedLost);
        return await Assert.ThrowsAsync<SqlException>(() => RunAsync(script));
    }

    private async Task<int> PlainUserAsync()
    {
        await using var db = Db();
        var name = $"mv_{Guid.NewGuid():N}"[..20];
        var user = new Ecr.Domain.Entities.Security.User(name, name, AuthProvider.Local);
        user.SetPassword("not-a-real-hash");   // CK_User_Provider: локальному — хеш
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    // ─────────────────────────────── склад і контрольні суми ───────────────────────────────

    /// <summary><see cref="StateAsync"/> + усе, що Reverse затирає чи звіряє: рядки, стилі, ручні значення, копії, погодження, передачі, обговорення, замки.</summary>
    private async Task<string> FingerprintAsync(World w)
    {
        string ByRow(string table, string columns) => $"SELECT ISNULL(SUM(CAST(CHECKSUM({columns}) AS bigint)), 0) + 1000000 * COUNT(*) FROM {table} s WHERE EXISTS (SELECT 1 FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {w.DocumentId} AND r.PeriodKey = s.PeriodKey AND r.Id = s.TableRowId)";
        string ByDoc(string table, string columns) => $"SELECT ISNULL(SUM(CAST(CHECKSUM({columns}) AS bigint)), 0) + 1000000 * COUNT(*) FROM {table} s WHERE s.DocumentId = {w.DocumentId}";
        var parts = new List<string> { await StateAsync(w) };
        foreach (var query in new[]
                 {
                     $"SELECT ISNULL(SUM(CAST(CHECKSUM(r.Id, r.RowKey, r.Ordinal, r.IsDeleted) AS bigint)), 0) FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {w.DocumentId}",
                     ByRow("doc.CellStyle", "s.TableRowId, s.ColumnDefId, s.BackgroundHex, s.IsBold"),
                     ByRow("doc.CellFormulaOverride", "s.TableRowId, s.ColumnDefId, s.Reason"),
                     ByDoc("doc.DocumentPeriodReopen", "s.Id, s.Reason"),
                     ByDoc("doc.DocumentSheet", "s.Id, s.CopyOfId"),
                     ByDoc("doc.TableInstance", "s.Id, s.SheetCopyId"),
                     ByDoc("wf.ApprovalState", "s.Id, s.Status"),
                     ByDoc("doc.EditAssignment", "s.Id, s.Note"),
                     $"SELECT ISNULL(SUM(CAST(CHECKSUM(r.AssignmentId, r.UserId, r.Status) AS bigint)), 0) FROM doc.EditAssignmentRecipient r JOIN doc.EditAssignment a ON a.Id = r.AssignmentId WHERE a.DocumentId = {w.DocumentId}",
                     ByDoc("doc.TableDiscussionMessage", "s.Id, s.Body, s.SheetCode"),
                     ByDoc("doc.RowLock", "s.Id, s.LockUntil"),
                 })
        {
            parts.Add((await ScalarAsync(query)).ToString(CultureInfo.InvariantCulture));
        }

        return string.Join('|', parts);
    }

    private async Task<List<(int Year, int Month, string Stream, string Indicator, decimal Value)>> CompositionAsync(World w)
    {
        await ExecAsync($"UPDATE cfg.TableDef SET Code = N'FG_Internal' WHERE Id = {w.TableDefId};");
        try
        {
            await using var db = Db();
            var loader = new SourceDocumentCompositionReader(db, new CalculationResultStore(db, new TestClock(Now)), w.TemplateCode, cache: null);
            var (rows, _) = await loader.ReadDocumentsAsync(approvedOnly: false, CancellationToken.None);
            return [.. rows.Select(r => (r.Year, r.Month, r.Stream, r.Indicator, r.Value)).OrderBy(r => r.Month).ThenBy(r => r.Indicator, StringComparer.Ordinal)];
        }
        finally
        {
            await ExecAsync($"UPDATE cfg.TableDef SET Code = N'TBL{w.TableDefId}' WHERE Id = {w.TableDefId};");
        }
    }

    private Task<long> RunStatusAsync(World w)
        => ScalarAsync($"SELECT ISNULL(SUM(CAST(CHECKSUM(Id, ProjectId, Status) AS bigint)), 0) FROM calc.CalculationRun WHERE DocumentId = {w.DocumentId}");

    private Task<long> LandChecksumAsync(World w)
        => ScalarAsync($"SELECT ISNULL(SUM(CAST(CHECKSUM(r.PeriodKey, r.SourceRowKey, r.OutputCode, r.Value) AS bigint)), 0) + 1000000 * COUNT(*) FROM calc.CalculationResult r JOIN calc.CalculationRun ru ON ru.Id = r.CalculationRunId WHERE ru.DocumentId = {w.LandDocumentId} AND ru.Status = N'Current'");

    private Task<long> CellChecksumAsync(World w)
        => ScalarAsync($"""
            SELECT ISNULL(SUM(CAST(CHECKSUM(cv.PeriodKey, cv.TableRowId, cv.ColumnDefId, cv.ValueNumeric, cv.IsEmpty) AS bigint)), 0)
            FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
            JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {w.DocumentId}
            """);

    /// <summary>Відбиток стану документа: проєкт, шаблон, екземпляри, рядки, комірки, прогони, результати, reopen.</summary>
    private async Task<string> StateAsync(World w)
    {
        var parts = new List<long>
        {
            await ScalarAsync($"SELECT ProjectId FROM doc.Document WHERE Id = {w.DocumentId}"),
            await ScalarAsync($"SELECT ISNULL(TemplateId, -1) FROM doc.Document WHERE Id = {w.DocumentId}"),
            await ScalarAsync($"SELECT COUNT(*) FROM doc.TableInstance WHERE DocumentId = {w.DocumentId}"),
            await ScalarAsync($"SELECT COUNT(*) FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = {w.DocumentId}"),
            await CellChecksumAsync(w),
            await ScalarAsync($"SELECT ISNULL(SUM(Id + ProjectId), 0) FROM calc.CalculationRun WHERE DocumentId = {w.DocumentId}"),
            await ScalarAsync($"SELECT COUNT(*) FROM calc.CalculationResult WHERE DocumentId = {w.DocumentId}"),
            await ScalarAsync($"SELECT COUNT(*) FROM doc.DocumentPeriodReopen WHERE DocumentId = {w.DocumentId}"),
        };
        return string.Join('|', parts);
    }

    private async Task<List<(int Period, int Row, int Month, decimal Value)>> MonthCellsAsync(World w)
    {
        var ds = await RunAsync($"""
            SELECT cv.PeriodKey, r.Ordinal, c.MonthNumber, cv.ValueNumeric
            FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
            JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
            JOIN cfg.ColumnDef c ON c.Id = cv.ColumnDefId AND c.IsMonthColumn = 1
            WHERE i.DocumentId = {w.DocumentId} AND cv.IsEmpty = 0 AND r.IsDeleted = 0
            """);
        return [.. ds.Tables[0].Rows.Cast<DataRow>().Select(r => (
            Convert.ToInt32(r[0], CultureInfo.InvariantCulture), Convert.ToInt32(r[1], CultureInfo.InvariantCulture),
            Convert.ToInt32(r[2], CultureInfo.InvariantCulture), Convert.ToDecimal(r[3], CultureInfo.InvariantCulture)))];
    }

    // ─────────────────────────────── запуск ───────────────────────────────

    private async Task<DataSet> MoveAsync(World w, string mode, string? target = null, string reason = "b14 test: one project (human 25.11)", int lockTimeoutMs = 60000, int userId = 1)
    {
        // Apply переносить лише стан pre-image (огляд M-1): бокова база — раз на світ тесту.
        if (mode == "Apply" && !_preImages.Contains($"EcrMovePre_{w.Correlation}"))
        {
            await PreImageAsync(w);
        }

        return await RunAsync(await ComposeAsync(mode, w, target, reason, lockTimeoutMs, userId));
    }

    private async Task<DataSet> PreImageAsync(World w)
    {
        _preImages.Add($"EcrMovePre_{w.Correlation}");
        return await RunAsync(await ComposeAsync("PreImage", w));
    }

    /// <summary>Текст скрипта — з <c>DocumentMove.Lib.ps1</c> (те саме складання, що й у <c>Move-Document.ps1</c>).</summary>
    private static async Task<string> ComposeAsync(string mode, World w, string? target = null, string reason = "b14 test: one project (human 25.11)", int lockTimeoutMs = 60000, int userId = 1, string? reverseReason = null, int? expectedLost = null)
    {
        var dir =Directory.CreateTempSubdirectory("ecr-move-");
        try
        {
            var output = Path.Combine(dir.FullName, "script.sql");
            var call = mode switch
            {
                "PreImage" => $"New-PreImageScript ([IO.File]::ReadAllText('{ToolPath("Export-PreImage.sql")}')) '{w.Correlation}' @({w.DocumentId}) $null",
                "Reverse" or "ReversePreview" => $"New-ReverseScript -ReverseSql ([IO.File]::ReadAllText('{ToolPath("Reverse-Move.sql")}')) -Mode {(mode == "Reverse" ? "Apply" : "Preview")} -DocumentId {w.DocumentId} -CorrelationId '{w.Correlation}' -UserId {userId}"
                    + (reverseReason is null ? string.Empty : $" -AcceptLoss -Reason '{reverseReason}'" + (expectedLost is null ? string.Empty : $" -ExpectedLostChanges {expectedLost}")),
                _ => $"New-MoveScript -MoveSql ([IO.File]::ReadAllText('{ToolPath("Move-Document.sql")}')) -Q17Sql ([IO.File]::ReadAllText('{Q17Path()}')) -Mode {mode} -DocumentId {w.DocumentId} -TargetProjectCode '{target ?? w.TargetCode}' -CorrelationId '{w.Correlation}' -Reason '{reason}' -UserId {userId} -LockTimeoutMs {lockTimeoutMs}{(mode == "Apply" ? $" -PreImage 'EcrMovePre_{w.Correlation}'" : string.Empty)}",
            };
            var script = Path.Combine(dir.FullName, "compose.ps1");
            await File.WriteAllTextAsync(script, $". '{ToolPath("DocumentMove.Lib.ps1")}'\n[IO.File]::WriteAllText('{output}', ({call}))\n");
            var (code, log) = await PowerShellAsync(script);
            Assert.True(code == 0, log);
            return await File.ReadAllTextAsync(output);
        }
        finally
        {
            dir.Delete(recursive: true);
        }
    }

    private async Task<DataSet> RunAsync(string text)
    {
        await using var cn = new SqlConnection(sql.ConnectionString);
        await cn.OpenAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = text;
        cmd.CommandTimeout = 300;
        var ds = new DataSet();
        using var adapter = new SqlDataAdapter(cmd);
        adapter.Fill(ds);
        return ds;
    }

    private static DataRow Report(DataSet ds)
        => ds.Tables.Cast<DataTable>().Single(t => t.Columns.Contains("MoveReport")).Rows[0];

    private static int Int(DataRow row, string column) => Convert.ToInt32(row[column], CultureInfo.InvariantCulture);

    private async Task<long> ScalarAsync(string text)
    {
        await using var cn = new SqlConnection(sql.ConnectionString);
        await cn.OpenAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = text;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task ExecAsync(string text, bool master = false)
    {
        var cs = master ? new SqlConnectionStringBuilder(sql.ConnectionString) { InitialCatalog = "master" }.ConnectionString : sql.ConnectionString;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync();
        await using var cmd = cn.CreateCommand();
        cmd.CommandText = text;
        cmd.CommandTimeout = 300;
        await cmd.ExecuteNonQueryAsync();
    }

    private EcrDbContext Db() => sql.CreateContext();

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecr.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Не знайдено Ecr.sln від каталогу збірки вгору.");
    }

    private static string ToolPath(string file) => Path.Combine(Root(), "tools", "document-move", file);

    private static string Q17Path() => Path.Combine(Root(), "tools", "q17", "Preview-MonthColumnConsolidation.sql");

    private static async Task<(int ExitCode, string Output)> PowerShellAsync(string script)
    {
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await stdout + await stderr);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
