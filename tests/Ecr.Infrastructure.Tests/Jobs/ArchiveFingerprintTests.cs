using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ project-window етап 7, порція 2 (P0): доказ, що <see cref="ArchiveFingerprint"/> бачить кожну зміну <c>arc.*</c>
/// (значення, доданий і видалений рядок, журнал прогонів, «незручні» типи колонок), що автоматична позначка
/// «заархівовано» архіву не чіпає, і що справжній <c>arc.usp_ArchiveYear</c> змінює лише свій рік.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Чужих даних <c>arc.*</c> тести не змінюють: прямі правки — лише власних рядків у транзакції, яку відкочено;
/// перенесення — лише власних далеких періодів <see cref="OtherYearPeriod"/>/<see cref="TargetYearPeriod"/>, які в
/// <c>finally</c> повертаються <c>arc.usp_RestoreYear</c>. Інші дії порції 1 (зняття, ручна позначка, відмова 50017)
/// доводить <c>ArchiveReadinessStoreTests.Жодна_дія_порції_не_змінює_arc</c> тим самим помічником.
/// </para>
/// <para>
/// Мутації помічника (виконано локально 15.12): не звіряти SHA-256 — червоні «змінене значення» і «незручні типи»;
/// не звіряти COUNT_BIG — червоні «змінене значення» і «лише свій рік»; групувати без <c>PeriodKey</c> — ті самі два;
/// не брати <c>itg.ArchiveRun</c> — ті самі два.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class ArchiveFingerprintTests(SqlServerFixture sql)
{
    /// <summary>Рік, якого не торкається жоден інший тест збірки (прямі правки в транзакції).</summary>
    private const int OwnPeriod = 209112;

    /// <summary>«Чужий» рік із даними архіву на час перенесення цільового.</summary>
    private const int OtherYearPeriod = 208906;

    /// <summary>Рік, що переноситься.</summary>
    private const int TargetYearPeriod = 209006;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §0 (відбиток архіву)")]
    public async Task Відбиток_бачить_змінене_значення_доданий_і_видалений_рядок()
    {
        var own = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(ct: CancellationToken.None);
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        try
        {
            var start = await CaptureAsync(connection, transaction);
            Assert.Empty(ArchiveFingerprint.Diff(start, await CaptureAsync(connection, transaction)));
            Assert.Equal(
                await TableCountAsync(connection, transaction),
                start.Tables.Count(t => t.StartsWith("arc.", StringComparison.Ordinal)));
            Assert.Contains(ArchiveFingerprint.ArchiveRunTable, start.Tables);

            // Доданий рядок: своя група, COUNT_BIG і SHA-256.
            await ExecuteAsync(connection, transaction, $"""
                INSERT arc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
                VALUES ({OwnPeriod}, -1, -1, -1, 12.5, 0, 0), ({OwnPeriod}, -2, -1, -1, 3, 0, 0);
                """);
            var added = await CaptureAsync(connection, transaction);
            var diff = ArchiveFingerprint.Diff(start, added);
            Assert.All(diff, d => Assert.Equal(("arc.CellValue", (int?)OwnPeriod), (d.Table, d.PeriodKey)));
            Assert.Contains(diff, d => d.Measure == "COUNT_BIG" && d is { Before: "0", After: "2" });
            Assert.Contains(diff, d => d.Measure == "SHA-256");
            Assert.Empty(ArchiveFingerprint.Diff(start, added, exceptYear: OwnPeriod / 100));
            var error = Assert.ThrowsAny<Exception>(() => ArchiveFingerprint.AssertUnchanged(start, added));
            Assert.Contains($"arc.CellValue період {OwnPeriod}: COUNT_BIG 0 → 2", error.Message, StringComparison.Ordinal);

            // Змінене значення: кількість та сама — лише вміст (SHA-256; CHECKSUM_AGG тут теж).
            await ExecuteAsync(connection, transaction, $"""
                UPDATE arc.CellValue SET ValueNumeric = 12.6 WHERE PeriodKey = {OwnPeriod} AND TableRowId = -1;
                """);
            var changed = await CaptureAsync(connection, transaction);
            diff = ArchiveFingerprint.Diff(added, changed);
            Assert.DoesNotContain(diff, d => d.Measure == "COUNT_BIG");
            Assert.Contains(diff, d => d is { Table: "arc.CellValue", PeriodKey: OwnPeriod, Measure: "SHA-256" });
            Assert.Contains(diff, d => d is { Table: "arc.CellValue", PeriodKey: OwnPeriod, Measure: "CHECKSUM_AGG" });

            // NULL ↔ значення в колонці, що не входить у ключ.
            await ExecuteAsync(connection, transaction, $"""
                UPDATE arc.CellValue SET ValueString = N'' WHERE PeriodKey = {OwnPeriod} AND TableRowId = -1;
                """);
            Assert.Contains(
                ArchiveFingerprint.Diff(changed, await CaptureAsync(connection, transaction)),
                d => d is { PeriodKey: OwnPeriod, Measure: "SHA-256" });

            // Видалений рядок.
            await ExecuteAsync(connection, transaction, $"DELETE arc.CellValue WHERE PeriodKey = {OwnPeriod} AND TableRowId = -2;");
            var deleted = await CaptureAsync(connection, transaction);
            Assert.Contains(
                ArchiveFingerprint.Diff(changed, deleted),
                d => d is { Table: "arc.CellValue", PeriodKey: OwnPeriod, Measure: "COUNT_BIG", Before: "2", After: "1" });

            // Журнал прогонів — за FromPeriodKey.
            await ExecuteAsync(connection, transaction, $"""
                INSERT itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
                VALUES ({own.ProjectId}, N'ToArchive', {OwnPeriod}, {OwnPeriod}, '2092-01-01', N'Completed');
                """);
            Assert.Contains(
                ArchiveFingerprint.Diff(deleted, await CaptureAsync(connection, transaction)),
                d => d is { Table: ArchiveFingerprint.ArchiveRunTable, PeriodKey: OwnPeriod, Measure: "COUNT_BIG" });
        }
        finally
        {
            await transaction.RollbackAsync();
        }

        // Нічого не лишилось.
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM arc.CellValue WHERE PeriodKey = {OwnPeriod}"));
        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM itg.ArchiveRun WHERE FromPeriodKey = {OwnPeriod}"));
    }

    /// <summary>
    /// Нова таблиця схеми <c>arc</c> охоплюється сама (з <c>sys.tables</c>), а типи, яких <c>BINARY_CHECKSUM</c> не бачить
    /// чи <c>FOR JSON</c> не серіалізує напряму, обробляються явно і з застереженням; зміна в <c>xml</c> видна SHA-256.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §0 (відбиток архіву)")]
    public async Task Нова_таблиця_arc_і_незручні_типи_охоплені_явно()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        try
        {
            await ExecuteAsync(connection, transaction, $"""
                CREATE TABLE arc.ZzFingerprintProbe
                    (PeriodKey int NOT NULL, Doc xml NULL, Place geography NULL, Node hierarchyid NULL, Variant sql_variant NULL);
                INSERT arc.ZzFingerprintProbe VALUES
                    ({OwnPeriod}, N'<a>1</a>', geography::Point(50.45, 30.52, 4326), hierarchyid::Parse('/1/'), CAST(5 AS int));
                """);
            var before = await CaptureAsync(connection, transaction);
            Assert.Contains("arc.ZzFingerprintProbe", before.Tables);
            foreach (var column in new[] { "Doc (xml)", "Place (geography)", "Node (hierarchyid)", "Variant (sql_variant)" })
            {
                Assert.Contains(before.Notes, n => n.StartsWith($"arc.ZzFingerprintProbe.{column}", StringComparison.Ordinal));
            }

            Assert.Contains(before.Notes, n => n.StartsWith("arc.ZzFingerprintProbe.Doc", StringComparison.Ordinal) && n.Contains("лише SHA-256", StringComparison.Ordinal));
            Assert.DoesNotContain(before.Notes, n => !n.StartsWith("arc.ZzFingerprintProbe.", StringComparison.Ordinal));

            // xml: BINARY_CHECKSUM сліпий — лише SHA-256 бачить зміну.
            await ExecuteAsync(connection, transaction, "UPDATE arc.ZzFingerprintProbe SET Doc = N'<a>2</a>';");
            var xml = ArchiveFingerprint.Diff(before, await CaptureAsync(connection, transaction));
            Assert.Equal(["SHA-256"], xml.Select(d => d.Measure));

            // sql_variant: той самий текст, інший базовий тип.
            var mid = await CaptureAsync(connection, transaction);
            await ExecuteAsync(connection, transaction, "UPDATE arc.ZzFingerprintProbe SET Variant = CAST(5 AS bigint);");
            Assert.Contains(
                ArchiveFingerprint.Diff(mid, await CaptureAsync(connection, transaction)), d => d.Measure == "SHA-256");
        }
        finally
        {
            await transaction.RollbackAsync();
        }

        Assert.Equal(0, await ScalarAsync<int>("SELECT COUNT(*) FROM sys.tables WHERE name = N'ZzFingerprintProbe'"));
    }

    /// <summary>
    /// Автоматична позначка «заархівовано» реальним ядром і сховищами (з увімкненим перемикачем), разом зі зняттям і
    /// поверненням аркуша, не змінює ані <c>arc.*</c>, ані <c>itg.ArchiveRun</c>.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §0, §10.1")]
    public async Task Автопозначка_зняття_і_повернення_аркуша_не_змінюють_архіву()
    {
        var now = new DateTime(2099, 1, 10, 3, 0, 0, DateTimeKind.Utc);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        db.DocumentSheets.Add(new DocumentSheet(chain.DocumentId, chain.SheetDefId));
        await db.SaveChangesAsync();
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Active} WHERE Id = {chain.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {chain.ProjectId};
            """);

        var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

        var store = new ArchiveReadinessStore(db);
        var waiver = SheetPeriodWaiver.Create(chain.DocumentId, null, null, "Unit idle", 1, now);
        store.Add(waiver);
        await db.SaveChangesAsync();
        waiver.Revoke(now, 1);
        store.Add(SheetPeriodWaiver.Create(chain.DocumentId, null, null, "Unit idle again", 1, now));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var settings = Substitute.For<IProjectWindowStore>();
        settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        var runner = new ProjectAutoArchiveRunner(
            new PeriodStore(db),
            new OnlyProject(store, chain.ProjectId),
            settings,
            new UnitOfWork(db),
            new TestClock(now),
            new DocumentPeriodReopenStore(db));

        var summary = await runner.RunAsync(CancellationToken.None);

        Assert.True(summary.Enabled);
        Assert.Empty(summary.Errors);
        Assert.Equal(chain.ProjectId, Assert.Single(summary.Archived).ProjectId);
        Assert.Equal(
            (int)ProjectStatus.Archived,
            await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {chain.ProjectId}"));

        ArchiveFingerprint.AssertUnchanged(before, await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None));
    }

    /// <summary>F325: a project whose move to another version has not ended stays as it is, and the job names it on its page.</summary>
    /// <remarks>Mutation: end the job with <c>ReportAsync(100, null)</c> again - there is no message.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_nightly_job_names_a_project_whose_move_has_not_ended()
    {
        var now = new DateTime(2099, 1, 10, 3, 0, 0, DateTimeKind.Utc);
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await ExecuteAsync($$"""
            UPDATE doc.Project SET Status = {{(int)ProjectStatus.Active}}, ExternalSettingsJson = N'{"migratingTo":1}' WHERE Id = {{chain.ProjectId}};
            UPDATE doc.Period SET State = {{(int)PeriodState.Closed}} WHERE ProjectId = {{chain.ProjectId}};
            """);
        var settings = Substitute.For<IProjectWindowStore>();
        settings.ReadSettingAsync(ProjectAutoArchiveRunner.EnabledKey, Arg.Any<CancellationToken>()).Returns("1");
        var clock = new TestClock(now);
        var runner = new ProjectAutoArchiveRunner(
            new PeriodStore(db), new OnlyProject(new ArchiveReadinessStore(db), chain.ProjectId), settings, new UnitOfWork(db), clock, new DocumentPeriodReopenStore(db));
        var progress = Substitute.For<IJobProgress>();

        await new ProjectAutoArchiveJob(db, runner, clock).ExecuteAsync(null, progress, CancellationToken.None);

        var code = await ScalarAsync<string>($"SELECT Code FROM doc.Project WHERE Id = {chain.ProjectId}");
        await progress.Received(1).ReportAsync(
            100,
            Arg.Is<string?>(m => m != null && m.Contains(ProjectAutoArchiveJob.MovingKey, StringComparison.Ordinal) && m.Contains(code, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        Assert.Equal((int)ProjectStatus.Active, await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {chain.ProjectId}"));
    }

    /// <summary>
    /// Справжній <c>arc.usp_ArchiveYear</c> цільового року змінює відбиток лише цього року: інший рік із даними архіву —
    /// побайтно той самий; повернення прибирає з <c>arc.*</c> рівно свій рік (лишається лише рядок журналу).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §0 (лише свій рік)")]
    public async Task Перенесення_року_змінює_лише_свій_рік()
    {
        const int targetYear = TargetYearPeriod / 100;
        await PartitionBounds.EnsureAsync(sql.ConnectionString, OtherYearPeriod, OtherYearPeriod);
        await PartitionBounds.EnsureAsync(sql.ConnectionString, TargetYearPeriod, TargetYearPeriod);
        var other = await DocumentWithCellAsync(OtherYearPeriod, 41.5m);
        var target = await DocumentWithCellAsync(TargetYearPeriod, 42.25m);
        var targetRestored = false;

        await ArchiveAsync(other.ProjectId, OtherYearPeriod);
        try
        {
            var before = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
            Assert.Contains(before.Buckets, b => b is { Table: "arc.CellValue", PeriodKey: OtherYearPeriod, Count: > 0 });

            await ArchiveAsync(target.ProjectId, TargetYearPeriod);
            try
            {
                var archived = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);

                ArchiveFingerprint.AssertUnchanged(before, archived, exceptYear: targetYear);
                var diff = ArchiveFingerprint.Diff(before, archived);
                Assert.NotEmpty(diff);
                Assert.All(diff, d => Assert.Equal((int?)targetYear, d.PeriodKey / 100));
                Assert.Contains(diff, d => d is { Table: "arc.CellValue", PeriodKey: TargetYearPeriod, Measure: "COUNT_BIG" });
                Assert.Contains(diff, d => d is { Table: ArchiveFingerprint.ArchiveRunTable, PeriodKey: TargetYearPeriod });

                await RestoreAsync(target.ProjectId, TargetYearPeriod);
                targetRestored = true;
                var restored = await ArchiveFingerprint.CaptureAsync(sql.ConnectionString, CancellationToken.None);
                ArchiveFingerprint.AssertUnchanged(before, restored, exceptYear: targetYear);
                Assert.Equal(
                    [ArchiveFingerprint.ArchiveRunTable],
                    ArchiveFingerprint.Diff(before, restored).Select(d => d.Table).Distinct());
            }
            finally
            {
                if (!targetRestored)
                {
                    await RestoreAsync(target.ProjectId, TargetYearPeriod);
                }
            }
        }
        finally
        {
            await RestoreAsync(other.ProjectId, OtherYearPeriod);
        }
    }

    private static Task<ArchiveFingerprintSnapshot> CaptureAsync(SqlConnection connection, SqlTransaction transaction)
        => ArchiveFingerprint.CaptureAsync(connection, transaction, CancellationToken.None);

    private async Task<TestDocument> DocumentWithCellAsync(int period, decimal value)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: period, rowCount: 1, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId},
                    {value.ToString(CultureInfo.InvariantCulture)}, 0, 0);
            """);
        return doc;
    }

    /// <summary>Архівація так, як її виконує система (див. <c>RestoreYearTests.ArchiveAsync</c>).</summary>
    private async Task ArchiveAsync(int projectId, int period)
    {
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = 4
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {period});
            """);
        await ExecuteAsync($"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");
    }

    private Task RestoreAsync(int projectId, int period)
        => ExecuteAsync($"EXEC arc.usp_RestoreYear @ProjectId = {projectId}, @PartOfYear = 1, @FromPeriodKey = {period}, @ToPeriodKey = {period};");

    private static async Task<int> TableCountAsync(SqlConnection connection, SqlTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE s.name = N'arc';";
        return (int)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string text)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = text;
        await command.ExecuteNonQueryAsync();
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        command.CommandTimeout = 300;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>Справжнє сховище готовності, але кандидат автопозначки — лише свій проєкт (чужі проєкти бази не чіпаємо).</summary>
    private sealed class OnlyProject(IArchiveReadinessStore inner, int projectId) : IArchiveReadinessStore
    {
        public Task<ArchiveReadinessData> ReadAsync(int id, DateTime utcNow, CancellationToken ct) => inner.ReadAsync(id, utcNow, ct);

        public Task<IReadOnlyList<SheetPeriodStatus>> DocumentSheetStatesAsync(int id, long documentId, CancellationToken ct)
            => inner.DocumentSheetStatesAsync(id, documentId, ct);

        public Task<SheetWaiverTarget?> FindTargetAsync(long documentId, long? documentSheetId, CancellationToken ct)
            => inner.FindTargetAsync(documentId, documentSheetId, ct);

        public Task<IReadOnlyList<SheetPeriodWaiverView>> ListActiveWaiversAsync(int id, CancellationToken ct)
            => inner.ListActiveWaiversAsync(id, ct);

        public Task<SheetPeriodWaiver?> FindWaiverAsync(int waiverId, CancellationToken ct) => inner.FindWaiverAsync(waiverId, ct);

        public Task<bool> ActiveWaiverExistsAsync(long documentId, long? documentSheetId, int? periodKey, CancellationToken ct)
            => inner.ActiveWaiverExistsAsync(documentId, documentSheetId, periodKey, ct);

        public void Add(SheetPeriodWaiver waiver) => inner.Add(waiver);

        public Task<IReadOnlyList<int>> ListAutoArchiveCandidatesAsync(DateOnly periodEndBefore, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<int>>([projectId]);

        public void DiscardChanges() => inner.DiscardChanges();
    }
}
