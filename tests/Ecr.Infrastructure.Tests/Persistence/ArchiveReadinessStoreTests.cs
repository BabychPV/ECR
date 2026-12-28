using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ project-window (план 12.12, етап 7): готовність року, «не подається», захист меж партицій у
/// <c>arc.usp_ArchiveYear</c>, відмова для року в архіві, відкриття документа архівованого проєкту — на реальному SQL
/// Server. І доказ, що жодна з дій порції не змінює <c>arc.*</c>.
/// </summary>
[Collection("SqlServer")]
public sealed class ArchiveReadinessStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// §10.1–10.2: не поданий аркуш блокує рік, знятий з очікування — ні (і в кампанії лічиться окремо, документ —
    /// готовий); поданий зняття не змінює; повернення в очікування знову блокує.
    /// </summary>
    /// <remarks>
    /// Мутація: у <c>SheetWaiverSql.OuterApply</c> умову рядка складу замінити на <c>w.DocumentSheetId = s.Id</c> (без
    /// «весь документ») — червоний перший <c>Assert.Empty(…Returned)</c>.
    /// </remarks>
    /// <summary>
    /// ✎ Рішення власника 16.12: готовність = усі ПОДАНІ погоджені. Ніколи не поданий аркуш (без рядка стану чи з рядком без
    /// подання) рік не тримає; повернутий у чернетку (поданий колись) і відкликаний — тримають, позначка з <c>SubmittedAt</c>.
    /// </summary>
    /// <remarks>Мутація: у <c>SheetsTemplate</c> віддати <c>EverSubmitted</c> = 0 завжди — червоніє «повернутий тримає».</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.1")]
    public async Task Ніколи_не_поданий_не_блокує_повернутий_і_відкликаний_блокують()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();

        var fresh = chain.DocumentId;
        await SheetAsync(db, chain, fresh, status: null);
        var returned = await DocumentAsync(db, chain, DocumentStatus.Draft);
        var recalled = await NeverOpenedDocumentAsync(db, chain);
        var recalledState = new ApprovalState(recalled, chain.SheetDefId, chain.PeriodKey.Value);
        recalledState.Submit(1, Now);
        recalledState.Recall("PW7", null);
        db.ApprovalStates.Add(recalledState);
        await db.SaveChangesAsync();

        var data = await new ArchiveReadinessStore(db).ReadAsync(chain.ProjectId, Now, CancellationToken.None);
        Assert.False(data.Sheets.Single(s => s.DocumentId == fresh).EverSubmitted);
        Assert.True(data.Sheets.Single(s => s.DocumentId == returned).EverSubmitted);

        var readiness = ArchiveReadinessRule.Evaluate(Facts(data));
        Assert.Equal([returned, recalled], readiness.Returned.Select(s => s.DocumentId).Order());
        Assert.DoesNotContain(fresh, readiness.SubmittedNotApproved.Select(s => s.DocumentId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.1, §10.2")]
    public async Task Не_поданий_блокує_зняття_знімає_блок_а_поданий_лишається_поданим()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var key = chain.PeriodKey.Value;

        // ✎ 16.12: «чернетка» тут — повернута в роботу після подання (блокує); ніколи не подану — див. окремий тест.
        var draft = chain.DocumentId;
        await SheetAsync(db, chain, draft, DocumentStatus.Draft);
        var submitted = await DocumentAsync(db, chain, DocumentStatus.Submitted);
        var approved = await DocumentAsync(db, chain, DocumentStatus.Approved);
        var rejected = await DocumentAsync(db, chain, DocumentStatus.Rejected);
        var store = new ArchiveReadinessStore(db);

        var before = ArchiveReadinessRule.Evaluate(Facts(await store.ReadAsync(chain.ProjectId, Now, CancellationToken.None)));
        Assert.Equal([draft, rejected], before.Returned.Select(s => s.DocumentId).Order());
        Assert.Equal([submitted], before.SubmittedNotApproved.Select(s => s.DocumentId));
        Assert.DoesNotContain(approved, before.Returned.Concat(before.SubmittedNotApproved).Select(s => s.DocumentId));

        // Статуси документа за правилом очікуваного: погоджений — 2.
        var approvedStates = await store.DocumentSheetStatesAsync(chain.ProjectId, approved, CancellationToken.None);
        Assert.Equal(SheetPeriodStatus.ApprovedStatus, Assert.Single(approvedStates).Status);

        // Зняття: чернетка — увесь документ, увесь рік; відхилений — свій рядок складу за період; поданий — рядок у базі є,
        // але правило його не бере (дія таке зняття відхиляє — див. ArchiveReadinessTests).
        var rejectedSheet = await db.DocumentSheets.Where(s => s.DocumentId == rejected).Select(s => s.Id).SingleAsync();
        var submittedSheet = await db.DocumentSheets.Where(s => s.DocumentId == submitted).Select(s => s.Id).SingleAsync();
        var code = Assert.Single(approvedStates).SheetCode;
        Assert.Equal(
            new SheetWaiverTarget(rejected, chain.ProjectId, (await store.FindTargetAsync(rejected, null, CancellationToken.None))!.BusinessKey, true, code),
            await store.FindTargetAsync(rejected, rejectedSheet, CancellationToken.None));
        var other = await store.FindTargetAsync(draft, rejectedSheet, CancellationToken.None);
        Assert.False(other!.SheetIncluded);
        Assert.Null(other.SheetCode);
        var whole = SheetPeriodWaiver.Create(draft, null, null, "Unit idle", 1, Now);
        store.Add(whole);
        store.Add(SheetPeriodWaiver.Create(rejected, rejectedSheet, key, "Not applicable", 1, Now));
        store.Add(SheetPeriodWaiver.Create(submitted, submittedSheet, key, "Direct SQL", 1, Now));
        await db.SaveChangesAsync();

        var after = ArchiveReadinessRule.Evaluate(Facts(await store.ReadAsync(chain.ProjectId, Now, CancellationToken.None)));
        Assert.Empty(after.Returned);
        Assert.Equal([submitted], after.SubmittedNotApproved.Select(s => s.DocumentId));
        Assert.Equal(2, after.WaivedSheets);

        // Кампанія: знятий — не чернетка й не відхилений, окремий лічильник; документ зі знятим аркушем — «готово».
        var page = await new CampaignSummaryStore(db).ListAsync(key, 10_000, CancellationToken.None);
        var row = page.Projects.Single(p => p.ProjectId == chain.ProjectId);
        Assert.Equal((4, 0, 1, 3, 0), (row.Documents, row.Draft, row.Submitted, row.Approved, row.Rejected));
        Assert.Equal((4, 0, 2), (row.Sheets, row.NotSubmittedSheets, row.WaivedSheets));
        var calendar = await new CampaignSummaryStore(db).NotSubmittedSheetsByPeriodAsync(chain.ProjectId, CancellationToken.None);
        Assert.Equal(0, calendar[key]);

        // Повернення в очікування.
        whole.Revoke(Now.AddHours(1), 1);
        await db.SaveChangesAsync();
        var revoked = ArchiveReadinessRule.Evaluate(Facts(await store.ReadAsync(chain.ProjectId, Now, CancellationToken.None)));
        Assert.Equal([draft], revoked.Returned.Select(s => s.DocumentId));
        var listed = Assert.Single(await store.ListActiveWaiversAsync(chain.ProjectId, CancellationToken.None), w => w.DocumentId == rejected);
        // Назва аркуша — локалізований словник каталогу (а не лише код), код лишається окремо без суфікса копії.
        var expectedSheet = await (from ds in db.Set<DocumentSheet>().AsNoTracking()
                                   join sd in db.Set<Ecr.Domain.Entities.Configuration.SheetDef>().AsNoTracking() on ds.SheetDefId equals sd.Id
                                   where ds.Id == rejectedSheet
                                   select new { sd.Code, sd.NameL10n, ds.NameOverrideL10n, ds.CopyOrdinal }).SingleAsync();
        Assert.Equal(expectedSheet.Code, listed.SheetCode);
        Assert.Equal((expectedSheet.NameOverrideL10n ?? expectedSheet.NameL10n).Values, listed.SheetName);
        Assert.Equal(expectedSheet.CopyOrdinal, listed.CopyOrdinal);
        Assert.False(await store.ActiveWaiverExistsAsync(draft, null, null, CancellationToken.None));

        // Друге діюче зняття тієї самої цілі база не приймає (UQ_SheetPeriodWaiver_Active).
        store.Add(SheetPeriodWaiver.Create(rejected, rejectedSheet, key, "Twice", 1, Now));
        var duplicate = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(2601, (duplicate.InnerException as SqlException)?.Number);
    }

    /// <summary>
    /// §10.6 п. 2: діапазон, що не збігається з межами партицій, — <c>THROW 50017</c> ДО журналу й будь-якого запису:
    /// <c>doc.*</c>, <c>arc.*</c> і <c>itg.ArchiveRun</c> не змінились.
    /// </summary>
    /// <remarks>
    /// ⚠ Мутаційна перевірка цього запобіжника на спільній тестовій базі НЕ виконувалась свідомо: без нього процедура
    /// справді звільнила б останню партицію бази.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.6 п. 2")]
    public async Task Межі_партицій_не_збігаються_процедура_відмовляє_без_змін()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var last = await ScalarAsync<int>("""
            SELECT MAX(CAST(rv.value AS int)) FROM sys.partition_range_values rv
            JOIN sys.partition_functions pf ON pf.function_id = rv.function_id WHERE pf.name = N'pf_ByPeriodKey'
            """);
        var afterLast = last % 100 >= 12 ? ((last / 100) + 1) * 100 + 1 : last + 1;

        var fingerprint = await FingerprintAsync(includeHotPartitions: true);

        foreach (var (from, to) in new[] { (202613, 202613), (last, last), (afterLast, afterLast) })
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
                $"EXEC arc.usp_ArchiveYear @ProjectId = {chain.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {from}, @ToPeriodKey = {to}"));
            Assert.True(error.Number == 50017, $"{from}..{to}: {error.Number} {error.Message}");
        }

        ArchiveFingerprint.AssertUnchanged(fingerprint, await FingerprintAsync(includeHotPartitions: true));
    }

    /// <summary>§10.6 п. 1: рік, перенесений в архів, — за останнім завершеним прогоном будь-якого проєкту.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.6 п. 1")]
    public async Task Рік_в_архіві_визначається_за_останнім_завершеним_прогоном_і_створення_відмовляє()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var store = new ArchiveReadinessStore(db);
        const int Year = 2093;

        try
        {
            Assert.Empty(await store.ArchivedPeriodKeysAsync(Year * 100 + 1, Year * 100 + 12, CancellationToken.None));
            await ArchivedYearGuard.EnsureNotArchivedAsync(
                store, new DateOnly(Year, 1, 1), new DateOnly(Year, 12, 31), CancellationToken.None);

            await ExecuteAsync($"""
                INSERT itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
                VALUES ({chain.ProjectId}, N'ToArchive', {Year}01, {Year}12, '2094-01-01T00:00:00', N'Completed'),
                       ({chain.ProjectId}, N'FromArchive', {Year}05, {Year}05, '2094-02-01T00:00:00', N'Completed'),
                       ({chain.ProjectId}, N'FromArchive', {Year}06, {Year}06, '2094-03-01T00:00:00', N'Failed');
                """);

            var archived = await store.ArchivedPeriodKeysAsync(Year * 100 + 1, Year * 100 + 12, CancellationToken.None);
            Assert.Equal(11, archived.Count);
            Assert.DoesNotContain(Year * 100 + 5, archived);
            Assert.Contains(Year * 100 + 6, archived);

            var error = await Assert.ThrowsAsync<Application.Errors.BusinessRuleException>(
                () => ArchivedYearGuard.EnsureNotArchivedAsync(
                    store, new DateOnly(Year, 1, 1), new DateOnly(Year, 12, 31), CancellationToken.None));
            Assert.Equal("err.ECR-PRJ-0422.yearArchived", error.Details!["messageKey"]);
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.ArchiveRun WHERE FromPeriodKey BETWEEN {Year}01 AND {Year}12");
        }
    }

    /// <summary>
    /// §10.6 п. 3: відкриття ще не відкритого документа архівованого проєкту не створює жодного запису; у робочому проєкті
    /// той самий виклик екземпляр створює (контроль, що тест щось перевіряє).
    /// </summary>
    /// <remarks>Мутація: прибрати перевірку <c>ProjectIsArchivedAsync</c> у <c>RowStore</c> — червоний другий блок.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10.6 п. 3")]
    public async Task Відкриття_документа_архівованого_проєкту_не_створює_записів()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var rows = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now));

        var control = await NeverOpenedDocumentAsync(db, chain);
        Assert.Equal(1, await rows.EnsureTableInstancesAsync(control, chain.PeriodKey, CancellationToken.None));

        var neverOpened = await NeverOpenedDocumentAsync(db, chain);
        await ExecuteAsync($"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived} WHERE Id = {chain.ProjectId}");

        var fingerprint = await FingerprintAsync(includeHotPartitions: false);
        Assert.Equal(0, await rows.EnsureTableInstancesAsync(neverOpened, chain.PeriodKey, CancellationToken.None));

        Assert.Equal(0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.TableInstance WHERE DocumentId = {neverOpened}"));
        Assert.Equal(0, await ScalarAsync<int>($"""
            SELECT COUNT(*) FROM doc.TableRow r JOIN doc.TableInstance i ON i.Id = r.TableInstanceId AND i.PeriodKey = r.PeriodKey
             WHERE i.DocumentId = {neverOpened}
            """));
        ArchiveFingerprint.AssertUnchanged(fingerprint, await FingerprintAsync(includeHotPartitions: false));
    }

    /// <summary>
    /// ⛔ Вимога власника: жодного впливу на <c>arc.*</c>. Дії порції — читання готовності, зняття й повернення, зведення
    /// кампанії, ручна позначка «заархівовано» реальним ядром, відкриття документа архівованого проєкту, відмова процедури
    /// за меж партицій, перевірка року в архіві — і відбиток <see cref="ArchiveFingerprint"/> (кожна таблиця <c>arc.*</c>
    /// і <c>itg.ArchiveRun</c>: кількість, <c>CHECKSUM_AGG</c>, SHA-256 рядків на період) до й після однаковий.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "project-window §10 (arc.* незмінний)")]
    public async Task Жодна_дія_порції_не_змінює_arc()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await SheetAsync(db, chain, chain.DocumentId, status: null);
        var neverOpened = await NeverOpenedDocumentAsync(db, chain);

        var arcBefore = await FingerprintAsync(includeHotPartitions: false);
        Assert.Contains(arcBefore.Tables, t => t.StartsWith("arc.", StringComparison.Ordinal));

        var store = new ArchiveReadinessStore(db);
        _ = await store.ReadAsync(chain.ProjectId, Now, CancellationToken.None);
        var waiver = SheetPeriodWaiver.Create(chain.DocumentId, null, null, "Unit idle", 1, Now);
        store.Add(waiver);
        await db.SaveChangesAsync();
        _ = await new CampaignSummaryStore(db).ListAsync(chain.PeriodKey.Value, 10_000, CancellationToken.None);
        waiver.Revoke(Now, 1);
        store.Add(SheetPeriodWaiver.Create(chain.DocumentId, null, chain.PeriodKey.Value, "Idle in month", 1, Now));
        await db.SaveChangesAsync();
        _ = await store.ArchivedPeriodKeysAsync(chain.PeriodKey.Value, chain.PeriodKey.Value, CancellationToken.None);

        // Ручна позначка реальним ядром: проєкт активний, місяць закритий.
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Active} WHERE Id = {chain.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {chain.ProjectId};
            """);
        db.ChangeTracker.Clear();
        var periods = new PeriodStore(db);
        var project = (await periods.FindProjectAsync(chain.ProjectId, CancellationToken.None))!;
        var result = await ProjectArchiving.ArchiveAsync(
            new ProjectArchivingPorts(periods, new UnitOfWork(db), new DocumentPeriodReopenStore(db), store, null, null, null),
            project, ArchiveMode.Manual, 1, "arc-proof", Now, CancellationToken.None);
        Assert.True(result.Archived);
        Assert.Equal(
            (int)ProjectStatus.Archived,
            await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {chain.ProjectId}"));

        var rows = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now));
        Assert.Equal(0, await rows.EnsureTableInstancesAsync(neverOpened, chain.PeriodKey, CancellationToken.None));

        await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
            $"EXEC arc.usp_ArchiveYear @ProjectId = {chain.ProjectId}, @PartOfYear = 1, @FromPeriodKey = 202613, @ToPeriodKey = 202613"));

        ArchiveFingerprint.AssertUnchanged(arcBefore, await FingerprintAsync(includeHotPartitions: false));
    }

    /// <summary>F325: archiving waits for a move to another version and judges what the move has left; a move that has begun and not ended holds the archive off.</summary>
    /// <remarks>
    /// Mutation: drop <c>LockProjectForArchivingAsync</c> in <c>ProjectArchiving.ArchiveAsync</c> - the year is archived with a submitted sheet nobody approved; drop the
    /// question for the mark - the last part is red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Archiving_waits_for_a_move_to_another_version_and_sees_what_it_has_left()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await SheetAsync(db, chain, chain.DocumentId, DocumentStatus.Approved);
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Active} WHERE Id = {chain.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {chain.ProjectId};
            """);

        await using var move = builder.CreateContext();
        await using var transaction = await move.Database.BeginTransactionAsync();
        Assert.NotNull(await new DocumentVersionMigrationStore(move).LockProjectVersionAsync(chain.ProjectId, CancellationToken.None));
        _ = await DocumentAsync(move, chain, DocumentStatus.Submitted);

        var archiving = Task.Run(() => ArchiveAsync(ArchiveMode.Automatic));
        var session = await move.Database.SqlQuery<int>($"SELECT CAST(@@SPID AS int) AS Value").SingleAsync();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (await ScalarAsync<int>($"SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = {session}") == 0)
        {
            Assert.False(archiving.IsCompleted, "The archiving did not wait for the move.");
            Assert.True(DateTime.UtcNow < until, "Nobody waits for the move.");
            await Task.Delay(50);
        }

        await transaction.CommitAsync();
        var result = await archiving;
        Assert.False(result.Archived);
        Assert.Single(result.Readiness!.SubmittedNotApproved);

        await ExecuteAsync($$"""
            UPDATE wf.ApprovalState SET Status = {{(int)DocumentStatus.Approved}} WHERE DocumentId IN (SELECT Id FROM doc.Document WHERE ProjectId = {{chain.ProjectId}});
            UPDATE doc.Project SET ExternalSettingsJson = N'{"migratingTo":1}' WHERE Id = {{chain.ProjectId}};
            """);
        Assert.True((await ArchiveAsync(ArchiveMode.Automatic)) is { Archived: false, VersionMove: true });
        var refused = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => ArchiveAsync(ArchiveMode.Manual));
        Assert.Equal("err.ECR-PRD-0409.archiveVersionMove", refused.Details!["messageKey"]);

        await ExecuteAsync($"UPDATE doc.Project SET ExternalSettingsJson = NULL WHERE Id = {chain.ProjectId}");
        Assert.True((await ArchiveAsync(ArchiveMode.Automatic)).Archived);

        Task<ProjectArchivingResult> ArchiveAsync(ArchiveMode mode) => ArchiveLaterAsync(builder, chain.ProjectId, mode);
    }

    /// <summary>
    /// F328: a write that was first and has not ended is waited for, and the archiving judges what it has left. A submission holds the year
    /// off; a deletion of the returned document lets it go; tables of a first opening are there before the year is archived.
    /// </summary>
    /// <remarks>
    /// Mutation: <c>LockProjectCalendarAsync</c> (<c>UPDLOCK</c>) in <c>ProjectArchiving.ArchiveAsync</c> - "submission" is red: the sheets are
    /// judged before the wait, and the year is archived with a sheet nobody approved.
    /// </remarks>
    [Theory]
    [InlineData("submission", ArchiveMode.Automatic)]
    [InlineData("submission", ArchiveMode.Manual)]
    [InlineData("deletion", ArchiveMode.Automatic)]
    [InlineData("opening", ArchiveMode.Automatic)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Archiving_waits_for_a_write_that_was_first_and_sees_what_it_has_left(string what, ArchiveMode mode)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await SheetAsync(db, chain, chain.DocumentId, DocumentStatus.Approved);
        var other = what == "deletion"
            ? await DocumentAsync(db, chain, DocumentStatus.Draft)
            : await NeverOpenedDocumentAsync(db, chain);
        await ExecuteAsync($"""
            UPDATE doc.Project SET Status = {(int)ProjectStatus.Active} WHERE Id = {chain.ProjectId};
            UPDATE doc.Period SET State = {(int)PeriodState.Closed} WHERE ProjectId = {chain.ProjectId};
            """);

        await using var first = builder.CreateContext();
        await using var transaction = await first.Database.BeginTransactionAsync();
        switch (what)
        {
            case "submission":
                Assert.False(await new DocumentStore(first).IsProjectArchivedUnderLockAsync(other, CancellationToken.None));
                var state = new ApprovalState(other, chain.SheetDefId, chain.PeriodKey.Value);
                state.Submit(1, Now);
                first.ApprovalStates.Add(state);
                await first.SaveChangesAsync();
                break;
            case "deletion":
                var deletion = new DocumentDeletionStore(first);
                Assert.Equal(ProjectStatus.Active, (await deletion.LockFreezeFactsAsync(other, CancellationToken.None)).ProjectStatus);
                await deletion.DeleteAsync(other, CancellationToken.None);
                break;
            default:
                var rows = new RowStore(first, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now));
                Assert.Equal(1, await rows.EnsureTableInstancesAsync(other, chain.PeriodKey, CancellationToken.None));
                break;
        }

        var archiving = await ArchivingRace.CommittedWhileWaitedForAsync(
            sql.ConnectionString, first, () => Record.ExceptionAsync(async () =>
            {
                var result = await ArchiveLaterAsync(builder, chain.ProjectId, mode);
                Assert.Equal(what != "submission", result.Archived);
            }));

        if (mode == ArchiveMode.Manual)
        {
            Assert.Equal(
                "err.ECR-PRD-0409.archiveSubmittedNotApproved",
                Assert.IsType<ConcurrencyConflictException>(archiving).Details!["messageKey"]);
        }
        else
        {
            Assert.Null(archiving);
        }

        Assert.Equal(
            (int)(what == "submission" ? ProjectStatus.Active : ProjectStatus.Archived),
            await ScalarAsync<int>($"SELECT Status FROM doc.Project WHERE Id = {chain.ProjectId}"));
        Assert.Equal(what == "opening" ? 1 : 0, await ScalarAsync<int>($"SELECT COUNT(*) FROM doc.TableInstance WHERE DocumentId = {other}"));
    }

    private static async Task<ProjectArchivingResult> ArchiveLaterAsync(TestDocumentBuilder builder, int projectId, ArchiveMode mode)
    {
        await using var own = builder.CreateContext();
        var periods = new PeriodStore(own);
        return await ProjectArchiving.ArchiveAsync(
            new ProjectArchivingPorts(periods, new UnitOfWork(own), new DocumentPeriodReopenStore(own), new ArchiveReadinessStore(own), null, null, null),
            (await periods.FindProjectAsync(projectId, CancellationToken.None))!, mode, 1, "f325", Now.AddYears(5), CancellationToken.None);
    }

    private static ArchiveReadinessFacts Facts(ArchiveReadinessData data)
        => new(Now.AddYears(2), Now.AddYears(1), [], data);

    /// <summary>
    /// Відбиток <see cref="ArchiveFingerprint"/>: кожна таблиця <c>arc.*</c> і <c>itg.ArchiveRun</c> (за потреби — ще й
    /// партиційовані <c>doc.*</c>) — <c>COUNT_BIG</c>, <c>CHECKSUM_AGG(BINARY_CHECKSUM(*))</c> і SHA-256 рядків на період.
    /// </summary>
    private Task<ArchiveFingerprintSnapshot> FingerprintAsync(bool includeHotPartitions)
        => ArchiveFingerprint.CaptureAsync(
            sql.ConnectionString,
            CancellationToken.None,
            includeHotPartitions ? ["doc.TableInstance", "doc.TableRow", "doc.CellValue"] : null);

    /// <summary>Документ з аркушем у складі, без екземплярів таблиць (ще не відкривали).</summary>
    private static async Task<long> NeverOpenedDocumentAsync(EcrDbContext db, TestDocument chain)
    {
        var document = new Document(chain.ProjectId, $"PW7-{Guid.NewGuid():N}"[..20], 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        db.DocumentSheets.Add(new DocumentSheet(document.Id, chain.SheetDefId));
        await db.SaveChangesAsync();
        return document.Id;
    }

    private static async Task<long> DocumentAsync(EcrDbContext db, TestDocument chain, DocumentStatus status)
    {
        var document = new Document(chain.ProjectId, $"PW7-{Guid.NewGuid():N}"[..20], 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync();
        await SheetAsync(db, chain, document.Id, status);
        return document.Id;
    }

    /// <summary>
    /// Аркуш у складі документа і, за потреби, його стан у періоді (як у <c>CampaignSummaryStoreTests</c>); <c>Draft</c> — подано
    /// й повернуто в роботу, <c>null</c> — ніколи не подавали (рядка стану немає).
    /// </summary>
    private static async Task SheetAsync(EcrDbContext db, TestDocument chain, long documentId, DocumentStatus? status)
    {
        db.DocumentSheets.Add(new DocumentSheet(documentId, chain.SheetDefId));
        if (status is { } target)
        {
            var state = new ApprovalState(documentId, chain.SheetDefId, chain.PeriodKey.Value);
            state.Submit(1, Now);
            if (target == DocumentStatus.Draft)
            {
                state.Reopen(1, "PW7", Now);
            }
            else if (target == DocumentStatus.Approved)
            {
                state.Approve(1, Now);
            }
            else if (target == DocumentStatus.Rejected)
            {
                state.Reject(1, "PW7", Now);
            }

            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync();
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
        command.CommandTimeout = 300;
        var result = await command.ExecuteScalarAsync();
        if (result is null or DBNull)
        {
            return default!;
        }

        return (T)Convert.ChangeType(result, typeof(T), CultureInfo.InvariantCulture);
    }
}
