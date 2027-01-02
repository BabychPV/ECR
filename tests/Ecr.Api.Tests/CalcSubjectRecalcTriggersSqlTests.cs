using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers на РЕАЛЬНОМУ SQL Server: тригерний перерахунок розрахунків-суб'єктів за зміною складу газу
/// (довідник «версія-кейс + рядки складу») і документа-джерела <c>DOCVALUE</c>.
/// </summary>
/// <remarks>
/// <para>
/// Дані — вигадані: довідник кейсів <c>RCASE_*</c> з вікнами чинності (версія A — січень–травень 2097, B — з червня), довідник
/// складу <c>RCOMP_*</c> з первинним ключем «кейс» (рядок складу — частина версії-кейсу, як на live GAS_COMPOSITION «Case +
/// component»). ⛔ Ребер <c>cfg.RegistryUse</c> фікстура НЕ пише — так провізія опублікувала версії 195–199 на live (AC-0).
/// </para>
/// <para>
/// Мутаційні докази (локально, не комітити): (1) у <c>CalcSubjectInputStamp.Compute</c> не пропускати записи поза місяцем —
/// червоніє <see cref="Правка_версії_складу_з_червня_ставить_лише_червень_і_пізніше"/>; (2) у <c>CompositionStampsAsync</c> не
/// додавати довідники скрипта (лише cfg.RegistryUse) — червоніють <see cref="Правка_складу_без_ребер_RegistryUse_ставить_застарілий_відкритий_період"/>
/// і AC-3; (3) не додавати документи-джерела — червоніє <see cref="Зміна_документа_джерела_за_місяць_ставить_лише_цей_місяць"/>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class CalcSubjectRecalcTriggersSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2097, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>AC-0: правка складу, що діє на подію, — відкритий період застарів і перерахований; погоджений пропущено. RED до фіксу.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-0")]
    public async Task Правка_складу_без_ребер_RegistryUse_ставить_застарілий_відкритий_період()
    {
        var f = await ArrangeRegistryAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209703));

        await SetValueAsync(f, f.EntryA, 3m);

        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((1, 1), (sweep.Queued, sweep.ApprovedChanged));
        Assert.Equal(209703, Assert.Single(queued).PeriodKey);

        await RunAsync(f, 209703, userId: null);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209703));
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209704));

        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);
    }

    /// <summary>
    /// AC-3: правка рядка складу версії-кейсу B (з 1 червня) — застарілі лише періоди від червня; правка версії A (до червня) — лише
    /// її місяці.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-3")]
    public async Task Правка_версії_складу_з_червня_ставить_лише_червень_і_пізніше()
    {
        var f = await ArrangeRegistryAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209704);
        await RunAsync(f, 209706);
        await RunAsync(f, 209707);

        await SetValueAsync(f, f.EntryB, 9m);
        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal([209706, 209707], queued.Select(q => q.PeriodKey).Order().ToList());
        Assert.Equal(2, sweep.Queued);

        await RunAsync(f, 209706, userId: null);
        await RunAsync(f, 209707, userId: null);
        await SetValueAsync(f, f.EntryA, 5m);
        queued.Clear();
        _ = await SweepAsync(f, queued);
        Assert.Equal([209704], queued.Select(q => q.PeriodKey).ToList());
    }

    /// <summary>
    /// ✎ огляд #1111 №1: період зі штампом СТАРОГО формату (так на live: sha256 порожнього cfg.RegistryUse), чиї входи змінились
    /// ПІСЛЯ прогону, — застарілий і в черзі (саме дефект live: SG пораховано на старому складі); погоджений — лише «змінено після
    /// погодження»; змін після прогону не було — вихідна точка без перерахунку. ⛔ RED до фіксу: вихідна точка для всіх — 0 у черзі.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-0")]
    public async Task Штамп_старого_формату_зі_зміною_після_прогону_застарілий_інакше_вихідна_точка()
    {
        var f = await ArrangeRegistryAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await RunAsync(f, 209705);
        await ApproveAsync(f, 209705);

        var legacy = new string('e', 64);
        await LegacyAsync(f, 209703, legacy, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await LegacyAsync(f, 209704, legacy, new DateTime(2999, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await LegacyAsync(f, 209705, legacy, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        await SetValueAsync(f, f.EntryA, 3m);

        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal([209703], queued.Select(q => q.PeriodKey).ToList());
        Assert.Equal(1, sweep.ApprovedChanged);

        await using var db = f.Builder.CreateContext();
        var stamps = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == f.SubjectId)
            .ToDictionaryAsync(p => p.PeriodKey, p => p.CompositionStamp);
        Assert.True(CalcSubjectInputStamp.IsCurrentFormat(stamps[209704]), "без змін після прогону — вихідна точка");
        Assert.Equal(legacy, stamps[209703]);
        Assert.Equal(legacy, stamps[209705]);
    }

    /// <summary>
    /// ✎ огляд #1111 №2: записи довідників — у спільному кеші: повторний штамп без змін не читає записів (лише токени);
    /// правка значення довідника складу перечитує ЛИШЕ його, не довідник кейсів.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Записи_довідників_читаються_раз_на_зміну_довідника()
    {
        var f = await ArrangeRegistryAsync();
        var cache = new CalcSubjectRegistryFactsCache();

        var first = await StampAsync(f, cache, 209703);
        Assert.Equal(2, cache.Loads);
        Assert.Equal(first, await StampAsync(f, cache, 209703));
        Assert.Equal(2, cache.Loads);

        await SetValueAsync(f, f.EntryA, 3m);
        Assert.NotEqual(first, await StampAsync(f, cache, 209703));
        Assert.Equal(3, cache.Loads);
    }

    /// <summary>
    /// fx-methodology-substance-registry-use: the first sweep after the upgrade. The methodology of the subject has a substance list whose
    /// use was not recorded until now. Months calculated after the last change of that registry: nothing is queued or marked. Months
    /// calculated before it: the open one is queued, the approved one is only marked (visible on the periods page, i.e. Stale).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-methodology-substance-registry-use")]
    public async Task First_sweep_after_the_upgrade_takes_only_months_older_than_the_substance_change()
    {
        var f = await ArrangeRegistryAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        foreach (var period in new[] { 209702, 209703, 209704, 209705 })
        {
            await RunAsync(f, period);
        }

        await ApproveAsync(f, 209704);
        await ApproveAsync(f, 209705);
        _ = await AddSubstanceAsync(f);
        await CalculatedAsync(f, new DateTime(2999, 1, 1, 0, 0, 0, DateTimeKind.Utc), 209702, 209704);
        await CalculatedAsync(f, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc), 209703, 209705);

        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal([209703], queued.Select(q => q.PeriodKey).ToList());
        Assert.Equal(1, sweep.ApprovedChanged);
        Assert.Equal([209705], await StaleStampsAsync(f)); // 209703 is already queued: its run writes the new stamp
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209705));
    }

    /// <summary>
    /// After the upgrade: an edited substance code queues the open month and only marks the approved one; the record alone queues
    /// nothing. Red without the separate stamp format: every open month is queued right after the upgrade.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-methodology-substance-registry-use")]
    public async Task Edited_substance_queues_the_open_month_and_only_marks_the_approved_one()
    {
        var f = await ArrangeRegistryAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);
        var entryId = await AddSubstanceAsync(f);
        await CalculatedAsync(f, new DateTime(2999, 1, 1, 0, 0, 0, DateTimeKind.Utc), 209703, 209704);

        var queued = new List<CalcSubjectRunRequest>();
        var upgrade = await SweepAsync(f, queued);
        Assert.Equal((0, 0), (upgrade.Queued, upgrade.ApprovedChanged));
        Assert.Empty(await StaleStampsAsync(f));

        await using (var db = f.Builder.CreateContext())
        {
            (await db.RegistryValues.SingleAsync(v => v.RegistryEntryId == entryId)).Set(CellDataType.Decimal, 302m, null);
            await db.SaveChangesAsync();
        }

        var edited = await SweepAsync(f, queued);
        Assert.Equal((1, 1), (edited.Queued, edited.ApprovedChanged));
        Assert.Equal(209703, Assert.Single(queued).PeriodKey);
        Assert.Equal([209703, 209704], await StaleStampsAsync(f));
    }

    /// <summary>A substance list on the subject's version and its record, as the start-up backfill writes it.</summary>
    private static async Task<long> AddSubstanceAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var substances = new RegistryDef(EcrCode.Create("RSUB_" + tag), Name("substances"), isTemporal: false);
        db.RegistryDefs.Add(substances);
        await db.SaveChangesAsync();
        var code = new RegistryFieldDef(substances.Id, EcrCode.Create("SUBSTANCE_CODE"), Name("code"), CellDataType.Decimal, 1).InRole("substance.code");
        var entry = Entry(substances.Id, "S1", null, null);
        db.RegistryFieldDefs.Add(code);
        db.RegistryEntries.Add(entry);
        await db.SaveChangesAsync();
        db.RegistryValues.Add(Value(entry.Id, code.Id, CellDataType.Decimal, 301m));
        db.MethodologySubstances.Add(new MethodologySubstance(f.VersionId, entry.Id));
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(f.VersionId, MethodologyImplicitRegistryUses.Substances, substances.Id, null));
        await db.SaveChangesAsync();
        return entry.Id;
    }

    private static async Task CalculatedAsync(Fixture f, DateTime at, params int[] periodKeys)
    {
        await using var db = f.Builder.CreateContext();
        Assert.Equal(periodKeys.Length, await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == f.SubjectId && periodKeys.Contains(p.PeriodKey))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CalculatedAt, at)));
    }

    /// <summary>Periods the screens show as calculated on other inputs.</summary>
    private static async Task<List<int>> StaleStampsAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        var periods = await db.CalcSubjectPeriods.AsNoTracking().Where(p => p.CalcSubjectId == f.SubjectId).ToListAsync();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)));
        var current = await store.CompositionStampsAsync(f.SubjectId, [.. periods.Select(p => p.PeriodKey)], default);
        return [.. periods
            .Where(p => CalcSubjectInputStamp.Compare(p.CompositionStamp, current[p.PeriodKey]) == CalcSubjectStampVerdict.Stale)
            .Select(p => p.PeriodKey)
            .Order()];
    }

    private static async Task<string> StampAsync(Fixture f, CalcSubjectRegistryFactsCache cache, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)), null, cache);
        return (await store.CompositionStampsAsync(f.SubjectId, [periodKey], default))[periodKey];
    }

    private static async Task LegacyAsync(Fixture f, int periodKey, string stamp, DateTime calculatedAt)
    {
        await using var db = f.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE calc.CalcSubjectPeriod SET CompositionStamp = {stamp}, CalculatedAt = {calculatedAt} WHERE CalcSubjectId = {f.SubjectId} AND PeriodKey = {periodKey}"));
    }

    /// <summary>
    /// AC-2: значення документа-джерела (будь-який шаблон <c>DOCVALUE</c>) за травень змінилися (правка чи затвердження в стані
    /// «лише затверджене») — застарілий лише травень суб'єкта з тим самим проєктом; погоджений травень не ставиться.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-2")]
    public async Task Зміна_документа_джерела_за_місяць_ставить_лише_цей_місяць()
    {
        var f = await ArrangeSourceDocumentAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(4, 2m);
        f.Documents.Set(5, 2m);
        await RunAsync(f, 209704);
        await RunAsync(f, 209705);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209705));

        f.Documents.Set(5, 4m);
        var queued = new List<CalcSubjectRunRequest>();
        Assert.Equal(1, (await SweepAsync(f, queued)).Queued);
        Assert.Equal(209705, Assert.Single(queued).PeriodKey);
        await RunAsync(f, 209705, userId: null);
        Assert.Equal(["EF1|40"], await CurrentShapeAsync(f, 209705));

        // Погоджений травень — лише «змінено після погодження».
        await ApproveAsync(f, 209705);
        f.Documents.Set(5, 6m);
        queued.Clear();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((0, 1), (sweep.Queued, sweep.ApprovedChanged));
    }

    /// <summary>
    /// ✎ project-window (етап 4, §7.7; рішення 15-A): проєкт документів-джерел запуск бере із запису на РІК періоду
    /// (<c>calc.CalcSubjectSourceProject</c>), стара колонка <c>calc.CalcSubject.SourceProjectId</c> не читається. Року без
    /// запису — відмова <c>ECR-CALC-4091 sourceProjectMissing</c> (прогін Failed, результатів немає) замість мовчазних порожніх
    /// входів; запис на рік з'явився — той самий період рахується (парний «дозволено»).
    /// </summary>
    /// <remarks>
    /// Мутації (локально): запуск знову читає стару колонку — червоніє «2097 рахується з порожньою колонкою» й «2098 відмовляє
    /// попри колонку»; прибрати відмову Missing — червоніє <c>ThrowsAsync</c>.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Проєкт_джерело_береться_за_роком_періоду_а_рік_без_запису_відмовляє_з_поясненням()
    {
        var f = await ArrangeSourceDocumentAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(5, 2m);

        // Рік запису: рахується як доти — і тоді, коли стару колонку спорожнено (її не читають).
        await RunAsync(f, 209705);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209705));
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE calc.CalcSubject SET SourceProjectId = NULL WHERE Id = {f.SubjectId}"));
        }

        f.Documents.Set(5, 3m);
        await RunAsync(f, 209705);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209705));

        // Інший рік: запису немає — відмова, хоча стара колонка знову вказує на проєкт.
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE calc.CalcSubject SET SourceProjectId = {f.Documents.ProjectId} WHERE Id = {f.SubjectId}"));
        }

        var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => RunAsync(f, 209805));
        Assert.Equal(Ecr.Domain.Errors.ErrorCodes.CalcSubjectSourceProject, refused.ErrorCode);
        Assert.Equal(RunCalcSubjectHandler.SourceProjectMissingKey, refused.Details!["messageKey"]);
        Assert.Equal("2098", refused.Details!["year"]);
        Assert.Empty(await CurrentShapeAsync(f, 209805));
        await using (var db = f.Builder.CreateContext())
        {
            var run = await db.CalculationRuns.AsNoTracking().SingleAsync(r => r.CalcSubjectId == f.SubjectId && r.PeriodKey == 209805);
            Assert.Equal("Failed", run.Status);
            Assert.Contains("2098", run.ErrorMessage, StringComparison.Ordinal);

            // Дозволено: запис на 2098 рік з'явився — період рахується.
            db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(f.SubjectId, 2098, f.Documents.ProjectId));
            await db.SaveChangesAsync();
        }

        await RunAsync(f, 209805);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209805));
    }

    /// <summary>
    /// ✎ project-window (екран «рік → проєкт-джерело»): запис на рік, доданий З ЕКРАНА (служба <see cref="CalcSubjectService"/>,
    /// справжні права й сховище), знімає відмову <c>ECR-CALC-4091</c> — період того року рахується з документів цього проєкту.
    /// </summary>
    /// <remarks>Мутація (локально): у <c>CalcSubjectStore.SetSourceYearAsync</c> не додавати запис — червоніє другий запуск.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Запис_року_доданий_з_екрана_знімає_відмову_запуску_періоду_цього_року()
    {
        var f = await ArrangeSourceDocumentAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(5, 3m);

        var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => RunAsync(f, 209805));
        Assert.Equal(Ecr.Domain.Errors.ErrorCodes.CalcSubjectSourceProject, refused.ErrorCode);
        Assert.Equal(RunCalcSubjectHandler.SourceProjectMissingKey, refused.Details!["messageKey"]);

        int userId;
        await using (var db = f.Builder.CreateContext())
        {
            // Проєкт будівника — 2026 рік; підпис року 2098 робить його проєктом 2098 року (правило року — як у міграції 4f).
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET [Year] = 2098 WHERE Id = {f.Documents.ProjectId}"));

            var name = $"sy_{Guid.NewGuid():N}"[..20];
            var user = new Ecr.Domain.Entities.Security.User(name, name, AuthProvider.Local);
            user.SetPassword(new Ecr.Infrastructure.Security.PasswordHasher().Hash($"T-{Guid.NewGuid():N}!"));
            var role = new Ecr.Domain.Entities.Security.Role(EcrCode.Create($"SY_{Guid.NewGuid():N}"[..24]), Name("source years"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            db.RolePermissions.Add(new Ecr.Domain.Entities.Security.RolePermission(role.Id, CalcSubjectStreamService.ManagePermission));
            db.RolePermissions.Add(new Ecr.Domain.Entities.Security.RolePermission(role.Id, CalcSubjectStreamService.SourceBindingPermission));
            db.RoleAssignments.Add(new Ecr.Domain.Entities.Security.RoleAssignment(role.Id, user.Id, null));
            db.ResourceGrants.Add(new Ecr.Domain.Entities.Security.ResourceGrant(role.Id, ResourceKind.Project, f.Documents.ProjectId, GrantLevel.Read));
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        await using (var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), userId))
        await using (var scope = provider.CreateAsyncScope())
        {
            var years = await scope.ServiceProvider.GetRequiredService<CalcSubjectService>()
                .SetSourceYearAsync(f.SubjectId, 2098, f.Documents.ProjectId, "Проєкт 2098 року", CancellationToken.None);
            Assert.Contains(years.Items, y => y.Year == 2098 && y.ProjectId == f.Documents.ProjectId);
        }

        await RunAsync(f, 209805);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209805));
    }

    /// <summary>
    /// ✎ project-window (рішення власника): «якщо користувач перевідкрив місяць і ми в періоді (з офсетом), то оновлення даних
    /// та їх перерахунок має бути дозволено». Наскрізно службами застосунку на справжньому SQL: місяць погоджено — заміна
    /// проєкту року відмовляє 409; місяць повернуто в роботу (вікно проєкту-власника відкрите) — заміна проходить, запуск
    /// місяця не дає <c>ECR-CALC-4091</c> і рахує з документів НОВОГО проєкту.
    /// </summary>
    /// <remarks>
    /// Мутації (локально): у <c>CalcSubjectService.SetSourceYearAsync</c> не відмовляти на погоджених місяцях — червоний
    /// перший крок; у <c>CalcSubjectStore.SetSourceYearAsync</c> не оновлювати проєкт наявного запису — останній прогін
    /// дає старе число (EF1|20 замість EF1|50).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Погоджений_місяць_тримає_проєкт_року_а_повернутий_у_роботу_рахується_з_нового_проєкту()
    {
        var f = await ArrangeSourceDocumentAsync();
        var first = f.Documents.ProjectId;
        var second = (await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync()).ProjectId;
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(3, 2m);
        f.Documents.SetOther(second, 3, 5m);

        int userId;
        await using (var db = f.Builder.CreateContext())
        {
            // Обидва проєкти — 2097 рік (кандидатів на рік кілька); перший — власник місяців потоку, його вікно відкрите на Now.
            Assert.Equal(2, await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE doc.Project
                   SET PeriodStart = '2097-01-01', PeriodEnd = '2097-12-31', WindowOffsetDays = 45, TimeZoneId = N'UTC'
                 WHERE Id IN ({first}, {second})
                """));
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays) VALUES ({f.SubjectId}, {first}, 0, 0)"));

            var name = $"sy_{Guid.NewGuid():N}"[..20];
            var user = new Ecr.Domain.Entities.Security.User(name, name, AuthProvider.Local);
            user.SetPassword(new Ecr.Infrastructure.Security.PasswordHasher().Hash($"T-{Guid.NewGuid():N}!"));
            var role = new Ecr.Domain.Entities.Security.Role(EcrCode.Create($"SY_{Guid.NewGuid():N}"[..24]), Name("source years"));
            db.Users.Add(user);
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in new[]
                     {
                         CalcSubjectStreamService.ManagePermission, CalcSubjectStreamService.SourceBindingPermission,
                         ReopenCalcSubjectPeriodHandler.Permission,
                     })
            {
                db.RolePermissions.Add(new Ecr.Domain.Entities.Security.RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new Ecr.Domain.Entities.Security.RoleAssignment(role.Id, user.Id, null));
            db.ResourceGrants.Add(new Ecr.Domain.Entities.Security.ResourceGrant(role.Id, ResourceKind.Project, first, GrantLevel.Read));
            db.ResourceGrants.Add(new Ecr.Domain.Entities.Security.ResourceGrant(role.Id, ResourceKind.Project, second, GrantLevel.Read));
            await db.SaveChangesAsync();
            userId = user.Id;
        }

        // Пораховано з першого проєкту й погоджено.
        await RunAsync(f, 209703);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209703));
        await ApproveAsync(f, 209703);

        async Task<T> AsUserAsync<T>(Func<IServiceProvider, Task<T>> act)
        {
            await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), userId);
            await using var scope = provider.CreateAsyncScope();
            return await act(scope.ServiceProvider);
        }

        async Task<int> ProjectOfYearAsync()
        {
            await using var db = f.Builder.CreateContext();
            return await db.CalcSubjectSourceProjects.AsNoTracking()
                .Where(x => x.CalcSubjectId == f.SubjectId && x.Year == 2097).Select(x => x.ProjectId).SingleAsync();
        }

        // ⛔ Погоджений місяць: заміна проєкту року — 409, запис і числа на місці.
        var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => AsUserAsync(sp =>
            sp.GetRequiredService<CalcSubjectService>().SetSourceYearAsync(f.SubjectId, 2097, second, "Документи перенесено", CancellationToken.None)));
        Assert.Equal(Ecr.Domain.Errors.ErrorCodes.MethodologyConflict, refused.ErrorCode);
        Assert.Equal(CalcSubjectService.SourceYearApprovedKey, refused.Details!["messageKey"]);
        Assert.Equal("209703", refused.Details!["periods"]);
        Assert.Equal(first, await ProjectOfYearAsync());

        // Місяць повернуто в роботу: вікно проєкту-власника (2097 рік + 45 днів) на 10.03.2097 відкрите.
        var reopened = await AsUserAsync(sp =>
            sp.GetRequiredService<ReopenCalcSubjectPeriodHandler>().HandleAsync(f.SubjectId, 209703, "Виправлення джерела", CancellationToken.None));
        Assert.Equal("Open", reopened.Status);

        // Тепер заміна проходить — із причиною в журналі.
        var years = await AsUserAsync(sp =>
            sp.GetRequiredService<CalcSubjectService>().SetSourceYearAsync(f.SubjectId, 2097, second, " Документи перенесено ", CancellationToken.None));
        Assert.Contains(years.Items, y => y.Year == 2097 && y.ProjectId == second && y.ApprovedMonths == 0);
        Assert.Equal(second, await ProjectOfYearAsync());
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.SqlQuery<int>(
                $"""
                SELECT COUNT(*) AS Value FROM aud.StructureChange
                 WHERE EntityType = N'CalcSubjectSourceProject' AND EntityId = {f.SubjectId} AND Operation = N'Set'
                   AND ChangeReason = N'Документи перенесено' AND ChangedByUserId = {userId}
                """).SingleAsync());
        }

        // Запуск місяця: не 4091, і входи — з документів нового проєкту (5, а не 2).
        await RunAsync(f, 209703);
        Assert.Equal(["EF1|50"], await CurrentShapeAsync(f, 209703));
    }

    /// <summary>
    /// ✎ project-window (§7.7): проєкт-джерело року в архіві (або архівується) — явна відмова
    /// <c>ECR-CALC-4091 sourceProjectArchived</c> (читачі HSE400 про архів ще не знають — етап 7); чинні числа періоду
    /// лишаються; проєкт знову чинний — період рахується.
    /// </summary>
    [Theory]
    [InlineData("Status")]
    [InlineData("IsArchiving")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Архівний_проєкт_джерело_відмовляє_явно_а_чинний_рахується(string how)
    {
        var f = await ArrangeSourceDocumentAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(5, 2m);
        await RunAsync(f, 209705);

        int status;
        await using (var db = f.Builder.CreateContext())
        {
            status = await db.Database.SqlQuery<int>($"SELECT CAST(Status AS int) AS Value FROM doc.Project WHERE Id = {f.Documents.ProjectId}").SingleAsync();
            _ = how == "Status"
                ? await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET Status = {(int)ProjectStatus.Archived} WHERE Id = {f.Documents.ProjectId}")
                : await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET IsArchiving = 1 WHERE Id = {f.Documents.ProjectId}");
        }

        try
        {
            f.Documents.Set(5, 4m);
            var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => RunAsync(f, 209705));
            Assert.Equal(Ecr.Domain.Errors.ErrorCodes.CalcSubjectSourceProject, refused.ErrorCode);
            Assert.Equal(RunCalcSubjectHandler.SourceProjectArchivedKey, refused.Details!["messageKey"]);
            Assert.NotNull(refused.Details!["projectCode"]);
            Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209705));
        }
        finally
        {
            await using var db = f.Builder.CreateContext();
            _ = await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET Status = {status}, IsArchiving = 0 WHERE Id = {f.Documents.ProjectId}");
        }

        await RunAsync(f, 209705);
        Assert.Equal(["EF1|40"], await CurrentShapeAsync(f, 209705));
    }

    /// <summary>
    /// ✎ calc-pi-2b (item 7): ребро <see cref="CalcSubjectEdgeKind.ReferenceStream"/> — скрипт читає довідковий потік
    /// <c>STREAMVALUE</c>; новий рядок потоку з часом у березні робить застарілим відкритий березень (перерахунок бере нове
    /// значення), погоджений квітень лише лічиться; рядок червня березня й квітня не чіпає. RED до фіксу (потоку не було в штампі).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "CALC-PI-AC-L")]
    public async Task Зміна_рядків_довідкового_потоку_ставить_залежні_відкриті_періоди()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var stream = "RREF_" + tag;
        int subjectId, versionId;
        await using (var db = builder.CreateContext())
        {
            var text = $"rows from FLERT;\nvar lim = STREAMVALUE(\"{stream}\", \"Limit\", period.End);\noutput Y: kg = row.Volume * lim;";
            (subjectId, versionId) = await SubjectAsync(db, tag, text, projectId: null);
            var owner = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == subjectId);
            var entity = new SourceEntity(owner.DataSourceId, "RREFV_" + tag, RegistrySourceKind.External, SourceEntityKind.TemplateView);
            db.SourceEntities.Add(entity);
            await db.SaveChangesAsync();

            // Справжній довідковий потік (міграція CalcSubjectReferenceStreams): без методології, лише рядки джерела.
            db.CalcSubjects.Add(new CalcSubject(
                stream, "Reference " + tag, owner.DataSourceId, string.Empty, "K", "T", null, CalcSubjectGrain.Event, null,
                new CalcSubjectStreamSettings(entity.Id, "K", null, null, null, null, null, CalcSubjectUnpackKind.None, null, null, false, null)));
            await db.SaveChangesAsync();
        }

        var f = new Fixture(builder, subjectId, versionId, 0, 0, 0, 0, new FakeTableSource(), new FakeSourceDocuments(string.Empty));
        await ReferenceRowAsync(f, stream, "L1", new DateTime(2097, 3, 1), 2m);
        f.Source.Rows = [Row("EF1", 10m)];
        await RunAsync(f, 209703);
        await RunAsync(f, 209704);
        await ApproveAsync(f, 209704);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209703));

        await ReferenceRowAsync(f, stream, "L2", new DateTime(2097, 3, 20), 4m);
        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((1, 1), (sweep.Queued, sweep.ApprovedChanged));
        Assert.Equal(209703, Assert.Single(queued).PeriodKey);
        await RunAsync(f, 209703, userId: null);
        Assert.Equal(["EF1|40"], await CurrentShapeAsync(f, 209703));

        // Сам довідковий потік не рахується (AC-L): прогін відмовляє ключем 0409.
        int referenceId;
        await using (var db = builder.CreateContext())
        {
            referenceId = await db.CalcSubjects.Where(s => s.Code == stream).Select(s => s.Id).SingleAsync();
        }

        await using (var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>()))
        await using (var scope = provider.CreateAsyncScope())
        {
            var refused = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => scope.ServiceProvider
                .GetRequiredService<RunCalcSubjectHandler>().RunAsync(referenceId, 209703, 7, CancellationToken.None));
            Assert.Equal(RunCalcSubjectHandler.ReferenceKey, refused.Details!["messageKey"]);
        }

        // Рядок червня as-of березня й квітня не видно — нічого не ставиться.
        await ReferenceRowAsync(f, stream, "L3", new DateTime(2097, 6, 2), 9m);
        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);
    }

    private static async Task ReferenceRowAsync(Fixture f, string stream, string key, DateTime time, decimal limit)
    {
        await using var db = f.Builder.CreateContext();
        var streamId = await db.CalcSubjects.Where(s => s.Code == stream).Select(s => s.Id).SingleAsync();
        var row = new CalcSubjectSourceRow(streamId, key);
        var json = CalcSubjectValues.ToJson([new("K", key), new("Limit", limit)]);
        row.Set(key, DateTime.SpecifyKind(time, DateTimeKind.Utc), (time.Year * 100) + time.Month, time, null, json, CalcSubjectValues.Hash(json), Now);
        db.CalcSubjectSourceRows.Add(row);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-0, AC-3): документ-джерело за травень ЗАТВЕРДИЛИ без зміни значень — відкритий травень
    /// застарів і в черзі, погоджений квітень — лише «змінено після погодження»; після перерахунку повторний прохід і дубль події
    /// (той самий момент) нічого не ставлять, лише повернення в роботу — нічого, повторне затвердження після повернення — ще раз
    /// один перерахунок; затвердження однієї частини разом із поверненням іншої (кількість та сама) — теж один перерахунок.
    /// ⛔ RED до фіксу: штамп зі значень не змінюється — 0 у черзі; на версії з кількістю — останні два кроки дають 0.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-0")]
    public async Task Затвердження_джерела_без_зміни_значень_ставить_відкритий_період_один_раз()
    {
        var f = await ArrangeSourceDocumentAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(4, 2m);
        f.Documents.Set(5, 2m);
        await RunAsync(f, 209704);
        await RunAsync(f, 209705);
        await ApproveAsync(f, 209704);

        f.Documents.Approve(4);
        f.Documents.Approve(5);
        var queued = new List<CalcSubjectRunRequest>();
        var sweep = await SweepAsync(f, queued);
        Assert.Equal((1, 1), (sweep.Queued, sweep.ApprovedChanged));
        Assert.Equal(209705, Assert.Single(queued).PeriodKey);

        await RunAsync(f, 209705, userId: null);
        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);

        // AC-3: лише повернення в роботу — нічого; повторне затвердження після повернення — новий момент, один перерахунок.
        f.Documents.Reopen(5);
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);
        f.Documents.Approve(5);
        Assert.Equal(1, (await SweepAsync(f, queued)).Queued);
        Assert.Equal(209705, Assert.Single(queued).PeriodKey);
        await RunAsync(f, 209705, userId: null);
        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);

        // Погашення: затвердили другу частину травня і повернули першу — кількість та сама, але затвердження нове.
        f.Documents.Approve(5, part: 2);
        f.Documents.Reopen(5, part: 1);
        Assert.Equal(1, (await SweepAsync(f, queued)).Queued);
        await RunAsync(f, 209705, userId: null);
        queued.Clear();
        Assert.Equal(0, (await SweepAsync(f, queued)).Queued);
    }

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (огляд #1111 MED-1): після викатки період зі штампом попереднього формату <c>s2</c> і тими
    /// самими значеннями — вихідна точка (новий штамп без перерахунку, навіть коли джерело затверджене); з іншими значеннями —
    /// застарілий. ⛔ Доказ: у <c>Compare</c> вважати s2 «невідомим» чи «застарілим» — червоне (усі в черзі або жодного).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Acceptance", "AC-1")]
    public async Task Штамп_s2_після_викатки_вихідна_точка_без_масового_перерахунку()
    {
        var f = await ArrangeSourceDocumentAsync();
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(4, 2m);
        f.Documents.Set(5, 2m);
        await RunAsync(f, 209704);
        await RunAsync(f, 209705);
        f.Documents.Approve(4);
        f.Documents.Approve(5);

        await using (var db = f.Builder.CreateContext())
        {
            var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)), f.Documents);
            var current = await store.CompositionStampsAsync(f.SubjectId, [209704, 209705], default);
            await LegacyAsync(f, 209704, "s2" + current[209704][18..] + new string('0', 16), new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            await LegacyAsync(f, 209705, "s2" + new string('0', 62), new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        var queued = new List<CalcSubjectRunRequest>();
        _ = await SweepAsync(f, queued);
        Assert.Equal([209705], queued.Select(q => q.PeriodKey).ToList());

        await using var check = f.Builder.CreateContext();
        var april = await check.CalcSubjectPeriods.AsNoTracking()
            .SingleAsync(p => p.CalcSubjectId == f.SubjectId && p.PeriodKey == 209704);
        Assert.True(CalcSubjectInputStamp.IsCurrentFormat(april.CompositionStamp), "s2 з тими самими значеннями — вихідна точка s3");
    }

    // ─── Допоміжне ────────────────────────────────────────────────────────────

    private sealed record Fixture(
        TestDocumentBuilder Builder,
        int SubjectId,
        int VersionId,
        int CompositionId,
        long EntryA,
        long EntryB,
        int FieldId,
        FakeTableSource Source,
        FakeSourceDocuments Documents);

    private async Task<Fixture> ArrangeRegistryAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        // Версії-кейси з вікнами (як STREAM_CASE): A — [2097-01-01, 2097-06-01), B — [2097-06-01, ∞).
        var cases = new RegistryDef(EcrCode.Create("RCASE_" + tag), Name("cases"), isTemporal: false);
        var composition = new RegistryDef(EcrCode.Create("RCOMP_" + tag), Name("composition"), isTemporal: false);
        db.RegistryDefs.AddRange(cases, composition);
        await db.SaveChangesAsync();
        var caseA = Entry(cases.Id, "A", new DateOnly(2097, 1, 1), new DateOnly(2097, 6, 1));
        var caseB = Entry(cases.Id, "B", new DateOnly(2097, 6, 1), null);
        db.RegistryEntries.AddRange(caseA, caseB);

        // Кейс знаходять за потоком (первинний ключ STREAM): чинна на дату рядка версія — A чи B.
        var stream = new RegistryFieldDef(cases.Id, EcrCode.Create("STREAM"), Name("stream"), CellDataType.Int, 1);
        stream.Update(Name("stream"), 1, isRequired: true);
        db.RegistryFieldDefs.Add(stream);

        // Рядки складу без власних вікон; первинний ключ — посилання на кейс (рядок — частина версії).
        var factor = new RegistryFieldDef(composition.Id, EcrCode.Create("FACTOR"), Name("factor"), CellDataType.Decimal, 1);
        var caseField = new RegistryFieldDef(composition.Id, EcrCode.Create("CASE"), Name("case"), CellDataType.Lookup, 2);
        caseField.PointTo(cases.Id);
        caseField.Update(Name("case"), 2, isRequired: true);
        db.RegistryFieldDefs.AddRange(factor, caseField);
        var c1 = Entry(composition.Id, "C1", null, null);
        var c2 = Entry(composition.Id, "C2", null, null);
        db.RegistryEntries.AddRange(c1, c2);
        await db.SaveChangesAsync();
        db.RegistryKeyDefs.Add(new RegistryKeyDef(cases.Id, EcrCode.Create("PK"), Name("pk"), [stream], isPrimary: true, ignoreCase: true, 1, Now));
        db.RegistryKeyDefs.Add(new RegistryKeyDef(composition.Id, EcrCode.Create("PK"), Name("pk"), [caseField], isPrimary: true, ignoreCase: true, 1, Now));
        db.RegistryValues.AddRange(
            Value(caseA.Id, stream.Id, CellDataType.Int, 1),
            Value(caseB.Id, stream.Id, CellDataType.Int, 1),
            Value(c1.Id, factor.Id, CellDataType.Decimal, 2m),
            Value(c1.Id, caseField.Id, CellDataType.Lookup, caseA.Id),
            Value(c2.Id, factor.Id, CellDataType.Decimal, 7m),
            Value(c2.Id, caseField.Id, CellDataType.Lookup, caseB.Id));
        await db.SaveChangesAsync();

        // ⛔ Без cfg.RegistryUse: ребро має вивести сам скрипт.
        var text = $"rows from FLERT;\nvar factor = REGFIELD(REGFIND(\"RCOMP_{tag}\", REGFIND(\"RCASE_{tag}\", 1)), \"FACTOR\");\noutput Y: kg = row.Volume * factor;";
        var (subjectId, versionId) = await SubjectAsync(db, tag, text, projectId: null);
        return new Fixture(builder, subjectId, versionId, composition.Id, c1.Id, c2.Id, factor.Id, new FakeTableSource(), new FakeSourceDocuments(string.Empty));
    }

    private async Task<Fixture> ArrangeSourceDocumentAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var document = await builder.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();
        var template = "RSRC_" + tag;
        var text = $"rows from FLERT;\nvar g = DOCVALUE(\"{template}\", \"T1\", \"R1\");\noutput Y: kg = row.Volume * g;";
        var (subjectId, versionId) = await SubjectAsync(db, tag, text, document.ProjectId);

        // ✎ project-window (§7.7): запуск бере проєкт документів із запису на РІК періоду — тести ходять у 2097.
        db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subjectId, 2097, document.ProjectId));
        await db.SaveChangesAsync();
        return new Fixture(builder, subjectId, versionId, 0, 0, 0, 0, new FakeTableSource(), new FakeSourceDocuments(template) { ProjectId = document.ProjectId });
    }

    private static async Task<(int SubjectId, int VersionId)> SubjectAsync(EcrDbContext db, string tag, string text, int? projectId)
    {
        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var methodology = new Methodology(EcrCode.Create("RCS_" + tag), Name("subject"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("RSR_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2097, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unit, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);

        var subject = new CalcSubject(
            "RTRG_" + tag, "Test " + tag, source.Id,
            "SELECT EFID, StartTime, Volume FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event, projectId);
        db.CalcSubjects.Add(subject);
        await db.SaveChangesAsync();
        return (subject.Id, version.Id);
    }

    private static RegistryEntry Entry(int registryId, string code, DateOnly? from, DateOnly? to)
    {
        var entry = new RegistryEntry(registryId, EcrCode.Create(code), Name(code), 1, Now);
        entry.SetOrdinal(1);
        entry.SetValidity(from, to);
        return entry;
    }

    private static RegistryValue Value(long entryId, int fieldId, CellDataType type, object value)
    {
        var result = new RegistryValue(entryId, fieldId);
        result.Set(type, value, null);
        return result;
    }

    private static async Task SetValueAsync(Fixture f, long entryId, decimal factor)
    {
        await using var db = f.Builder.CreateContext();
        var value = await db.RegistryValues.SingleAsync(v => v.RegistryEntryId == entryId && v.RegistryFieldDefId == f.FieldId);
        value.Set(CellDataType.Decimal, factor, null);
        await db.SaveChangesAsync();
    }

    private static object?[] Row(string efid, decimal volume) => [efid, null, volume];

    private async Task RunAsync(Fixture f, int periodKey, int? userId = 7)
    {
        f.Source.Month = periodKey % 100;
        await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>());
        await using var scope = provider.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>()
            .RunAsync(f.SubjectId, periodKey, userId, CancellationToken.None);
    }

    private async Task<CalcSubjectSweepResult> SweepAsync(Fixture f, List<CalcSubjectRunRequest> queued)
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                var request = (CalcSubjectRunRequest)call.ArgAt<object?>(1)!;
                if (request.SubjectId == f.SubjectId)
                {
                    queued.Add(request);
                }

                return "job-" + request.PeriodKey;
            });
        // ✎ PERF-1: потік ставиться маркером лейна recalc — той самий облік.
        jobs.EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                var request = (CalcSubjectRunRequest)call.ArgAt<object?>(1)!;
                if (request.SubjectId == f.SubjectId)
                {
                    queued.Add(request);
                }

                return "job-" + request.PeriodKey;
            });

        await using var provider = Provider(f, jobs);
        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<CalcSubjectCompositionSweep>().RunAsync(CancellationToken.None);

        // Лічильник погоджених — лише свого суб'єкта (прохід бачить суб'єкти інших тестів спільної бази).
        var store = scope.ServiceProvider.GetRequiredService<ICalcSubjectStore>();
        var periods = await store.ListPeriodsAsync(f.SubjectId, default);
        var stamps = await store.CompositionStampsAsync(f.SubjectId, [.. periods.Select(p => p.PeriodKey)], default);
        var approvedChanged = periods.Count(p => p.Status == CalcSubjectPeriodStatus.Approved
                                                 && CalcSubjectInputStamp.Compare(p.CompositionStamp, stamps[p.PeriodKey]) != CalcSubjectStampVerdict.Same);
        Assert.Equal(0, result.Failed);
        return new CalcSubjectSweepResult(queued.Count, approvedChanged, result.Failed, result.FirstError);
    }

    private static async Task ApproveAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        // ✎ AZ-9: сховище звіряє штамп складу в транзакції погодження — з тими самими документами-джерелами, що й прогін.
        var store = new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)), f.Documents);
        Assert.Equal(CalcSubjectApproveOutcome.Approved, await store.ApproveAsync(f.SubjectId, periodKey, 7, Now, default));
    }

    private static async Task<List<string>> CurrentShapeAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Now)))
            .ReadResultsAsync(f.SubjectId, periodKey, 100, default);
        return [.. rows.Select(r => FormattableString.Invariant($"{r.SourceRowKey}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];
    }

    private ServiceProvider Provider(Fixture f, IBackgroundJobScheduler jobs, int? userId = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Ecr"] = sql.ConnectionString })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrInfrastructure(configuration);
        services.AddEcrCalculations();
        services.AddEcrApplication();
        var currentUser = Substitute.For<ICurrentUser>();
        currentUser.UserId.Returns(userId);
        services.AddSingleton(currentUser);
        services.AddSingleton<Ecr.Domain.Abstractions.IClock>(new TestClock(Now));
        services.AddScoped(_ => jobs);
        services.AddSingleton<IExternalTableSource>(f.Source);
        services.AddScoped<ISourceDocumentValues>(_ => f.Documents);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Документ-джерело проєкту: значення T1/R1 за місяць (те, що віддав би читач джерела з урахуванням його стану).</summary>
    private sealed class FakeSourceDocuments(string template) : ISourceDocumentValues
    {
        private readonly Dictionary<int, decimal> _months = [];
        private readonly Dictionary<int, Dictionary<int, decimal>> _others = [];
        private readonly Dictionary<(int Month, int Part), DateTime> _approved = [];
        private DateTime _clock = new(2097, 6, 1, 8, 0, 0, DateTimeKind.Utc);

        public int ProjectId { get; init; }

        public void Set(int month, decimal value) => _months[month] = value;

        /// <summary>Значення T1/R1 за місяць у документі ІНШОГО проєкту (той самий шаблон).</summary>
        public void SetOther(int projectId, int month, decimal value)
        {
            if (!_others.TryGetValue(projectId, out var months))
            {
                _others[projectId] = months = [];
            }

            months[month] = value;
        }

        /// <summary>✎ fx-calc-subject-approve-trigger: частину місяця затверджено (кожне затвердження — новий момент).</summary>
        public void Approve(int month, int part = 1) => _approved[(month, part)] = _clock = _clock.AddMinutes(1);

        /// <summary>Частину місяця повернуто в роботу.</summary>
        public void Reopen(int month, int part = 1) => _approved.Remove((month, part));

        public Task<IReadOnlyList<SourceApprovedPart>> ApprovedPartsAsync(int projectId, string templateCode, int year, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceApprovedPart>>(
                projectId == ProjectId && string.Equals(templateCode, template, StringComparison.OrdinalIgnoreCase)
                    ? [.. _approved.Select(a => new SourceApprovedPart(a.Key.Month, 1, a.Key.Part, a.Value))]
                    : []);

        public Task<int?> ProjectOfDocumentAsync(long documentId, CancellationToken ct) => Task.FromResult<int?>(ProjectId);

        public Task<SourceDocumentData?> GetAsync(int projectId, string templateCode, int year, CancellationToken ct)
        {
            var months = projectId == ProjectId ? _months : _others.GetValueOrDefault(projectId);
            return Task.FromResult(months is not null && string.Equals(templateCode, template, StringComparison.OrdinalIgnoreCase)
                ? new SourceDocumentData([.. months.Select(m => new SourceDocumentValue(m.Key, "T1", "R1", m.Value))])
                : null);
        }

        public Task<IReadOnlyList<SourceTemplateShape>> ListSourceTemplatesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceTemplateShape>>([]);
    }

    /// <summary>Джерело-фейк SQL: віддає задані рядки (дата — у місяці прогону).</summary>
    private sealed class FakeTableSource : IExternalTableSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public int Month { get; set; } = 3;

        public ExternalTransport Transport => ExternalTransport.Sql;

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId,
            string queryKey,
            string? fallbackQuery,
            IReadOnlyDictionary<string, object?> parameters,
            int maxRows,
            CancellationToken ct)
            => Task.FromResult(new ExternalTable(
                ["EFID", "StartTime", "Volume"],
                [.. Rows.Select(r => (IReadOnlyList<object?>)new object?[] { r[0], new DateTime(2097, Month, 5, 10, 0, 0), r[2] })],
                false));
    }
}
