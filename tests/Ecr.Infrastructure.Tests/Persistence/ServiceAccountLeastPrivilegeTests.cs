using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Ecr.Infrastructure.Startup;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// DB-1: застосунок працює під обліковим записом служби, який має РІВНО права з runbook
/// (<see cref="ServiceAccountGrants"/>: <c>db_datareader</c> + <c>db_datawriter</c>, <c>UPDATE</c> на послідовностях,
/// <c>EXECUTE</c> на TVP-типах, процедурах <c>arc.*</c>/<c>rpt.*</c> і функції <c>doc.fn_VersionOf</c>) — і нічого понад.
/// </summary>
/// <remarks>
/// ⛔ Решта тестів ганяє застосунок від імені власника бази, тож бракуюче право не бачив жоден. Тут реальні
/// шляхи (обробники й сховища застосунку, не рукописний SQL) ідуть від імені користувача без входу
/// (<see cref="SqlImpersonation"/>: кожен сеанс, хоч би хто його відкрив, — <c>EXECUTE AS USER</c>).
/// Підготовка даних (<see cref="TestDocumentBuilder"/>) і перевірка результату — від імені власника.
///
/// ⚠ Власна база (<see cref="SqlServerFixture.WithOwnDatabase"/>): користувачі й права не мають торкатися
/// спільної бази колекції. Скидається наприкінці класу.
///
/// Доказ, що тест бачить бракуюче право: <see cref="Без_EXECUTE_на_aud_CellChangeTvp_правка_комірки_падає_і_нічого_не_пише"/>
/// — той самий шлях правки під користувачем без одного гранту червоний (229), а не зелений.
/// </remarks>
public sealed class ServiceAccountLeastPrivilegeTests(ServiceAccountLeastPrivilegeTests.Database database)
    : IClassFixture<ServiceAccountLeastPrivilegeTests.Database>
{
    private const int UserId = 1;

    private static readonly DateTime Now = new(2026, 2, 1, 9, 0, 1, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Сеанс_служби_працює_від_імені_користувача_без_DDL()
    {
        await using var db = database.LowPrivContext();

        Assert.Equal(Database.ServiceUser, await ScalarAsync<string>(db, "SELECT USER_NAME() AS Value"));
        // Права рівня бази — рівно ті, що дають db_datareader + db_datawriter (і типові права public), без DDL.
        var databasePermissions = await db.Database
            .SqlQueryRaw<string>("SELECT permission_name AS Value FROM fn_my_permissions(NULL, 'DATABASE')")
            .ToListAsync();
        // ⚠ «VIEW ANY COLUMN … KEY DEFINITION» SQL Server типово дає public (метадані Always Encrypted) — не з гранту.
        Assert.Equal(
            ["CONNECT", "DELETE", "INSERT", "SELECT", "UPDATE"],
            databasePermissions
                .Where(p => !p.StartsWith("VIEW ANY COLUMN ", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal));
        Assert.Equal(1, await ScalarAsync<int>(db, "SELECT ISNULL(HAS_PERMS_BY_NAME(N'arc.usp_ArchiveYear', 'OBJECT', 'EXECUTE'), 0) AS Value"));

        var ddl = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("CREATE TABLE dbo.lowpriv_must_fail (Id int);"));
        Assert.Equal(262, ddl.Number);
        Assert.True(SqlImpersonation.SwitchCount(database.LowPrivConnectionString) > 0);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Старт_перевірка_схеми_сід_і_вʼюхи_звітів_проходять_під_службою()
    {
        await using var db = database.LowPrivContext();
        db.Database.SetCommandTimeout(120);

        var capabilities = new SqlCapabilitiesProbe();
        await capabilities.ProbeAsync(database.LowPrivConnectionString, SqlEditionMode.Auto, CancellationToken.None);
        Assert.True(capabilities.IsReadCommittedSnapshotOn, "RCSI мусить читатися з sys.databases і від імені служби");

        // Кроки старту в порядку StartupSequence; збій кроку не ховає наступних — видно весь перелік.
        var problems = new List<string>();
        var validator = new SchemaValidator(db, capabilities, new FixedClock(DateTime.UtcNow));
        await StepAsync(problems, "SchemaValidator", () => validator.ValidateAsync("Validate", CancellationToken.None));
        problems.AddRange(validator.Critical.Select(c => "Critical: " + c));
        problems.AddRange(validator.Warnings.Where(w => w.Contains("usp_", StringComparison.Ordinal)).Select(w => "Warning: " + w));

        await StepAsync(problems, "SeedRunner", () => new SeedRunner(db).RunAsync(CancellationToken.None));

        // Старт генерує вʼюхи rpt.* (StartupSequence 4b): EXECUTE на rpt.usp_Generate*.
        await StepAsync(problems, "ReportViewGenerator", () => new ReportViewGenerator(db).GenerateAsync(templateVersionId: null, CancellationToken.None));

        // The number of issues in the list of documents: EXECUTE on doc.usp_DocumentIssueCounts.
        await StepAsync(problems, "DocumentIssueCounts", () => DocumentIssueCounts.OfDocumentsAsync(
            db, null, null, [long.MaxValue], IssueMonths.Month(202601), CancellationToken.None));

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>Without the right to run the procedure of the list the start is stopped and names the right, not only the update.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Start_without_the_right_to_the_procedure_of_the_list_names_the_right()
    {
        await using var db = Database.Context(database.NoIssueCountsConnectionString);
        var capabilities = new SqlCapabilitiesProbe();
        await capabilities.ProbeAsync(database.NoIssueCountsConnectionString, SqlEditionMode.Auto, CancellationToken.None);

        var error = await Assert.ThrowsAsync<SchemaIncompatibleException>(
            () => new SchemaValidator(db, capabilities, new FixedClock(DateTime.UtcNow)).ValidateAsync("Validate", CancellationToken.None));

        Assert.Contains(DocumentIssueCounts.Procedure, error.Message, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE", error.Message, StringComparison.Ordinal);
    }

    private static async Task StepAsync(List<string> problems, string step, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or DbUpdateException)
        {
            problems.Add($"{step}: {ex.GetType().Name}: {ex.GetBaseException().Message}");
        }
    }

    /// <summary>F336: the state of the data sets reads the queue as well; the rights the service has already are enough.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_state_of_the_report_views_is_read_by_the_service()
    {
        await database.ArrangeAsync();
        await using var db = database.LowPrivContext();
        var id = $"IReportViewsJob-{Guid.NewGuid():N}";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO itg.JobProgress (JobId, JobCode, [Percent], [State], StartedAt, UpdatedAt, Lane, AvailableAt, TargetKey)
            VALUES ({id}, 'IReportViewsJob', 0, 'Queued', SYSUTCDATETIME(), SYSUTCDATETIME(), 'default', '2099-01-01', 'IReportViewsJob~all')
            """);
        try
        {
            Assert.All(await new ReportDatasetStore(db).ViewRebuildsAsync(default), r => Assert.NotNull(r.RebuildingSince));
            Assert.NotEmpty(await new ReportDatasetStore(db).ViewRebuildsAsync(default));
            _ = await Reporting.DatasetViewStates.ReadAsync(db);
        }
        finally
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM itg.JobProgress WHERE JobId = {id}");
        }
    }

    /// <summary>The cells of a permit type are put aside in temporary tables, which need no right of their own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task The_uses_of_a_permit_type_are_read_by_the_service()
    {
        await database.ArrangeAsync();
        await using var db = database.LowPrivContext();

        Assert.Empty((await new PermitStore(db).FindTypePlacesAsync([int.MaxValue], null, default)).Places);
    }

    /// <summary>The names of month columns come from table functions of several statements: reading the database is enough for them.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Names_of_month_columns_are_read_by_the_service()
    {
        var doc = await database.ArrangeAsync();
        await using var db = database.LowPrivContext();
        var ids = $"[{doc.TableDefId}]";

        Assert.Equal(0, Assert.Single(await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM rpt.fn_MonthNames({ids})").ToListAsync()));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Додавання_і_видалення_рядка_з_журналом_рядків_проходять_під_службою()
    {
        var doc = await database.ArrangeAsync();
        var since = await database.AdminScalarAsync<long>("SELECT ISNULL(MAX(Id), 0) FROM aud.RowChange");
        var deletedKey = RowKeyOf(doc, 2);

        await using (var db = database.LowPrivContext())
        {
            var clock = new FixedClock(Now);
            var created = await new CreateRowHandler(
                    new RowStore(db, new BulkCellLoader(database.LowPrivConnectionString, 1000), clock), new DocumentStore(db),
                    Metadata(doc), Access(doc), new UnitOfWork(db), clock, new SheetEditGate(db),
                    rowAudit: new RowChangeAudit(db))
                .HandleAsync(doc.DocumentId, doc.TableInstanceId, RowKey.Create("LOWPRIV_1"), Profile(), CancellationToken.None);
            Assert.Equal("LOWPRIV_1", created.Value);
        }

        await using (var db = database.LowPrivContext())
        {
            var clock = new FixedClock(Now);
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            jobs.EnlistsInCallerTransaction.Returns(false);
            await new DeleteRowHandler(
                    new RowStore(db, new BulkCellLoader(database.LowPrivConnectionString, 1000), clock), new DocumentStore(db),
                    Metadata(doc), Access(doc), new NormalizedCellStore(db), new AuditWriter(db), jobs,
                    new UnitOfWork(db), clock, new SheetEditGate(db), rowAudit: new RowChangeAudit(db))
                .HandleAsync(doc.DocumentId, doc.TableInstanceId, deletedKey, Profile(), CancellationToken.None);
        }

        Assert.Equal(1, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} AND RowKey = N'LOWPRIV_1' AND IsDeleted = 0"));
        Assert.Equal(1, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} AND RowKey = N'{deletedKey}' AND IsDeleted = 1"));
        Assert.Equal(2, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM aud.RowChange WHERE Id > {since} AND TableInstanceId = {doc.TableInstanceId} AND RowKey IN (N'LOWPRIV_1', N'{deletedKey}')"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Правка_комірки_TVP_і_журнал_комірок_та_подання_аркуша_проходять_під_службою()
    {
        var doc = await database.ArrangeAsync();
        await PatchAsync(database.LowPrivConnectionString, doc, 4321.5m);

        Assert.Equal(4321.5m, await database.AdminScalarAsync<decimal>(
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]}"));
        Assert.Equal(1, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {doc.DocumentId} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]}"));

        await using (var db = database.LowPrivContext())
        {
            await BuildSubmit(db, doc).HandleAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, CancellationToken.None);
        }

        Assert.Equal((byte)DocumentStatus.Submitted, await database.AdminScalarAsync<byte>(
            $"SELECT Status FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId} AND SheetDefId = {doc.SheetDefId} AND PeriodKey = {doc.PeriodKey.Value}"));
        Assert.Equal(1, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM calc.SubmissionSnapshot WHERE DocumentId = {doc.DocumentId} AND SheetDefId = {doc.SheetDefId}"));

        // Стабільна вʼюха звітів (SSRS читає її тим самим обліковим записом у малих інсталяціях).
        await using (var db = database.LowPrivContext())
        {
            var lowCount = await ScalarAsync<int>(db, $"SELECT COUNT(*) AS Value FROM rpt.v_DocumentCells WHERE DocumentId = {doc.DocumentId}");
            Assert.Equal(await database.AdminScalarAsync<int>($"SELECT COUNT(*) FROM rpt.v_DocumentCells WHERE DocumentId = {doc.DocumentId}"), lowCount);
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Нічна_перевірка_партицій_виконує_процедури_аудиту_під_службою()
    {
        await using (var db = database.LowPrivContext())
        {
            db.Database.SetCommandTimeout(120);
            var capabilities = new SqlCapabilitiesProbe();
            await capabilities.ProbeAsync(database.LowPrivConnectionString, SqlEditionMode.Auto, CancellationToken.None);
            await new PartitionCheckJob(db, capabilities, new FixedClock(DateTime.UtcNow))
                .ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);
        }

        var details = await database.AdminScalarAsync<string>(
            $"SELECT TOP (1) DetailsJson FROM itg.MaintenanceRun WHERE JobCode = N'{PartitionCheckJob.Code}' ORDER BY Id DESC");
        Assert.DoesNotContain("Failed", details, StringComparison.Ordinal);
    }

    /// <summary>
    /// The service account sees the key that lets the consistency check skip a read. Without the right to see it the check would read
    /// every row again and report the key as missing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Card", "pc3-perf-consistency-orphans")]
    public async Task Consistency_key_is_visible_to_the_service_account()
    {
        await using var db = database.LowPrivContext();

        var (guarantee, name) = await TrustedForeignKey.StateAsync(
            db, "doc.TableRow", "doc.TableInstance", [("PeriodKey", "PeriodKey"), ("TableInstanceId", "Id")], CancellationToken.None);

        Assert.Equal(ForeignKeyGuarantee.Trusted, guarantee);
        Assert.Equal("FK_TableRow_Instance", name);
    }

    /// <summary>The lock of a recalculation and the question whether it is still held need no right of their own.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "ФВ-9.4")]
    public async Task The_service_takes_the_lock_of_a_recalculation_and_asks_whether_it_is_held()
    {
        await using var db = database.LowPrivContext();

        await using var held = await SqlDistributedLock.TryAcquireAsync(
            db.Database.GetConnectionString()!, $"ecr:test:{Guid.NewGuid():N}", CancellationToken.None);

        Assert.NotNull(held);
        Assert.True(await held.IsHeldAsync(CancellationToken.None));
    }

    /// <summary>
    /// fx-approved-month-mark: the stamp of the kept answer lists the partitions of the journal. The service account sees the same
    /// ones as the owner; an account whose metadata is hidden still gets the stamp, the slow way, and not an empty one.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-approved-month-mark")]
    public async Task The_newest_records_of_the_months_are_read_by_the_service_also_without_metadata()
    {
        const string Partitions =
            "SELECT COUNT(*) AS Value FROM sys.partitions WHERE object_id = OBJECT_ID(N'aud.CellChange') AND index_id = 1";
        var doc = await database.ArrangeAsync();
        await using (var admin = database.AdminContext())
        {
            await admin.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue, ChangedByUserId, Origin)
                 VALUES ({Now}, 202601, {doc.DocumentId}, 1, N'r', 1, N'1', N'2', 1, N'Import')
                 """);
        }

        async Task<List<string>> NewestAsync()
        {
            await using var db = database.LowPrivContext();
            return await db.Database
                .SqlQueryRaw<string>(
                    ApprovedReadsMark.NewestSql,
                    new SqlParameter("@document", doc.DocumentId),
                    new SqlParameter("@year", 2026),
                    new SqlParameter("@last", 3),
                    new SqlParameter("@since", Now.AddDays(-1)))
                .ToListAsync();
        }

        var owner = await database.AdminScalarAsync<int>(Partitions);
        await using (var db = database.LowPrivContext())
        {
            Assert.Equal(owner, await ScalarAsync<int>(db, Partitions));
        }

        var seen = await NewestAsync();
        Assert.StartsWith("1=2026-02-01T09:00:01", Assert.Single(seen), StringComparison.Ordinal);

        await database.AdminScalarAsync<int>(
            $"DENY VIEW DEFINITION ON OBJECT::aud.CellChange TO [{Database.ServiceUser}]; SELECT 1");
        try
        {
            await using (var db = database.LowPrivContext())
            {
                Assert.Equal(0, await ScalarAsync<int>(db, Partitions));
            }

            Assert.Equal(seen, await NewestAsync());
        }
        finally
        {
            await database.AdminScalarAsync<int>(
                $"REVOKE VIEW DEFINITION ON OBJECT::aud.CellChange FROM [{Database.ServiceUser}]; SELECT 1");
        }
    }

    /// <summary>
    /// PSS-27 (аудит 20.11): служба кличе лише публічну <c>arc.usp_ArchiveAudit</c> (підлога 120 міс., «сьогодні» не з
    /// майбутнього); внутрішня <c>arc.usp_ArchiveAuditBefore</c> з довільною межею їй НЕ видана — інакше обмеження
    /// публічної обходилися б одним викликом. Мутація: додати процедуру в <see cref="ServiceAccountGrants.Procedures"/> —
    /// виклик проходить, тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Audit", "PSS-27")]
    public async Task Служба_не_має_внутрішньої_архівації_аудиту_а_публічна_відхиляє_дату_з_майбутнього()
    {
        await using var db = database.LowPrivContext();

        Assert.Equal(0, await ScalarAsync<int>(db, "SELECT ISNULL(HAS_PERMS_BY_NAME(N'arc.usp_ArchiveAuditBefore', 'OBJECT', 'EXECUTE'), 0) AS Value"));
        var denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(
            "EXEC arc.usp_ArchiveAuditBefore @Cutoff = '2099-01-01', @OlderThanMonths = 1;"));
        Assert.Equal(229, denied.Number);

        var future = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(
            "EXEC arc.usp_ArchiveAudit @OlderThanMonths = 1, @Today = '2099-01-01';"));
        Assert.Equal(50018, future.Number);
    }

    /// <summary>
    /// ✎ D-560 (H2): нічне прибирання неактуальних прогонів під службою (db_datareader + db_datawriter): заповненість
    /// журналу читається без VIEW SERVER STATE (не <c>logUnknown</c>), прогін і його рядки видаляються, а
    /// <c>CHECKPOINT</c>/перебудова, на які в служби немає права, пропускаються з ознакою, а не падають і не мовчать.
    /// Мутація: повернути <c>sys.dm_db_log_space_usage</c> - при не-SIMPLE прохід зупиняється logUnknown, тест червоніє.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Прибирання_неактуальних_прогонів_проходить_під_службою()
    {
        var stand = await PurgeKit.ArrangeAsync(database.AdminConnectionString, 202602);
        long superseded;
        await using (var admin = database.AdminContext())
        {
            superseded = await PurgeKit.AddRunAsync(admin, stand, "Superseded", Now);
            await PurgeKit.InsertRowsAsync(admin, stand, superseded, 3, 2, 2, "S");

            // ✎ P-1124: проблема розрахунку прибраного прогону зникає разом із ним (нічна задача, FK_CIssue_Run).
            admin.CalculationIssues.Add(new Ecr.Domain.Entities.Calculations.CalculationIssue(
                stand.Document.DocumentId, stand.Period, stand.Document.TableDefId, null, "R-1", 1, stand.MethodologyId,
                superseded, Now));
            await admin.SaveChangesAsync();
        }

        var recovery = await database.AdminScalarAsync<string>(
            "SELECT recovery_model_desc FROM sys.databases WHERE name = DB_NAME()");

        SupersededSweepOutcome outcome;
        await using (var db = database.LowPrivContext())
        {
            var job = new SupersededResultsSweepJob(
                db, new FixedClock(Now.AddDays(2)), new ConfigurationBuilder().Build(),
                NullLogger<SupersededResultsSweepJob>.Instance);
            // Поріг журналу 100 %: тест доводить, що заповненість ЧИТАЄТЬСЯ (інакше logUnknown), а не чекає, поки
            // маленький журнал тестової бази (FULL без копій) звільниться.
            outcome = await job.RunAsync(
                PurgeKit.On() with { RebuildAfter = true, LogPauseThresholdPercent = 100, MaxLogPauses = 0 },
                progress: null,
                CancellationToken.None);
        }

        Assert.Equal(SupersededSweepOutcome.DeleteMode, outcome.Mode);
        Assert.True(outcome.Complete, $"stopReason={outcome.StopReason}, recovery={recovery}");
        Assert.NotEqual(SupersededSweepOutcome.LogUnknown, outcome.StopReason);
        Assert.True(outcome.RebuildSkipped);
        Assert.False(outcome.Rebuilt);
        Assert.Equal(string.Equals(recovery, "SIMPLE", StringComparison.OrdinalIgnoreCase), outcome.CheckpointSkipped);
        Assert.Equal(0, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM calc.CalculationRun WHERE Id = {superseded}"));
        Assert.Equal(0, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM calc.CalculationIssue WHERE CalculationRunId = {superseded}"));
    }

    /// <summary>
    /// R-5 (аудит 2026-11-10; D-66, D-71): служба не змінює <c>arc.*</c> напряму — архів пишуть лише процедури
    /// <c>WITH EXECUTE AS OWNER</c> (їх шлях — <see cref="Нічна_перевірка_партицій_виконує_процедури_аудиту_під_службою"/>).
    /// На колонсторі тригерів незмінності немає, тож без <c>DENY</c> <c>db_datawriter</c> дозволяв би стерти архівний рік.
    /// Мутація: прибрати <c>"arc"</c> з <see cref="ServiceAccountGrants.DeniedWriteSchemas"/> — команди проходять (0 рядків),
    /// тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Служба_не_може_змінювати_архів_напряму()
    {
        await using var db = database.LowPrivContext();

        foreach (var statement in new[]
                 {
                     "DELETE FROM arc.CellValue WHERE 1 = 0;",
                     "UPDATE arc.TableRow SET RowKey = RowKey WHERE 1 = 0;",
                     "INSERT INTO arc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt) "
                     + "SELECT TOP (0) PeriodKey, Id, TableInstanceId, RowKey, Ordinal, IsDeleted, IsOrphaned, ModifiedAt FROM arc.TableRow;",
                 })
        {
            var denied = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(statement));
            Assert.True(denied.Number == 229, $"{statement} → {denied.Number}: {denied.Message}");
        }

        // DENY — лише на запис: читання архіву (журнал змін, AuditReader) лишається.
        Assert.Equal(0, await ScalarAsync<int>(db, "SELECT COUNT(*) AS Value FROM (SELECT TOP (0) 1 AS X FROM arc.CellValue) t"));
    }

    /// <summary>
    /// B85: масовий запис результатів прогону (<c>SqlBulkCopy</c> з <c>CheckConstraints</c>, без <c>TableLock</c>, у
    /// транзакції EF) проходить під службою з РІВНО переліком прав — нового гранту не треба (<c>INSERT BULK</c> з
    /// перевіркою обмежень і без тригерів на <c>calc.CalculationResult</c> вимагає лише <c>INSERT</c> із
    /// <c>db_datawriter</c>). ⚠ Перевірено локально: без <c>CheckConstraints</c> цей тест теж зелений (служба не
    /// просить <c>ALTER</c>), тож FK-доказ тримає <c>CalculationResultBulkWriteDbTests</c> в Api.Tests, не цей тест.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Масовий_запис_результатів_прогону_проходить_під_службою()
    {
        var doc = await database.ArrangeAsync();
        long runId;
        int versionId, unitId;
        await using (var admin = database.AdminContext())
        {
            var methodology = new Ecr.Domain.Entities.Calculations.Methodology(
                EcrCode.Create($"B85LP_{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("m"));
            admin.Methodologies.Add(methodology);
            await admin.SaveChangesAsync();
            var version = new Ecr.Domain.Entities.Calculations.MethodologyVersion(
                methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: UserId, Now);
            admin.MethodologyVersions.Add(version);
            var run = new Ecr.Domain.Entities.Calculations.CalculationRun(
                doc.ProjectId, doc.PeriodKey.Value, triggeredByUserId: null, Now);
            admin.CalculationRuns.Add(run);
            await admin.SaveChangesAsync();
            (runId, versionId) = (run.Id, version.Id);
            unitId = await admin.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        }

        List<CalculationOutput> outputs = [.. Enumerable.Range(1, 5).Select(i => new CalculationOutput(
            doc.DocumentId, $"R{i}", [new CalculationOutputValue(versionId, null, "A", i, unitId)], []))];

        await using (var db = database.LowPrivContext())
        {
            var store = new CalculationResultStore(db, new FixedClock(Now), bulkThreshold: 1);
            await new UnitOfWork(db).ExecuteInTransactionAsync(
                async ct =>
                {
                    await store.WriteResultsAsync(runId, outputs, ct);

                    // Масовий шлях, а не EF: у трекері результатів немає.
                    Assert.Empty(db.ChangeTracker.Entries<Ecr.Domain.Entities.Calculations.CalculationResult>());
                    await db.SaveChangesAsync(ct);
                },
                CancellationToken.None);
        }

        Assert.Equal(5, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM calc.CalculationResult WHERE CalculationRunId = {runId}"));
    }

    /// <summary>
    /// Без EXECUTE на процедуру <c>rpt.*</c> перевірка старту не бачить її (OBJECT_ID = NULL) — попередження мусить назвати
    /// і цю причину, а не лише «базу оновлено без кроку схеми». Мутація: повернути старий текст у
    /// <c>SchemaValidator.ValidateSqlOnlyProceduresAsync</c> — тест червоний.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_EXECUTE_на_процедуру_rpt_попередження_старту_називає_брак_права()
    {
        await using var db = Database.Context(database.NoStableViewsConnectionString);
        var capabilities = new SqlCapabilitiesProbe();
        await capabilities.ProbeAsync(database.NoStableViewsConnectionString, SqlEditionMode.Auto, CancellationToken.None);
        var validator = new SchemaValidator(db, capabilities, new FixedClock(DateTime.UtcNow));

        await validator.ValidateAsync("Validate", CancellationToken.None);

        var warning = Assert.Single(validator.Warnings, w => w.Contains("usp_", StringComparison.Ordinal));
        Assert.Contains("rpt.usp_GenerateStableViews", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("rpt.usp_GenerateTemplateViews", warning, StringComparison.Ordinal);
        Assert.Contains("не має на них EXECUTE", warning, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Без_EXECUTE_на_aud_CellChangeTvp_правка_комірки_падає_і_нічого_не_пише()
    {
        var doc = await database.ArrangeAsync();

        var error = await Assert.ThrowsAnyAsync<Exception>(() => PatchAsync(database.NoCellChangeConnectionString, doc, 99m));

        var sql = Flatten(error).OfType<SqlException>().FirstOrDefault();
        Assert.True(sql is not null, "очікувано SqlException у ланцюгу: " + error);
        Assert.Equal(229, sql.Number);
        Assert.Contains("CellChangeTvp", sql.Message, StringComparison.Ordinal);
        Assert.Equal(0, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {doc.PeriodKey.Value} AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]}"));
    }

    // ── Шляхи ────────────────────────────────────────────────────────────────

    private async Task PatchAsync(string connectionString, TestDocument doc, decimal value)
    {
        var rowKey = RowKeyOf(doc, 1);
        var version = Convert.ToBase64String(await database.AdminScalarAsync<byte[]>(
            $"SELECT RowVersion FROM doc.TableRow WHERE TableInstanceId = {doc.TableInstanceId} AND RowKey = N'{rowKey}'"));

        await using var db = Database.Context(connectionString);
        var clock = new FixedClock(Now);
        var bulk = new BulkCellLoader(connectionString, 1000);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodStateAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns((PeriodState?)PeriodState.Open);

        var access = Access(doc);
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(Profile());
        access.CanEditCellsAsync(
                  Arg.Any<AccessProfile>(), doc.TableInstanceId, Arg.Any<PeriodKey>(),
                  Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(call => (IReadOnlyDictionary<CellAddress, EditDecision>)call
                  .ArgAt<IReadOnlyCollection<CellAddress>>(3).ToDictionary(a => a, _ => EditDecision.Allow()));

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetMethodologyIdsBoundToTableAsync(doc.TableDefId, Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult<IReadOnlyList<int>>([]));
        methodologies.GetMethodologyIdsBoundToTablesAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
                     .Returns(Task.FromResult<IReadOnlyList<int>>([]));

        var registries = Substitute.For<IRegistryStore>();
        registries.FindExistingEntryIdsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                  .Returns(call => call.ArgAt<IReadOnlyCollection<long>>(0).ToHashSet());

        var handler = new PatchCellsHandler(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), new DocumentStore(db), periods,
            Metadata(doc), access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            methodologies, registries, Headers(), new AuditWriter(db), new AuditReader(db),
            Substitute.For<IBackgroundJobScheduler>(), new UnitOfWork(db), User(), clock, new SheetEditGate(db),
            new UnitCatalog(db));

        await handler.HandleAsync(
            new PatchCellsRequest(doc.TableInstanceId, doc.PeriodKey.Value, "UserEdit",
                [new PatchRow(rowKey, version, [new PatchCell("COL2", value)])]),
            CancellationToken.None);
    }

    private SubmitSheetHandler BuildSubmit(EcrDbContext db, TestDocument doc)
    {
        var clock = new FixedClock(Now);
        var bulk = new BulkCellLoader(database.LowPrivConnectionString, 1000);

        var documents = Substitute.For<IDocumentStore>();
        documents.HasSheetAsync(doc.DocumentId, doc.SheetDefId, Arg.Any<CancellationToken>()).Returns(true);
        documents.FindProjectIdAsync(doc.DocumentId, Arg.Any<CancellationToken>()).Returns(doc.ProjectId);

        var access = Access(doc);
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(Profile());
        access.CanSubmitAsync(
                  Arg.Any<AccessProfile>(), doc.DocumentId, doc.SheetDefId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CurrentApprovalStepAsync(doc.DocumentId, doc.SheetDefId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns((ApprovalStepView?)null);

        var methodologies = Substitute.For<IMethodologyStore>();
        methodologies.GetCalculationFreshnessAsync(
                         Arg.Any<long>(), Arg.Any<int>(), Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
                     .Returns(new CalculationFreshness(null, null));

        return new SubmitSheetHandler(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), new WorkflowStore(db), documents,
            Metadata(doc), access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            Headers(), new UnitOfWork(db), User(), clock, new SheetEditGate(db),
            Substitute.For<Ecr.Application.Recalculation.ISubmitRecalculation>(),
            methodologies, new TemplateVersionStore(db), new RegistryStore(db), new AuditWriter(db));
    }

    // ── Допоміжне ────────────────────────────────────────────────────────────

    private static IEnumerable<Exception> Flatten(Exception error)
    {
        for (var e = error; e is not null; e = e.InnerException)
        {
            yield return e;
        }
    }

    private static string RowKeyOf(TestDocument doc, int ordinal) => $"R{ordinal}_{doc.SheetCode["SHEET".Length..]}";

    private static IDocumentHeaderStore Headers()
    {
        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());
        headers.GetValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<int, DocumentHeaderValueData>());
        return headers;
    }

    /// <summary>Доступ дозволено: предмет класу — права БАЗИ, не рішення застосунку про доступ.</summary>
    private static IAccessDecisionService Access(TestDocument doc)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanCreateRowsAsync(
                  Arg.Any<AccessProfile>(), doc.TableInstanceId, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>())
              .Returns(call => (IReadOnlyDictionary<string, NewRowAccess>)call.ArgAt<IReadOnlyCollection<string>>(2)
                  .ToDictionary(k => k, _ => new NewRowAccess(EditDecision.Allow(), new Dictionary<int, EditDecision>()), StringComparer.Ordinal));
        access.CanClearCellsAsync(
                  Arg.Any<AccessProfile>(), doc.TableInstanceId, Arg.Any<PeriodKey>(),
                  Arg.Any<IReadOnlyCollection<CellAddress>>(), Arg.Any<CancellationToken>())
              .Returns(call => (IReadOnlyDictionary<CellAddress, EditDecision>)call
                  .ArgAt<IReadOnlyCollection<CellAddress>>(3).ToDictionary(a => a, _ => EditDecision.Allow()));
        return access;
    }

    private static IMetadataCache Metadata(TestDocument doc)
    {
        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"), Name("Sheet"), 1);
        SetId(sheet, doc.SheetDefId);
        var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{doc.TableDefId}"), Name("Table"), 1,
            TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
        SetId(table, doc.TableDefId);

        var columns = new Dictionary<int, ColumnDef>();
        for (var i = 0; i < doc.ColumnDefIds.Count; i++)
        {
            var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"COL{i + 1}"), Name($"Col {i + 1}"), i + 1,
                i == 0 ? CellDataType.String : CellDataType.Decimal);
            SetId(column, doc.ColumnDefIds[i]);
            table.AddColumn(column);
            columns[doc.ColumnDefIds[i]] = column;
        }

        sheet.AddTable(table);
        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: columns, RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    /// <summary>
    /// ✎ integ-calc-subject (AC-6): прогін розрахунку без документа — старт, запис результатів (послідовність
    /// <c>calc.CalculationResultSeq</c>, CHECK власника), перемикання актуальності під блокуванням періоду, погодження — під
    /// службою без жодного нового гранту (нові об'єкти — лише таблиці <c>calc.CalcSubject*</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-6")]
    public async Task Прогін_розрахунку_без_документа_проходить_під_службою()
    {
        int subjectId, versionId, unitId;
        await using (var admin = database.AdminContext())
        {
            var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
            unitId = await admin.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            var methodology = new Domain.Entities.Calculations.Methodology(EcrCode.Create("LP_" + tag), Name("lowpriv"));
            admin.Methodologies.Add(methodology);
            var source = new Domain.Entities.External.DataSource(
                EcrCode.Create("LPS_" + tag), Name("src"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
            admin.DataSources.Add(source);
            await admin.SaveChangesAsync();
            var version = new Domain.Entities.Calculations.MethodologyVersion(
                methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
            admin.MethodologyVersions.Add(version);
            var subject = new Domain.Entities.Calculations.CalcSubject(
                "LP_" + tag, "lowpriv", source.Id, "SELECT 1 AS EFID", "EFID", null, methodology.Id,
                Domain.Entities.Calculations.CalcSubjectGrain.Event);
            admin.CalcSubjects.Add(subject);
            await admin.SaveChangesAsync();
            (subjectId, versionId) = (subject.Id, version.Id);
        }

        await using (var db = database.LowPrivContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new FixedClock(Now)));
            var runId = await store.StartRunAsync(subjectId, 202602, UserId, Now, CancellationToken.None);
            var output = new CalculationOutput(0, "EF1", [new CalculationOutputValue(versionId, null, "Y", 1.5m, unitId)], []);
            // ✎ fx-calc-subject-followups AC-7: відхилений рядок — рядок calc.CalculationIssue під обмеженим логіном.
            Assert.Equal(
                Application.Ports.CalcSubjectCompleteOutcome.Written,
                await store.CompleteRunAsync(
                    runId, subjectId, 202602, [output], 1, [new Application.Ports.CalcSubjectRejection("EF2", "row.V < 0", 2)], null, null, Now,
                    CancellationToken.None));
            Assert.Equal(1, await db.CalculationIssues.CountAsync(i => i.CalculationRunId == runId && i.CalcSubjectId == subjectId));
            Assert.Equal(
                Application.Ports.CalcSubjectApproveOutcome.Approved,
                await store.ApproveAsync(subjectId, 202602, UserId, Now, CancellationToken.None));
            Assert.Single(await store.ReadResultsAsync(subjectId, 202602, 10, CancellationToken.None));
        }
    }

    /// <summary>
    /// R4: the approval stores the bindings, the readers and the report views read them, the reopening releases them - all with the
    /// rights the service already has (new tables and views, no new procedure).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Approved_bindings_are_stored_read_and_released_by_the_service()
    {
        var doc = await database.ArrangeAsync();
        await using (var admin = database.AdminContext())
        {
            var methodology = new Methodology(EcrCode.Create($"R4LP_{Guid.NewGuid():N}"[..14].ToUpperInvariant()), Name("m"));
            admin.Methodologies.Add(methodology);
            await admin.SaveChangesAsync();
            admin.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, doc.ColumnDefIds[0], methodology.Id, "OUT", "{}"));
            await admin.SaveChangesAsync();
        }

        await using (var db = database.LowPrivContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var content = await new ApprovedContentStore(db).CaptureAsync(doc.SheetDefId, CancellationToken.None);
            var state = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
            state.Submit(UserId, Now);
            state.Approve(UserId, Now);
            state.HoldApprovedContent(content.BindingSetId, content.RowMark);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
        }

        await using (var db = database.LowPrivContext())
        {
            var held = await new MethodologyStore(db).GetResultBindingsAsync(
                doc.DocumentId, [doc.PeriodKey.Value], [doc.TableDefId], present: false, CancellationToken.None);
            Assert.Equal("OUT", Assert.Single(held.Of(doc.PeriodKey.Value, null, doc.TableDefId)).OutputCode);
            _ = await new ApprovedContentStore(db).CountMissingAsync(CancellationToken.None);
            foreach (var view in new[] { "cfg.v_ResultBinding", "arc.v_ResultBindingEff" })
            {
                Assert.True(await ScalarAsync<int>(db, $"SELECT COUNT(*) AS [Value] FROM {view} WHERE TableDefId = {doc.TableDefId}") > 0, view);
            }

            (await db.ApprovalStates.SingleAsync(s => s.DocumentId == doc.DocumentId)).Reopen(UserId, "correction", Now);
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await database.AdminScalarAsync<int>(
            $"SELECT COUNT(*) FROM wf.ApprovalState WHERE DocumentId = {doc.DocumentId} AND ApprovedBindingSetId IS NOT NULL"));
    }

    private static void SetId(object entity, int id) => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p", UserId = UserId, SecurityStamp = "s",
        Permissions = new HashSet<string> { "Document.View" /* PT-8 */ }, Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
    };

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return user;
    }

    private static async Task<T> ScalarAsync<T>(EcrDbContext db, string query)
        => (await db.Database.SqlQueryRaw<T>(query).ToListAsync()).Single();

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }

    /// <summary>Власна база з користувачами служби: повні права за переліком і переліком без одного гранту.</summary>
    public sealed class Database : IAsyncLifetime
    {
        /// <summary>Користувач служби з рівно переліком прав.</summary>
        public const string ServiceUser = "ecr_lowpriv";

        /// <summary>Той самий перелік без <c>EXECUTE</c> на <c>aud.CellChangeTvp</c>.</summary>
        private const string NoCellChangeUser = "ecr_lowpriv_nocellchange";

        /// <summary>Той самий перелік без <c>EXECUTE</c> на <c>rpt.usp_GenerateStableViews</c>.</summary>
        private const string NoStableViewsUser = "ecr_lowpriv_nostableviews";

        /// <summary>The same list without <c>EXECUTE</c> on the procedure of the list of documents.</summary>
        private const string NoIssueCountsUser = "ecr_lowpriv_noissuecounts";

        private readonly SqlServerFixture _sql = SqlServerFixture.WithOwnDatabase("_lowpriv");

        /// <summary>Each session is <see cref="NoIssueCountsUser"/>.</summary>
        public string NoIssueCountsConnectionString { get; private set; } = string.Empty;

        /// <summary>Рядок, кожен сеанс якого — від імені <see cref="ServiceUser"/>.</summary>
        public string LowPrivConnectionString { get; private set; } = string.Empty;

        /// <summary>Рядок, кожен сеанс якого — від імені користувача без гранту на <c>aud.CellChangeTvp</c>.</summary>
        public string NoCellChangeConnectionString { get; private set; } = string.Empty;

        /// <summary>Рядок, кожен сеанс якого — від імені користувача без гранту на <c>rpt.usp_GenerateStableViews</c>.</summary>
        public string NoStableViewsConnectionString { get; private set; } = string.Empty;

        /// <inheritdoc />
        public async Task InitializeAsync()
        {
            await _sql.InitializeAsync();
            await using var connection = new SqlConnection(_sql.ConnectionString);
            await connection.OpenAsync();
            // D-602: користувач служби отримує права так, як їх видає MSI, — членством у ролі ecr_service зі скрипту ролей
            // (installer/Ecr.Installer/DbRoles/ecr-db-roles.sql), тож ці тести доводять достатність саме ролі.
            await using (var roles = connection.CreateCommand())
            {
                roles.CommandText = ServiceAccountGrants.MsiRolesScript();
                roles.Parameters.Add("@ServiceAccount", System.Data.SqlDbType.NVarChar, 256).Value = DBNull.Value;
                roles.Parameters.Add("@LegacyDatabase", System.Data.SqlDbType.NVarChar, 128).Value = DBNull.Value;
                await roles.ExecuteScalarAsync();
            }

            await using (var member = connection.CreateCommand())
            {
                member.CommandText = $"CREATE USER [{ServiceUser}] WITHOUT LOGIN; ALTER ROLE [{ServiceAccountGrants.ServiceRole}] ADD MEMBER [{ServiceUser}];";
                await member.ExecuteNonQueryAsync();
            }

            foreach (var (user, except) in new[] { (NoCellChangeUser, "aud.CellChangeTvp"), (NoStableViewsUser, "rpt.usp_GenerateStableViews"),
                                                (NoIssueCountsUser, DocumentIssueCounts.Procedure) })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"CREATE USER [{user}] WITHOUT LOGIN;" + Environment.NewLine + ServiceAccountGrants.Script(user, except);
                await command.ExecuteNonQueryAsync();
            }

            LowPrivConnectionString = SqlImpersonation.ConnectionStringFor(_sql.ConnectionString, ServiceUser);
            NoCellChangeConnectionString = SqlImpersonation.ConnectionStringFor(_sql.ConnectionString, NoCellChangeUser);
            NoIssueCountsConnectionString = SqlImpersonation.ConnectionStringFor(_sql.ConnectionString, NoIssueCountsUser);
            NoStableViewsConnectionString = SqlImpersonation.ConnectionStringFor(_sql.ConnectionString, NoStableViewsUser);
        }

        /// <inheritdoc />
        public async Task DisposeAsync()
        {
            await _sql.DisposeAsync();
            var master = new SqlConnectionStringBuilder(_sql.ConnectionString) { InitialCatalog = "master", Pooling = false };
            await using var connection = new SqlConnection(master.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                $"IF DB_ID(N'{_sql.DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{_sql.DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_sql.DatabaseName}]; END";
            await command.ExecuteNonQueryAsync();
        }

        /// <summary>Контекст застосунку від імені служби.</summary>
        public EcrDbContext LowPrivContext() => Context(LowPrivConnectionString);

        /// <summary>Контекст від імені власника — підготовка даних, яких документ-конструктор не робить.</summary>
        public EcrDbContext AdminContext() => Context(_sql.ConnectionString);

        /// <summary>Рядок підключення власника (підготовка даних помічниками інших тестів).</summary>
        public string AdminConnectionString => _sql.ConnectionString;

        /// <summary>Контекст на заданий рядок — так само, як його будує застосунок.</summary>
        public static EcrDbContext Context(string connectionString)
            => new(EfWarningGuard.Apply(new DbContextOptionsBuilder<EcrDbContext>()
                .UseSqlServer(connectionString, o => o.MigrationsHistoryTable("__EFMigrationsHistory", "dbo"))).Options);

        /// <summary>Документ (динамічні рядки) — від імені власника.</summary>
        public Task<TestDocument> ArrangeAsync()
            => new TestDocumentBuilder(_sql.ConnectionString)
                .BuildAsync(columnCount: 3, rowCount: 3, rowMode: TableRowMode.Dynamic, ct: CancellationToken.None);

        /// <summary>Скаляр від імені власника (перевірка результату).</summary>
        public async Task<T> AdminScalarAsync<T>(string query)
        {
            await using var connection = new SqlConnection(_sql.ConnectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = query;
            return (T)(await command.ExecuteScalarAsync())!;
        }
    }
}
