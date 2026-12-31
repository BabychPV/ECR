// tests/Ecr.Api.Tests/CalcSubjectClosedWindowSqlTests.cs
using System.Globalization;
using Ecr.Application;
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Calculations;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ project-window (рішення власника 14.12 «закрите вікно блокує все однаково») на РЕАЛЬНОМУ SQL Server, службами
/// застосунку з повним DI: під суворими правилами потоків (<c>doc.Project.StreamEnforcement = 1</c>) закрите вікно
/// проєкту-власника місяця зупиняє запуск розрахунку (кнопка, сам прогін, автоматичні шляхи — без збою) і зміну запису
/// «рік → проєкт-джерело»; під старими правилами — нічого; вікно продовжено — усе знову дозволено.
/// </summary>
/// <remarks>
/// <para>
/// Дані — вигадані. Проєкт будівника зсунуто на січень–лютий 2097 з власним зміщенням вікна 5 днів: вікно закривається
/// 06.03.2097. Годинник тесту: <see cref="Open"/> (20.02 — вікно відкрите) і <see cref="Closed"/> (10.03 — закрите);
/// «продовження» — зміщення 60 днів (як дія адміністратора «Change window…»). Суб'єкт прив'язано до проєкту
/// (<c>calc.CalcSubjectProject</c>), тож власник місяців 209701–209702 — цей проєкт; 209704 власника не має.
/// </para>
/// <para>
/// Мутаційні докази (локально, не комітити): (1) прибрати виклик <c>CalcSubjectWindowGuard.EnsureRunAllowedAsync</c> з
/// <c>RunCalcSubjectHandler.RunAsync</c> — червоні <see cref="Закрите_вікно_під_суворими_правилами_зупиняє_запуск_а_продовжене_знову_рахує"/>
/// і <see cref="Автоматичний_запуск_за_закритого_вікна_пропускає_місяць_без_помилки"/>; (2) прибрати
/// <c>RequireOpenWindowOfYearAsync</c> із <c>SetSourceYearAsync</c> чи <c>RemoveSourceYearAsync</c> — червоний
/// <see cref="Запис_року_за_закритого_вікна_не_додається_не_заміняється_й_не_видаляється"/>; (3) у
/// <c>StreamFreeze.ClosedOwner</c> не дивитись на <c>Enforced</c> — червоний
/// <see cref="Під_старими_правилами_закрите_вікно_нічого_не_зупиняє"/>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class CalcSubjectClosedWindowSqlTests(SqlServerFixture sql)
{
    /// <summary>Момент публікації версії методології.</summary>
    private static readonly DateTime Published = new(2097, 1, 2, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Вікно проєкту ще відкрите.</summary>
    private static readonly DateTime Open = new(2097, 2, 20, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Вікно проєкту закрите (кінець + 5 днів минули).</summary>
    private static readonly DateTime Closed = new(2097, 3, 10, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Ключовий тест запуску: вікно відкрите — рахує; закрите під суворими правилами — прогін і кнопка відмовляють 409 з
    /// окремим ключем, прогону не створено, числа місяця ті самі; місяць без власника рахується; вікно продовжено — рахує.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Закрите_вікно_під_суворими_правилами_зупиняє_запуск_а_продовжене_знову_рахує()
    {
        var f = await ArrangeAsync(enforced: true);
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(2, 2m);

        // Вікно відкрите — рахує.
        await RunAsync(f, 209702, Open);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209702));
        Assert.Equal(1, await RunsAsync(f, 209702));

        // Вікно закрите: сам прогін відмовляє до створення рядка прогону; числа місяця лишаються.
        f.Documents.Set(2, 3m);
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209702, Closed));
        Assert.Equal(ErrorCodes.MethodologyConflict, refused.ErrorCode);
        Assert.Equal((CalcSubjectWindowGuard.RunKey, f.SubjectCode, "209702", f.ProjectCode), (
            refused.Details!["messageKey"], refused.Details["code"], refused.Details["periodKey"], refused.Details["projectCode"]));
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209702));
        Assert.Equal(1, await RunsAsync(f, 209702));

        // Кнопка «Перерахувати» (служба за HTTP-дією): та сама відмова одразу, задачу не поставлено.
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var button = await Assert.ThrowsAsync<BusinessRuleException>(() => StartAsync(f, 209702, Closed, jobs));
        Assert.Equal(ErrorCodes.MethodologyConflict, button.ErrorCode);
        Assert.Equal(CalcSubjectWindowGuard.RunKey, button.Details!["messageKey"]);
        Assert.Empty(jobs.ReceivedCalls());

        // Місяць без проєкту-власника цим правилом не зупиняється: його зупиняє правило етапу 4d (не рахується взагалі),
        // і відмова — саме 4d, а не закритого вікна.
        f.Documents.Set(4, 5m);
        var withoutOwner = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209704, Closed));
        Assert.Equal(RunCalcSubjectHandler.PeriodWithoutProjectKey, withoutOwner.Details!["messageKey"]);
        Assert.Equal(0, await RunsAsync(f, 209704));

        // Адміністратор продовжив вікно — той самий місяць у той самий момент рахується, кнопка ставить задачу.
        await ExtendWindowAsync(f);
        await StartAsync(f, 209702, Closed, jobs);
        Assert.Single(jobs.ReceivedCalls());
        await RunAsync(f, 209702, Closed);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209702));
        Assert.Equal(2, await RunsAsync(f, 209702));
    }

    /// <summary>
    /// Межа рішення: під СТАРИМИ правилами (<c>StreamEnforcement = 0</c>) закрите вікно нічого не змінює — прогін рахує,
    /// кнопка ставить задачу, прохід перерахунку ставить застарілий місяць, запис року заміняється й видаляється.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Під_старими_правилами_закрите_вікно_нічого_не_зупиняє()
    {
        var f = await ArrangeAsync(enforced: false);
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(2, 2m);

        await RunAsync(f, 209702, Closed);
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209702));

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        await StartAsync(f, 209702, Closed, jobs);
        Assert.Single(jobs.ReceivedCalls());

        // Документ-джерело змінився — прохід ставить застарілий місяць, автоматичний прогін рахує.
        f.Documents.Set(2, 3m);
        var (queued, _) = await SweepAsync(f, Closed);
        Assert.Equal(209702, Assert.Single(queued).PeriodKey);
        Assert.Contains(CalcSubjectRunJob.DoneKey, await JobAsync(f, 209702, Closed, userId: null), StringComparison.Ordinal);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209702));

        // Запис року: заміна й видалення проходять.
        var years = await SetYearAsync(f, f.OtherProjectId, Closed);
        Assert.Contains(years.Items, y => y.Year == 2097 && y.ProjectId == f.OtherProjectId);
        Assert.DoesNotContain((await RemoveYearAsync(f, Closed)).Items, y => y.Year == 2097);
    }

    /// <summary>
    /// Автоматичні шляхи за закритого вікна під суворими правилами: прохід перерахунку застарілий місяць НЕ ставить і лічить
    /// пропуск; задача автоматичного прогону (поставлена до закриття) завершується без помилки записом про пропуск і прогону
    /// не створює; та сама задача від людини відмовляє. Вікно продовжено — прохід ставить місяць, задача рахує.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Автоматичний_запуск_за_закритого_вікна_пропускає_місяць_без_помилки()
    {
        var f = await ArrangeAsync(enforced: true);
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(2, 2m);
        await RunAsync(f, 209702, Open);

        // Документ-джерело змінився після прогону: місяць застарів.
        f.Documents.Set(2, 3m);

        var (queued, sweep) = await SweepAsync(f, Closed);
        Assert.Empty(queued);
        Assert.True(sweep.SkippedWindowClosed >= 1, "Прохід мав полічити місяць, пропущений через закрите вікно.");
        Assert.Equal(0, sweep.Failed);

        // Задача автоматичного прогону: без винятку, у журналі задачі — пропуск із причиною; прогону немає, числа ті самі.
        var message = await JobAsync(f, 209702, Closed, userId: null);
        Assert.Equal(Skipped(CalcSubjectRunJob.SkippedWindowClosedKey, f, new JobProgressMessageEnvelope(CalcSubjectRunJob.NotStartedKey)), message);
        Assert.Equal(1, await RunsAsync(f, 209702));
        Assert.Equal(["EF1|20"], await CurrentShapeAsync(f, 209702));

        // Та сама задача, запущена людиною, — відмова з ключем (задача Failed з текстом), а не мовчазний пропуск.
        var manual = await Assert.ThrowsAsync<BusinessRuleException>(() => JobAsync(f, 209702, Closed, userId: 7));
        Assert.Equal(CalcSubjectWindowGuard.RunKey, manual.Details!["messageKey"]);
        Assert.Equal(1, await RunsAsync(f, 209702));

        // Вікно продовжено: прохід ставить місяць, автоматична задача рахує.
        await ExtendWindowAsync(f);
        (queued, _) = await SweepAsync(f, Closed);
        Assert.Equal(209702, Assert.Single(queued).PeriodKey);
        Assert.Contains(CalcSubjectRunJob.DoneKey, await JobAsync(f, 209702, Closed, userId: null), StringComparison.Ordinal);
        Assert.Equal(["EF1|30"], await CurrentShapeAsync(f, 209702));
    }

    /// <summary>
    /// Запис «рік → проєкт-джерело»: рік, у якому хоч один місяць має проєкта-власника поза вікном (суворі правила), незмінний —
    /// ні замінити, ні видалити, ні додати; повтор того самого проєкту — без змін і без відмови; рік без таких місяців
    /// змінюється; вікно продовжено — заміна й видалення проходять.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Запис_року_за_закритого_вікна_не_додається_не_заміняється_й_не_видаляється()
    {
        var f = await ArrangeAsync(enforced: true);

        // Вікно відкрите — заміна проходить (і назад).
        _ = await SetYearAsync(f, f.OtherProjectId, Open);
        _ = await SetYearAsync(f, f.ProjectId, Open);
        Assert.Equal(2, await AuditAsync(f));

        // Вікно закрите: заміна — 409 з окремим ключем; у деталях — проєкт і закриті місяці року.
        var replace = await Assert.ThrowsAsync<BusinessRuleException>(() => SetYearAsync(f, f.OtherProjectId, Closed));
        Assert.Equal(ErrorCodes.MethodologyConflict, replace.ErrorCode);
        Assert.Equal((CalcSubjectWindowGuard.SourceYearKey, f.SubjectCode, "2097", f.ProjectCode, "2", "209701, 209702"), (
            replace.Details!["messageKey"], replace.Details["code"], replace.Details["year"], replace.Details["projectCode"],
            replace.Details["count"], replace.Details["periods"]));

        // Видалення — та сама відмова.
        var remove = await Assert.ThrowsAsync<BusinessRuleException>(() => RemoveYearAsync(f, Closed));
        Assert.Equal(CalcSubjectWindowGuard.SourceYearKey, remove.Details!["messageKey"]);
        Assert.Equal(f.ProjectId, await YearProjectAsync(f, 2097));
        Assert.Equal(2, await AuditAsync(f));

        // Той самий проєкт — не зміна: повтор проходить і за закритого вікна, журналу не пише.
        _ = await SetYearAsync(f, f.ProjectId, Closed);
        Assert.Equal(2, await AuditAsync(f));

        // Рік без місяців із закритим вікном (2098: власника немає) — запис додається.
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET [Year] = 2098 WHERE Id = {f.OtherProjectId}"));
        }

        Assert.Contains((await SetYearAsync(f, f.OtherProjectId, Closed, year: 2098)).Items, y => y.Year == 2098);
        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET [Year] = 2097 WHERE Id = {f.OtherProjectId}"));

            // Запису 2097 року немає зовсім (прибрано повз службу) — додати його за закритого вікна теж не можна.
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE calc.CalcSubjectSourceProject WHERE CalcSubjectId = {f.SubjectId} AND [Year] = 2097"));
        }

        var add = await Assert.ThrowsAsync<BusinessRuleException>(() => SetYearAsync(f, f.ProjectId, Closed));
        Assert.Equal(CalcSubjectWindowGuard.SourceYearKey, add.Details!["messageKey"]);
        Assert.Null(await YearProjectAsync(f, 2097));

        // Видалення відсутнього запису — без змін і без відмови (як доти).
        _ = await RemoveYearAsync(f, Closed);

        // Адміністратор продовжив вікно — додавання, заміна й видалення проходять.
        await ExtendWindowAsync(f);
        _ = await SetYearAsync(f, f.ProjectId, Closed);
        _ = await SetYearAsync(f, f.OtherProjectId, Closed);
        Assert.Equal(f.OtherProjectId, await YearProjectAsync(f, 2097));
        Assert.DoesNotContain((await RemoveYearAsync(f, Closed)).Items, y => y.Year == 2097);
    }

    /// <summary>
    /// Рішення власника 14.12: архівний проєкт-власник із закритим вікном блокує так само, але відмова має окремий ключ
    /// (продовження вікна не допоможе): запуск (прогін і кнопка), запис року (заміна, видалення), автоматична задача — запис
    /// про архів. Неархівний власник — старі ключі (покривають решта тестів цього класу).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Архівний_власник_із_закритим_вікном_блокує_з_окремим_ключем()
    {
        var f = await ArrangeAsync(enforced: true);
        f.Source.Rows = [Row("EF1", 10m)];
        f.Documents.Set(2, 2m);
        await RunAsync(f, 209702, Open);

        await using (var db = f.Builder.CreateContext())
        {
            Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE doc.Project SET Status = {(byte)ProjectStatus.Archived} WHERE Id = {f.ProjectId}"));
        }

        // Закрите вікно + архів: запуск відмовляє, ключ «в архіві», ті самі поля деталей; прогону немає.
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => RunAsync(f, 209702, Closed));
        Assert.Equal(ErrorCodes.MethodologyConflict, refused.ErrorCode);
        Assert.Equal((CalcSubjectWindowGuard.RunArchivedKey, f.SubjectCode, "209702", f.ProjectCode), (
            refused.Details!["messageKey"], refused.Details["code"], refused.Details["periodKey"], refused.Details["projectCode"]));
        Assert.Equal(1, await RunsAsync(f, 209702));

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var button = await Assert.ThrowsAsync<BusinessRuleException>(() => StartAsync(f, 209702, Closed, jobs));
        Assert.Equal(CalcSubjectWindowGuard.RunArchivedKey, button.Details!["messageKey"]);
        Assert.Empty(jobs.ReceivedCalls());

        // Автоматична задача — пропуск із причиною «архів», людина — відмова з тим самим ключем.
        Assert.Equal(
            Skipped(CalcSubjectRunJob.SkippedArchivedKey, f, new JobProgressMessageEnvelope(CalcSubjectRunJob.NotStartedKey)),
            await JobAsync(f, 209702, Closed, userId: null));
        var manual = await Assert.ThrowsAsync<BusinessRuleException>(() => JobAsync(f, 209702, Closed, userId: 7));
        Assert.Equal(CalcSubjectWindowGuard.RunArchivedKey, manual.Details!["messageKey"]);

        // Запис року: заміна й видалення — відмова з ключем «власник в архіві».
        var replace = await Assert.ThrowsAsync<BusinessRuleException>(() => SetYearAsync(f, f.OtherProjectId, Closed));
        Assert.Equal((CalcSubjectWindowGuard.SourceYearArchivedKey, f.SubjectCode, "2097", f.ProjectCode, "2", "209701, 209702"), (
            replace.Details!["messageKey"], replace.Details["code"], replace.Details["year"], replace.Details["projectCode"],
            replace.Details["count"], replace.Details["periods"]));
        var remove = await Assert.ThrowsAsync<BusinessRuleException>(() => RemoveYearAsync(f, Closed));
        Assert.Equal(CalcSubjectWindowGuard.SourceYearArchivedKey, remove.Details!["messageKey"]);
        Assert.Equal(f.ProjectId, await YearProjectAsync(f, 2097));
    }

    // ─── Допоміжне ────────────────────────────────────────────────────────────

    private sealed record Fixture(
        TestDocumentBuilder Builder,
        int SubjectId,
        string SubjectCode,
        int ProjectId,
        string ProjectCode,
        int OtherProjectId,
        int UserId,
        FakeTableSource Source,
        FakeSourceDocuments Documents);

    /// <summary>
    /// Суб'єкт із методологією <c>DOCVALUE</c>, прив'язаний до проєкту січня–лютого 2097 (вікно до 06.03.2097) із записом
    /// року 2097 на цей проєкт; другий проєкт — кандидат на 2097 рік; користувач із правами запуску й зміни потоку.
    /// </summary>
    private async Task<Fixture> ArrangeAsync(bool enforced)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) };
        var document = await builder.BuildAsync();
        var other = await new TestDocumentBuilder(sql.ConnectionString) { ProjectEnd = new DateOnly(2026, 12, 31) }.BuildAsync();
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = builder.CreateContext();

        var level = (byte)(enforced ? StreamEnforcement.Enforced : StreamEnforcement.Legacy);
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE doc.Project
               SET PeriodStart = '2097-01-01', PeriodEnd = '2097-02-28', [Year] = NULL, WindowOffsetDays = 5, TimeZoneId = N'UTC',
                   StreamEnforcement = {level}, Status = {(byte)ProjectStatus.Active}
             WHERE Id = {document.ProjectId}
            """));
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET [Year] = 2097 WHERE Id = {other.ProjectId}"));
        var projectCode = await db.Projects.AsNoTracking().Where(p => p.Id == document.ProjectId).Select(p => p.Code).SingleAsync();

        var unit = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var methodology = new Methodology(EcrCode.Create("WCM_" + tag), Name("subject"));
        db.Methodologies.Add(methodology);
        var source = new DataSource(EcrCode.Create("WCS_" + tag), Name("source"), ExternalTransport.Sql, "sql://test", "secret-" + tag);
        db.DataSources.Add(source);
        await db.SaveChangesAsync();

        var template = "WSRC_" + tag;
        var text = $"rows from FLERT;\nvar g = DOCVALUE(\"{template}\", \"T1\", \"R1\");\noutput Y: kg = row.Volume * g;";
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Published, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2097, 1, 1), testsPassed: true, Published);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var output = new MethodologyOutput(version.Id, EcrCode.Create("Y"), unit, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);

        var subject = new CalcSubject(
            "WCLS_" + tag, "Test " + tag, source.Id,
            "SELECT EFID, StartTime, Volume FROM t WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd",
            "EFID", "StartTime", methodology.Id, CalcSubjectGrain.Event, document.ProjectId);
        db.CalcSubjects.Add(subject);

        var name = $"wc_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash($"T-{Guid.NewGuid():N}!"));
        var role = new Role(EcrCode.Create($"WC_{Guid.NewGuid():N}"[..24]), Name("closed window"));
        db.Users.Add(user);
        db.Roles.Add(role);
        await db.SaveChangesAsync();

        db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subject.Id, 2097, document.ProjectId));
        db.RolePermissions.Add(new RolePermission(role.Id, CalcSubjectService.RunPermission));
        db.RolePermissions.Add(new RolePermission(role.Id, CalcSubjectStreamService.ManagePermission));
        db.RolePermissions.Add(new RolePermission(role.Id, CalcSubjectStreamService.SourceBindingPermission));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, document.ProjectId, GrantLevel.Read));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, other.ProjectId, GrantLevel.Read));
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays) VALUES ({subject.Id}, {document.ProjectId}, 0, 0)"));

        return new Fixture(
            builder, subject.Id, subject.Code, document.ProjectId, projectCode, other.ProjectId, user.Id,
            new FakeTableSource(), new FakeSourceDocuments(template) { ProjectId = document.ProjectId });
    }

    /// <summary>Дія адміністратора «продовжити вікно»: власне зміщення 60 днів — кінець вікна 30.04.2097.</summary>
    private static async Task ExtendWindowAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET WindowOffsetDays = 60 WHERE Id = {f.ProjectId}"));
    }

    private static object?[] Row(string efid, decimal volume) => [efid, null, volume];

    /// <summary>Сам прогін (<see cref="RunCalcSubjectHandler"/>) у момент <paramref name="now"/>.</summary>
    private async Task RunAsync(Fixture f, int periodKey, DateTime now, int? userId = 7)
    {
        f.Source.Month = periodKey % 100;
        await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), now);
        await using var scope = provider.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>()
            .RunAsync(f.SubjectId, periodKey, userId, CancellationToken.None);
    }

    /// <summary>Кнопка «Перерахувати»: <see cref="CalcSubjectService.StartRunAsync"/> від імені користувача фікстури.</summary>
    private async Task StartAsync(Fixture f, int periodKey, DateTime now, IBackgroundJobScheduler jobs)
    {
        await using var provider = Provider(f, jobs, now, f.UserId);
        await using var scope = provider.CreateAsyncScope();
        _ = await scope.ServiceProvider.GetRequiredService<CalcSubjectService>().StartRunAsync(f.SubjectId, periodKey, CancellationToken.None);
    }

    /// <summary>Задача прогону (<see cref="CalcSubjectRunJob"/>); повертає останній запис журналу задачі.</summary>
    /// <summary>What the job log keeps of a skipped month: keys of the catalog, no sentence of the code.</summary>
    private static string Skipped(string key, Fixture f, JobProgressMessageEnvelope outcome)
        => JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
            key, new Dictionary<string, string> { ["period"] = "209702", ["project"] = f.ProjectCode }, outcome));

    private async Task<string?> JobAsync(Fixture f, int periodKey, DateTime now, int? userId)
    {
        f.Source.Month = periodKey % 100;
        string? last = null;
        var progress = Substitute.For<IJobProgress>();
        progress.ReportAsync(default, default, default).ReturnsForAnyArgs(call =>
        {
            last = call.ArgAt<string?>(1) ?? last;
            return Task.CompletedTask;
        });

        await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), now);
        await using var scope = provider.CreateAsyncScope();
        await new CalcSubjectRunJob(scope.ServiceProvider.GetRequiredService<RunCalcSubjectHandler>())
            .ExecuteAsync(new CalcSubjectRunRequest(f.SubjectId, periodKey, userId), progress, CancellationToken.None);
        return last;
    }

    /// <summary>Прохід перерахунку; повертає поставлені прогони СВОГО суб'єкта й підсумок проходу (спільна база — підсумок по всіх).</summary>
    private async Task<(List<CalcSubjectRunRequest> Queued, CalcSubjectSweepResult Result)> SweepAsync(Fixture f, DateTime now)
    {
        var queued = new List<CalcSubjectRunRequest>();
        string Record(NSubstitute.Core.CallInfo call)
        {
            var request = (CalcSubjectRunRequest)call.ArgAt<object?>(1)!;
            if (request.SubjectId == f.SubjectId)
            {
                queued.Add(request);
            }

            return "job-" + request.PeriodKey.ToString(CultureInfo.InvariantCulture);
        }

        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<ICalcSubjectRunJob>(default!, default, default, default).ReturnsForAnyArgs(Record);
        jobs.EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(default!, default, default, default).ReturnsForAnyArgs(Record);

        await using var provider = Provider(f, jobs, now);
        await using var scope = provider.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<CalcSubjectCompositionSweep>().RunAsync(CancellationToken.None);
        return (queued, result);
    }

    private async Task<CalcSubjectSourceYearsDto> SetYearAsync(Fixture f, int projectId, DateTime now, int year = 2097)
    {
        await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), now, f.UserId);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CalcSubjectService>()
            .SetSourceYearAsync(f.SubjectId, year, projectId, "Перевірка закритого вікна", CancellationToken.None);
    }

    private async Task<CalcSubjectSourceYearsDto> RemoveYearAsync(Fixture f, DateTime now)
    {
        await using var provider = Provider(f, Substitute.For<IBackgroundJobScheduler>(), now, f.UserId);
        await using var scope = provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CalcSubjectService>()
            .RemoveSourceYearAsync(f.SubjectId, 2097, "Перевірка закритого вікна", CancellationToken.None);
    }

    private static async Task<int> RunsAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking().CountAsync(r => r.CalcSubjectId == f.SubjectId && r.PeriodKey == periodKey);
    }

    private static async Task<int> AuditAsync(Fixture f)
    {
        await using var db = f.Builder.CreateContext();
        return await db.Database
            .SqlQuery<int>($"SELECT COUNT(*) AS Value FROM aud.StructureChange WHERE EntityType = N'CalcSubjectSourceProject' AND EntityId = {f.SubjectId}")
            .SingleAsync();
    }

    private static async Task<int?> YearProjectAsync(Fixture f, int year)
    {
        await using var db = f.Builder.CreateContext();
        return await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(r => r.CalcSubjectId == f.SubjectId && r.Year == year)
            .Select(r => (int?)r.ProjectId)
            .SingleOrDefaultAsync();
    }

    private static async Task<List<string>> CurrentShapeAsync(Fixture f, int periodKey)
    {
        await using var db = f.Builder.CreateContext();
        var rows = await new CalcSubjectStore(db, new CalculationResultStore(db, new TestClock(Closed)))
            .ReadResultsAsync(f.SubjectId, periodKey, 100, default);
        return [.. rows.Select(r => FormattableString.Invariant($"{r.SourceRowKey}|{r.Value:0.####}")).Order(StringComparer.Ordinal)];
    }

    private ServiceProvider Provider(Fixture f, IBackgroundJobScheduler jobs, DateTime now, int? userId = null)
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
        services.AddSingleton<IClock>(new TestClock(now));
        services.AddScoped(_ => jobs);
        services.AddSingleton<IExternalTableSource>(f.Source);
        services.AddScoped<ISourceDocumentValues>(_ => f.Documents);

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false });
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Документи-джерела: значення T1/R1 за місяць у документі проєкту фікстури.</summary>
    private sealed class FakeSourceDocuments(string template) : ISourceDocumentValues
    {
        private readonly Dictionary<int, decimal> _months = [];

        public int ProjectId { get; init; }

        public void Set(int month, decimal value) => _months[month] = value;

        public Task<IReadOnlyList<SourceApprovedPart>> ApprovedPartsAsync(int projectId, string templateCode, int year, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceApprovedPart>>([]);

        public Task<int?> ProjectOfDocumentAsync(long documentId, CancellationToken ct) => Task.FromResult<int?>(ProjectId);

        public Task<SourceDocumentData?> GetAsync(int projectId, string templateCode, int year, CancellationToken ct)
            => Task.FromResult(projectId == ProjectId && string.Equals(templateCode, template, StringComparison.OrdinalIgnoreCase)
                ? new SourceDocumentData([.. _months.Select(m => new SourceDocumentValue(m.Key, "T1", "R1", m.Value))])
                : null);

        public Task<IReadOnlyList<SourceTemplateShape>> ListSourceTemplatesAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<SourceTemplateShape>>([]);
    }

    /// <summary>Джерело-фейк SQL: віддає задані рядки (дата — у місяці прогону).</summary>
    private sealed class FakeTableSource : IExternalTableSource
    {
        public IReadOnlyList<object?[]> Rows { get; set; } = [];

        public int Month { get; set; } = 2;

        /// <summary>What happens elsewhere while the run is reading its source.</summary>
        public Func<Task> WhileReading { get; set; } = () => Task.CompletedTask;

        public ExternalTransport Transport => ExternalTransport.Sql;

        public Task<ExternalTable> ReadTableAsync(
            int dataSourceId, string queryKey, string? fallbackQuery, int maxRows, CancellationToken ct)
            => ReadTableAsync(dataSourceId, queryKey, fallbackQuery, new Dictionary<string, object?>(), maxRows, ct);

        public async Task<ExternalTable> ReadTableAsync(
            int dataSourceId,
            string queryKey,
            string? fallbackQuery,
            IReadOnlyDictionary<string, object?> parameters,
            int maxRows,
            CancellationToken ct)
        {
            await WhileReading();
            return new ExternalTable(
                ["EFID", "StartTime", "Volume"],
                [.. Rows.Select(r => (IReadOnlyList<object?>)new object?[] { r[0], new DateTime(2097, Month, 5, 10, 0, 0), r[2] })],
                false);
        }
    }
}
