// tests/Ecr.Infrastructure.Tests/Jobs/NightlyRecalculationTests.cs
using System.Collections.Concurrent;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ PSS-15 (<c>D-562</c>, рішення людини 21.11): нічний перерахунок — поточний рік (і попередній, поки триває його
/// пільговий строк <c>YearGraceOffsetDays</c>) і лише документи, входи яких змінились після актуального прогону; кожен вид
/// входу дає перерахунок, власні записи перерахунку — ні.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Годинники тестів — у ДАЛЕКОМУ майбутньому, різних «слотах», бо частина входів ГЛОБАЛЬНА (будь-який довідник, публікація,
/// журнал структури з <c>TemplateVersionId = 0</c>), а база колекції спільна: інші тести пишуть такі рядки своїм часом (не
/// пізніше 2031), і «незмінний» документ інакше бачив би чужу правку. Слоти: довідник 2041, публікації 2042, глобальна
/// конфігурація 2043 (рядок кожного слота бачать лише тести того самого чи ранішого слота, а причина — найменший код, тож
/// ранніший слот однаково отримує свою), локальні входи 2050, «тихі» тести 2060 (після всіх глобальних рядків). Періоди
/// документів — 2026 (явний <c>Year</c> у завданні), проєкт — чернетка (стан періодів збережений, не від дати).
/// </para>
/// <para>
/// МУТАЦІЇ (локально, див. звіт коміту): (1) <c>NightlyDecisionAsync</c> завжди «рахувати» (без пропуску) — червоні
/// <see cref="Без_змін_документ_пропускається_і_нового_прогону_немає"/> і тихі випадки <see cref="Власні_записи_перерахунку_й_нерелевантні_події_не_будять_документ"/>;
/// (2) дитина без року (<c>Year = null</c>) — червоний <see cref="Дитина_несе_поточний_рік_і_рахує_лише_його_періоди"/>;
/// (3) межа без запасу (<c>NightlyInputsSkew</c> = 0) — червоний випадок «правка за 2 хв до старту»; (4) прибрати гілку
/// відповідного входу з <c>NightlyInputChangeQuery</c> — червоний його випадок <see cref="Зміна_входу_будить_документ"/>.
/// </para>
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "PSS-15")]
public sealed partial class NightlyRecalculationTests(SqlServerFixture sql)
{
    private const int Year = 2026;

    /// <summary>
    /// Останній день типового вікна проєкту 2026 (31.12.2026 + <see cref="ProjectWindowSettings.DefaultOffsetDays"/>), на
    /// майданчику Asia/Atyrau. Дати «пільгового строку» виводяться звідси, а не з літерала типового зміщення.
    /// </summary>
    private static readonly DateOnly DefaultWindowLastDay = new DateOnly(Year, 12, 31).AddDays(ProjectWindowSettings.DefaultOffsetDays);

    /// <summary>23:59 на майданчику (UTC+5) останнього дня типового вікна, у UTC.</summary>
    private static DateTime DefaultWindowLastMomentUtc()
        => DefaultWindowLastDay.ToDateTime(new TimeOnly(18, 59), DateTimeKind.Utc);

    /// <summary>00:30 UTC наступного дня після типового вікна — нічний прогін уже поза строком.</summary>
    private static DateTime AfterDefaultWindowUtc()
        => DefaultWindowLastDay.AddDays(1).ToDateTime(new TimeOnly(0, 30), DateTimeKind.Utc);

    private static readonly PeriodKey January = new(202601);

    private static readonly PeriodKey February = new(202602);

    private static readonly DateTime RegistrySlot = new(2041, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime PublicationSlot = new(2042, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime ConfigurationSlot = new(2043, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    /// <summary>The latest of the configuration slots: the record of a binding change cannot answer for it.</summary>
    private static readonly DateTime RowFilterSlot = new(2044, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime ChangeSlot = new(2050, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime QuietSlot = new(2060, 6, 15, 1, 0, 0, DateTimeKind.Utc);

    /// <summary>Вид зміни входу для <see cref="Зміна_входу_будить_документ"/>.</summary>
    public enum InputKind
    {
        UserEdit,
        ImportEdit,
        IntegrationEdit,
        PermitValue,
        EditInOtherPeriod,
        RowAdded,
        InstanceChanged,
        FormulaChanged,
        PeriodReopened,
        DocumentPeriodReopened,
        Unapproved,
        SourceDocumentEdited,
        SourceDocumentRecalculated,
        EditJustBeforeBaseline,
        HeaderEdited,
        SheetCopyDeleted,
        EditWithinHourBeforeBaseline,
        SourceBindingChanged,
        SourceApprovalEvent,
    }

    /// <summary>«Тиха» подія для <see cref="Власні_записи_перерахунку_й_нерелевантні_події_не_будять_документ"/>.</summary>
    public enum QuietKind
    {
        RecalculationWrite,
        CalcErrorEvent,
        SheetRecalcJournal,
        RowLockJournal,
        Approved,
        OtherTemplateVersionChange,
        ReportPublication,
        OtherDocumentEdit,
        EditLongBeforeBaseline,
        GlobalApprovalRouteChange,
        GlobalPermitTypeChange,
    }

    [Theory]
    [InlineData("2026-12-31T18:59:00Z", 2026)]
    [InlineData("2026-12-31T19:00:00Z", 2027)]
    [InlineData("2026-03-10T00:00:00Z", 2026)]
    public void Поточний_рік_береться_в_поясі_проєкту(string utc, int expected)
    {
        // Asia/Atyrau — UTC+5: 19:00 UTC 31 грудня — вже північ 1 січня на майданчику.
        var at = DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.Equal(expected, RecalculationJob.NightlyYear("Asia/Atyrau", at));
    }

    /// <summary>
    /// Рік — з годинника в поясі проєкту, у момент виконання; дитина несе його числом і рахує лише відкриті періоди ЦЬОГО
    /// року: грудень минулого року документа, хоч і є, не перераховується. Проєкт минулого року нічого не ставить.
    /// </summary>
    [Fact]
    public async Task Дитина_несе_поточний_рік_і_рахує_лише_його_періоди()
    {
        var arranged = await ArrangeAsync();
        var december = new PeriodKey(202512);
        await arranged.Builder.AddPeriodInstanceAsync(arranged.Document, december);

        var at = new DateTime(2026, 3, 10, 0, 30, 0, DateTimeKind.Utc);
        var nightly = await NightlyAsync(arranged, at, year: null);

        var child = Assert.Single(nightly.Children);
        Assert.Equal(Year, child.Year);
        Assert.Null(child.PeriodKey);
        Assert.True(child.Nightly);
        Assert.Equal(arranged.Document.DocumentId, child.DocumentId);

        var runner = await RunChildrenAsync(arranged, nightly.Children, at);
        Assert.Equal([January.Value, February.Value], runner.Periods);

        await using (var db = arranged.Builder.CreateContext())
        {
            Assert.False(await db.CalculationRuns.AnyAsync(r =>
                r.ProjectId == arranged.Document.ProjectId && r.PeriodKey == december.Value));
        }

        // Проєкт 2026 у 2027 ПІСЛЯ пільгового строку (типове зміщення: останній день — DefaultWindowLastDay) — жодної дитини, усе пояснено в
        // журналі обслуговування. Строк — Минулорічний_проєкт_у_пільговому_строку_*.
        var nextYear = await NightlyAsync(arranged, AfterDefaultWindowUtc(), year: null);
        Assert.Empty(nextYear.Children);
        Assert.Equal(2027, nextYear.Details.GetProperty("year").GetInt32());
        Assert.Equal(0, nextYear.Details.GetProperty("queued").GetInt32());
    }

    /// <summary>
    /// Головне: друга ніч без жодної зміни входу не ставить задачі й не створює прогону; рядок задачі й журнал кажуть
    /// «пропущено». Перша ніч — рахує (прогонів ще немає).
    /// </summary>
    [Fact]
    public async Task Без_змін_документ_пропускається_і_нового_прогону_немає()
    {
        var arranged = await ArrangeAsync();
        var first = await BaselineAsync(arranged, QuietSlot);
        Assert.Equal("noBaseline", Assert.Single(Reasons(first.Details)).Key);

        var runsBefore = await RunCountAsync(arranged);
        Assert.Equal(2, runsBefore);

        var second = await NightlyAsync(arranged, QuietSlot.AddDays(1));

        Assert.Empty(second.Children);
        Assert.Equal(1, second.Details.GetProperty("skippedUnchanged").GetInt32());
        Assert.Equal(0, second.Details.GetProperty("queued").GetInt32());
        Assert.Equal(runsBefore, await RunCountAsync(arranged));

        Assert.True(JobProgressMessageCodec.TryDecode(second.LastMessage, out var envelope));
        Assert.Equal(RecalculationJob.NightlyFannedOutKey, envelope.Key);
        Assert.Equal("0", envelope.Params!["count"]);
        Assert.Equal("1", envelope.Params["skipped"]);
        Assert.Equal("2026", envelope.Params["year"]);
    }

    /// <summary>
    /// fx-held-back-values: "leave as approved" changes neither a value nor a state, so it wakes neither its own document nor the one that
    /// reads it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_decision_about_waiting_values_wakes_neither_the_document_nor_its_reader(bool inSource)
    {
        var arranged = await ArrangeAsync();
        var bound = inSource ? await BindSourceAsync(arranged) : null;
        try
        {
            // The run of the source in the first night wakes its reader in the second; the third is quiet.
            await BaselineAsync(arranged, ChangeSlot, bound?.Source.DocumentId);
            var second = await NightlyAsync(arranged, ChangeSlot.AddDays(1));
            await RunChildrenAsync(arranged, second.Children, ChangeSlot.AddDays(1));
            Assert.Empty((await NightlyAsync(arranged, ChangeSlot.AddDays(2))).Children);

            await using (var db = arranged.Builder.CreateContext())
            {
                var decided = bound?.Source ?? arranged.Document;
                db.ApprovalEvents.Add(ApprovalEvent.WaitingValuesDecided(
                    decided.DocumentId, decided.SheetDefId, January.Value, null, left: true, count: 3, byUserId: 1, ChangeSlot.AddDays(2).AddHours(1)));
                await db.SaveChangesAsync();
            }

            Assert.Empty((await NightlyAsync(arranged, ChangeSlot.AddDays(3))).Children);
        }
        finally
        {
            if (bound is not null)
            {
                await UnbindAsync(arranged, bound);
            }
        }
    }

    /// <summary>Кожен вид входу після актуального прогону будить документ — з тією причиною, що в журналі.</summary>
    [Theory]
    [InlineData(InputKind.UserEdit, "cellEdits")]
    [InlineData(InputKind.ImportEdit, "cellEdits")]
    [InlineData(InputKind.IntegrationEdit, "cellEdits")]
    [InlineData(InputKind.PermitValue, "cellEdits")]
    [InlineData(InputKind.EditInOtherPeriod, "cellEdits")]
    [InlineData(InputKind.RowAdded, "cellEdits")]
    [InlineData(InputKind.InstanceChanged, "instances")]
    [InlineData(InputKind.FormulaChanged, "configuration")]
    [InlineData(InputKind.PeriodReopened, "periodState")]
    [InlineData(InputKind.DocumentPeriodReopened, "periodState")]
    [InlineData(InputKind.Unapproved, "unapproved")]
    [InlineData(InputKind.SourceDocumentEdited, "source")]
    [InlineData(InputKind.SourceDocumentRecalculated, "source")]
    [InlineData(InputKind.EditJustBeforeBaseline, "cellEdits")]
    [InlineData(InputKind.HeaderEdited, "document")]
    [InlineData(InputKind.SheetCopyDeleted, "document")]
    [InlineData(InputKind.EditWithinHourBeforeBaseline, "cellEdits")]
    [InlineData(InputKind.SourceBindingChanged, "source")]
    [InlineData(InputKind.SourceApprovalEvent, "source")]
    public async Task Зміна_входу_будить_документ(InputKind kind, string reason)
    {
        var arranged = await ArrangeAsync();
        SourceBinding? bound = null;
        if (kind is InputKind.SourceDocumentEdited or InputKind.SourceDocumentRecalculated
            or InputKind.SourceBindingChanged or InputKind.SourceApprovalEvent)
        {
            bound = await BindSourceAsync(arranged);
        }

        try
        {
            await AssertWokenAsync(arranged, kind, reason, bound);
        }
        finally
        {
            // ✎ Огляд M4: зв'язка — глобальний рядок спільної бази; прибрати разом із довідником.
            if (bound is not null)
            {
                await UnbindAsync(arranged, bound);
            }
        }
    }

    private static async Task AssertWokenAsync(Arranged arranged, InputKind kind, string reason, SourceBinding? bound)
    {
        var source = bound?.Source;
        var baseline = ChangeSlot;
        await BaselineAsync(arranged, baseline, source?.DocumentId);
        var at = kind switch
        {
            InputKind.EditJustBeforeBaseline => baseline.AddMinutes(-2),

            // ✎ Огляд M1: довгий імпорт чи матеріалізація ставлять ChangedAt на ПОЧАТКУ транзакції — запас 60 хв.
            InputKind.EditWithinHourBeforeBaseline => baseline.AddMinutes(-45),
            _ => baseline.AddHours(1),
        };

        await using (var db = arranged.Builder.CreateContext())
        {
            var d = arranged.Document;
            switch (kind)
            {
                case InputKind.SourceBindingChanged:
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE cfg.Template SET SourceStateChangedAt = {at} WHERE Id = {bound!.Source.TemplateId}");
                    break;
                case InputKind.SourceApprovalEvent:
                    db.ApprovalEvents.Add(new ApprovalEvent(
                        source!.DocumentId, source.SheetDefId, January.Value, DocumentStatus.Submitted, DocumentStatus.Approved,
                        ApprovalAction.Approve, byUserId: null, at));
                    await db.SaveChangesAsync();
                    break;
                case InputKind.UserEdit:
                case InputKind.EditJustBeforeBaseline:
                case InputKind.EditWithinHourBeforeBaseline:
                    await CellChangeAsync(db, d, February, CellChangeOrigins.UserEdit, at);
                    break;
                case InputKind.ImportEdit:
                    await CellChangeAsync(db, d, February, CellChangeOrigins.Import, at);
                    break;
                case InputKind.IntegrationEdit:
                    await CellChangeAsync(db, d, February, CellChangeOrigins.Integration, at);
                    break;
                case InputKind.PermitValue:
                    await CellChangeAsync(db, d, February, CellChangeOrigins.Permit, at);
                    break;
                case InputKind.EditInOtherPeriod:
                    // Правка ІНШОГО періоду (минулого грудня) — вхід через [Period:-1] січня.
                    await CellChangeAsync(db, d, new PeriodKey(202512), CellChangeOrigins.UserEdit, at);
                    break;
                case InputKind.RowAdded:
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                                   Action, ChangedByUserId, Origin)
                        VALUES ({at}, {d.DocumentId}, {January.Value}, {d.TableInstanceId}, {d.TableDefId}, {d.RowIds[0]}, N'R9',
                                1, 1, N'UserEdit')
                        """);
                    break;
                case InputKind.InstanceChanged:
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE doc.TableInstance SET ModifiedAt = {at} WHERE PeriodKey = {January.Value} AND Id = {d.TableInstanceId}");
                    break;
                case InputKind.FormulaChanged:
                    await StructureChangeAsync(db, d.TemplateVersionId, "cfg.FormulaDef", at);
                    break;
                case InputKind.PeriodReopened:
                    await db.Database.ExecuteSqlAsync(
                        $"UPDATE doc.Period SET StateChangedAt = {at} WHERE ProjectId = {d.ProjectId} AND PeriodKey = {January.Value}");
                    break;
                case InputKind.DocumentPeriodReopened:
                    db.DocumentPeriodReopens.Add(DocumentPeriodReopen.Open(
                        d.DocumentId, January.Value, at.AddDays(5), "PSS-15 test", await AnyUserAsync(db), at));
                    await db.SaveChangesAsync();
                    break;
                case InputKind.Unapproved:
                    db.ApprovalEvents.Add(new ApprovalEvent(
                        d.DocumentId, d.SheetDefId, January.Value, DocumentStatus.Approved, DocumentStatus.Draft,
                        ApprovalAction.Reopen, byUserId: null, at, reason: "PSS-15 test"));
                    await db.SaveChangesAsync();
                    break;
                case InputKind.SourceDocumentEdited:
                    await CellChangeAsync(db, source!, January, CellChangeOrigins.UserEdit, at);
                    break;
                case InputKind.SourceDocumentRecalculated:
                    var run = new CalculationRun(source!.ProjectId, January.Value, null, at, source.DocumentId);
                    run.Complete("Succeeded", at, null, null);
                    run.MakeCurrent();

                    // Джерело того самого проєкту вже має актуальний базовий прогін — новий заступає його.
                    await db.CalculationRuns.Where(r => r.DocumentId == source.DocumentId && r.PeriodKey == January.Value && r.Status == CalculationRun.CurrentStatus)
                        .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus));
                    db.CalculationRuns.Add(run);
                    await db.SaveChangesAsync();
                    break;
                case InputKind.HeaderEdited:
                case InputKind.SheetCopyDeleted:
                    // ✎ Огляд H1: шапка (HDR.*, DocumentHeaderHandlers) і склад копій аркушів (DocumentSheetCopyHandler —
                    // видаляє екземпляри, рядки й комірки) не лишають ні aud.CellChange, ні aud.RowChange — лише
                    // aud.SecurityEvent і дотик документа тим самим портом (обробник копій —
                    // DocumentSheetCopyHandlersTests.Додавання_перейменування_й_видалення_копії_торкаються_документа).
                    await new DocumentStore(db).TouchAsync(d.DocumentId, 1, at, CancellationToken.None);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        var next = await NightlyAsync(arranged, baseline.AddDays(1));

        if (source is null)
        {
            Assert.Equal(arranged.Document.DocumentId, Assert.Single(next.Children).DocumentId);
            Assert.Equal(reason, Assert.Single(Reasons(next.Details)).Key);
            return;
        }

        // Документ-джерело — того самого проєкту: на власну правку він прокидається сам (не причина «source»); споживач — рівно раз.
        Assert.Single(next.Children, c => c.DocumentId == arranged.Document.DocumentId);
        Assert.DoesNotContain(next.Children, c => c.DocumentId != arranged.Document.DocumentId && c.DocumentId != source.DocumentId);
        Assert.Equal(1, Assert.Single(Reasons(next.Details), r => r.Key == reason).Value);
    }

    /// <summary>Глобальні входи: дані будь-якого довідника, публікація шаблону/методології (і перемикання рушія), прив'язки.</summary>
    [Theory]
    [InlineData("registry")]
    [InlineData("templatePublication")]
    [InlineData("methodologyPublication")]
    [InlineData("bindingChange")]
    [InlineData("rowFilterChange")]
    public async Task Глобальна_зміна_конфігурації_будить_документ(string kind)
    {
        var baseline = kind switch
        {
            "registry" => RegistrySlot,
            "bindingChange" => ConfigurationSlot,
            "rowFilterChange" => RowFilterSlot,
            _ => PublicationSlot,
        };
        var arranged = await ArrangeAsync();
        await BaselineAsync(arranged, baseline);
        var at = baseline.AddHours(1);
        int? registryId = null;

        try
        {
            await using (var db = arranged.Builder.CreateContext())
            {
                switch (kind)
                {
                    case "registry":
                        var tag = Guid.NewGuid().ToString("N")[..10];
                        var registry = new RegistryDef(EcrCode.Create($"N15R{tag}"), Name("nightly"), isTemporal: false);
                        registry.MarkDataChanged(at);
                        db.RegistryDefs.Add(registry);
                        await db.SaveChangesAsync();
                        registryId = registry.Id;
                        break;
                    case "templatePublication":
                        await PublicationAsync(db, "TemplateVersion", at);
                        break;
                    case "methodologyPublication":
                        // No such version: what is not known wakes every document (NightlyDependentDocumentsTests has the known ones).
                        await PublicationAsync(db, "calc.MethodologyVersion", at, int.MaxValue);
                        break;
                    case "rowFilterChange":
                        await StructureChangeAsync(db, 0, "calc.MethodologyRowFilter", at);
                        break;
                    default:
                        await StructureChangeAsync(db, 0, "cfg.CalculationBinding", at);
                        break;
                }
            }

            var next = await NightlyAsync(arranged, baseline.AddDays(1));

            Assert.Single(next.Children);
            var expected = kind switch
            {
                "registry" => "registry",
                "bindingChange" or "rowFilterChange" => "configuration",
                _ => "publication",
            };
            Assert.Equal(expected, Assert.Single(Reasons(next.Details)).Key);
        }
        finally
        {
            // ✎ Огляд M4: довідник — глобальний рядок спільної бази, прибирається. Рядки aud.* (публікація, журнал
            // структури) прибрати не можна — тригери незмінності (THROW 50060); їх ізолює слот годинника (2042/2043 —
            // пізніше за будь-який годинник інших тестів, раніше за слоти «тихих» тестів цього класу).
            if (registryId is { } id)
            {
                await using var cleanup = arranged.Builder.CreateContext();
                await cleanup.Database.ExecuteSqlAsync($"DELETE FROM cfg.RegistryDef WHERE Id = {id}");
            }
        }
    }

    /// <summary>
    /// Записи, які пише сам перерахунок (значення формул, події помилки, журнал аркушів, зріз застарів), блокування рядків,
    /// затвердження (без повернення), чужа версія шаблону, публікація звіту, правка іншого документа і правка задовго до
    /// прогону — НЕ будять документ: інакше нічний прогін сам собі давав би «зміну» щоночі.
    /// </summary>
    [Theory]
    [InlineData(QuietKind.RecalculationWrite)]
    [InlineData(QuietKind.CalcErrorEvent)]
    [InlineData(QuietKind.SheetRecalcJournal)]
    [InlineData(QuietKind.RowLockJournal)]
    [InlineData(QuietKind.Approved)]
    [InlineData(QuietKind.OtherTemplateVersionChange)]
    [InlineData(QuietKind.ReportPublication)]
    [InlineData(QuietKind.OtherDocumentEdit)]
    [InlineData(QuietKind.EditLongBeforeBaseline)]
    [InlineData(QuietKind.GlobalApprovalRouteChange)]
    [InlineData(QuietKind.GlobalPermitTypeChange)]
    public async Task Власні_записи_перерахунку_й_нерелевантні_події_не_будять_документ(QuietKind kind)
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(2);
        await BaselineAsync(arranged, baseline);
        var at = baseline.AddHours(1);

        await using (var db = arranged.Builder.CreateContext())
        {
            var d = arranged.Document;
            switch (kind)
            {
                case QuietKind.RecalculationWrite:
                    await CellChangeAsync(db, d, February, CellChangeOrigins.Recalculation, at);
                    break;
                case QuietKind.CalcErrorEvent:
                    await CellChangeAsync(db, d, February, CellChangeOrigins.CalcError, at);
                    break;
                case QuietKind.SheetRecalcJournal:
                    await StructureChangeAsync(db, d.TemplateVersionId, RecalculationSkips.AuditEntityType, at);
                    break;
                case QuietKind.RowLockJournal:
                    await StructureChangeAsync(
                        db, d.TemplateVersionId, Ecr.Application.Documents.RowLocks.RowLockRules.AuditEntityType, at);
                    break;
                case QuietKind.Approved:
                    db.ApprovalEvents.Add(new ApprovalEvent(
                        d.DocumentId, d.SheetDefId, February.Value, DocumentStatus.Submitted, DocumentStatus.Approved,
                        ApprovalAction.Approve, byUserId: null, at));
                    await db.SaveChangesAsync();
                    break;
                case QuietKind.OtherTemplateVersionChange:
                    await StructureChangeAsync(db, 2_000_000_000, "cfg.FormulaDef", at);
                    break;
                case QuietKind.ReportPublication:
                    await PublicationAsync(db, "ReportVersion", at);
                    break;
                case QuietKind.OtherDocumentEdit:
                    var other = await arranged.Builder.BuildAsync();
                    await CellChangeAsync(db, other, January, CellChangeOrigins.UserEdit, at);
                    break;
                case QuietKind.GlobalApprovalRouteChange:
                    // ✎ Огляд M2(a): глобальний журнал структури поза переліком розрахункових типів.
                    await StructureChangeAsync(db, 0, "wf.ApprovalRoute", at);
                    break;
                case QuietKind.GlobalPermitTypeChange:
                    await StructureChangeAsync(db, 0, "cfg.PermitTypeDef", at);
                    break;
                default:
                    // Задовго до прогону (поза запасом NightlyInputsSkew = 60 хв): прогін її вже бачив.
                    await CellChangeAsync(db, d, February, CellChangeOrigins.UserEdit, baseline.AddMinutes(-90));
                    break;
            }
        }

        var next = await NightlyAsync(arranged, baseline.AddDays(1));

        Assert.Empty(next.Children);
        Assert.Equal(1, next.Details.GetProperty("skippedUnchanged").GetInt32());
    }

    /// <summary>
    /// Страховка віком: актуальний прогін старший за межу документа (7 днів + <c>Id % 7</c>, огляд M2(c)) — рахуємо навіть
    /// без видимих змін; на годину молодший — пропуск. Вимкнений пропуск (<c>SkipUnchanged = false</c>) — рахуємо щоночі.
    /// Документ без відкритих періодів року — нічого.
    /// </summary>
    /// <remarks>МУТАЦІЯ: межа без розкиду (лише 7 днів) — для документа з <c>Id % 7 ≠ 0</c> червоний крок «молодший».</remarks>
    [Fact]
    public async Task Вік_прогону_вимкнений_пропуск_і_рік_без_періодів()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(20);
        await BaselineAsync(arranged, baseline);

        // Розкид: межі сусідніх документів різні (7…13 днів), повна ніч не повторюється для всіх разом.
        Assert.Equal(TimeSpan.FromDays(7), RecalculationJob.NightlyMaxBaselineAgeOf(14));
        Assert.Equal(TimeSpan.FromDays(10), RecalculationJob.NightlyMaxBaselineAgeOf(17));
        var limit = RecalculationJob.NightlyMaxBaselineAgeOf(arranged.Document.DocumentId);
        if (arranged.Document.DocumentId % 7 == 0)
        {
            // Документ із межею рівно 7 днів не перевіряє розкид; крок «молодший» тоді однаково має бути пропуском.
            limit = RecalculationJob.NightlyMaxBaselineAge;
        }

        var younger = await NightlyAsync(arranged, baseline + limit - TimeSpan.FromHours(1));
        Assert.Empty(younger.Children);

        var aged = await NightlyAsync(arranged, baseline + limit + TimeSpan.FromHours(1));
        Assert.Single(aged.Children);
        Assert.Equal("baselineAged", Assert.Single(Reasons(aged.Details)).Key);

        var forced = await NightlyAsync(arranged, baseline.AddDays(1), skipUnchanged: false);
        Assert.Single(forced.Children);
        Assert.Equal("forced", Assert.Single(Reasons(forced.Details)).Key);
        Assert.False(forced.Details.GetProperty("skipUnchanged").GetBoolean());

        // Документ лише з минулорічним періодом: у 2026 рахувати нічого.
        var old = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: 202511);
        var none = await NightlyAsync(new Arranged(arranged.Builder, old), baseline.AddDays(1));
        Assert.Empty(none.Children);
        Assert.Equal(1, none.Details.GetProperty("noOpenPeriods").GetInt32());
    }

    /// <summary>
    /// ✎ Огляд M3: прогін, що переніс результати (<c>InputsAsOfUtc</c> далеко в минулому, як у затвердженого аркуша), не
    /// «старіє» щоночі — вік від <c>StartedAt</c>; а межа змін — від <c>COALESCE(InputsAsOfUtc, StartedAt)</c>: правка між
    /// моментом перенесених входів і стартом прогону будить документ.
    /// </summary>
    /// <remarks>МУТАЦІЯ: вік від <c>COALESCE</c> — перша ніч «baselineAged», червоний; межа від <c>StartedAt</c> — правка не
    /// видна, червоний.</remarks>
    [Fact]
    public async Task Перенесені_входи_не_старять_прогін_але_межа_змін_від_них()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(80);
        await BaselineAsync(arranged, baseline);
        await using (var db = arranged.Builder.CreateContext())
        {
            var carried = baseline.AddDays(-20);
            await db.Database.ExecuteSqlAsync(
                $"UPDATE calc.CalculationRun SET InputsAsOfUtc = {carried} WHERE DocumentId = {arranged.Document.DocumentId}");
        }

        var quiet = await NightlyAsync(arranged, baseline.AddDays(1));
        Assert.Empty(quiet.Children);

        await using (var db = arranged.Builder.CreateContext())
        {
            await CellChangeAsync(db, arranged.Document, February, CellChangeOrigins.UserEdit, baseline.AddDays(-10));
        }

        var woken = await NightlyAsync(arranged, baseline.AddDays(2));
        Assert.Single(woken.Children);
        Assert.Equal("cellEdits", Assert.Single(Reasons(woken.Details)).Key);
    }

    /// <summary>
    /// Частковий ланцюжок: після правки встиг перерахуватись лише січень (крок ланцюжка впав на лютому). Межа — від
    /// НАЙСТАРШОГО актуального прогону (лютий), тож правка й далі будить документ.
    /// </summary>
    /// <remarks>МУТАЦІЯ: межа від найновішого прогону — правка «старша» за січень, червоний.</remarks>
    [Fact]
    public async Task Частковий_ланцюжок_не_ховає_правку_від_непорахованого_місяця()
    {
        var arranged = await ArrangeAsync();
        var baseline = QuietSlot.AddDays(100);
        await BaselineAsync(arranged, baseline);
        await using (var db = arranged.Builder.CreateContext())
        {
            await CellChangeAsync(db, arranged.Document, February, CellChangeOrigins.UserEdit, baseline.AddHours(2));
        }

        // Ніч 1: документ поставлено; ланцюжок порахував лише січень.
        var first = await NightlyAsync(arranged, baseline.AddDays(1));
        Assert.Single(first.Children);
        await RunChildrenAsync(
            arranged,
            [new RecalculationRequest(arranged.Document.ProjectId, arranged.Document.DocumentId, January.Value, null)],
            baseline.AddDays(1));

        // Ніч 2: лютий досі на старому прогоні — правка після нього.
        var second = await NightlyAsync(arranged, baseline.AddDays(2));
        Assert.Single(second.Children);
        Assert.Equal("cellEdits", Assert.Single(Reasons(second.Details)).Key);
    }

    /// <summary>
    /// Проєкт, межі якого не зачіпають поточного року (2026 у 2027) і чий пільговий строк минув (типове зміщення: останній день вікна — DefaultWindowLastDay), — жодної дитини й жодного рішення про документи.
    /// </summary>
    [Fact]
    public async Task Проєкт_поза_поточним_роком_нічого_не_ставить()
    {
        var arranged = await ArrangeAsync();
        var decided = 0;
        var result = await NightlyAsync(
            arranged, AfterDefaultWindowUtc(), year: null,
            probe: _ =>
            {
                Interlocked.Increment(ref decided);
                return Task.CompletedTask;
            });

        Assert.Empty(result.Children);
        Assert.Equal(0, decided);
        Assert.Equal(2027, result.Details.GetProperty("year").GetInt32());
        Assert.Empty(result.Details.GetProperty("years").EnumerateArray());
        Assert.Equal(0, result.Details.GetProperty("queued").GetInt32());
        Assert.Equal(0, result.Details.GetProperty("noOpenPeriods").GetInt32());
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 6): роки нічного розкладу — кожен рік проєкту
    /// (не пізніший за поточний), поки відкрите ВІКНО ПРОЄКТУ, відлічене від <c>Project.PeriodEnd</c>; після кінця вікна —
    /// жодного. Asia/Atyrau — UTC+5: 18:59 UTC — ще 23:59 того самого дня на майданчику, 19:00 UTC — уже наступний.
    /// </summary>
    /// <remarks>
    /// Замінює <c>Попередній_рік_у_обсязі_до_кінця_пільгового_строку</c> (правило «поточний рік і попередній за 31.12 +
    /// зміщення», PSS-15 21.11): очікування змінились там, де старе правило рахувало від календарного 31.12, а не від кінця
    /// проєкту, — рік поза межами проєкту більше не називається (доти його відсіювали межі проєкту нижче за течією), а рік
    /// проєкту з хвостом 180 днів і понад рік лишається в розкладі до кінця вікна.
    /// МУТАЦІЯ: старе правило «поточний + попередній до 31.12 + зміщення» — червоні рядки «хвіст 400 днів» і
    /// «дворічний проєкт у червні 2027».
    /// </remarks>
    [Theory]
    // Проєкт одного року 2026, типове зміщення 45: останній день вікна — 14.02.2027.
    [InlineData(2026, 2026, 45, "2026-06-15T00:00:00Z", new[] { 2026 })]
    [InlineData(2026, 2026, 45, "2027-02-14T18:59:00Z", new[] { 2026 })]
    [InlineData(2026, 2026, 45, "2027-02-14T19:00:00Z", new int[0])]
    [InlineData(2026, 2026, 10, "2027-01-10T18:59:00Z", new[] { 2026 })]
    [InlineData(2026, 2026, 10, "2027-01-10T19:00:00Z", new int[0])]
    [InlineData(2026, 2026, 0, "2026-12-31T18:59:00Z", new[] { 2026 })]
    [InlineData(2026, 2026, 0, "2026-12-31T19:00:00Z", new int[0])]
    // Хвіст 180 днів: 2026 рахується до 29.06.2027 включно (старе правило кидало рік 15.02).
    [InlineData(2026, 2026, 180, "2027-06-29T18:59:00Z", new[] { 2026 })]
    [InlineData(2026, 2026, 180, "2027-06-29T19:00:00Z", new int[0])]
    // Хвіст понад рік (400 днів): 2026 рахується й у січні 2028 (старе правило — ніколи після 2027).
    [InlineData(2026, 2026, 400, "2028-01-15T00:00:00Z", new[] { 2026 })]
    // Дворічний проєкт: обидва роки, поки відкрите вікно (від PeriodEnd 31.12.2027), а не лише до 14.02.2027.
    [InlineData(2026, 2027, 45, "2027-06-15T00:00:00Z", new[] { 2026, 2027 })]
    [InlineData(2026, 2027, 45, "2026-06-15T00:00:00Z", new[] { 2026 })]
    [InlineData(2026, 2027, 45, "2028-02-14T19:00:00Z", new int[0])]
    public void Роки_нічного_розкладу_поки_відкрите_вікно_проєкту(
        int startYear, int endYear, int offsetDays, string utc, int[] expected)
    {
        var at = DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        var facts = new ProjectWindowFacts(
            new DateOnly(startYear, 1, 1), new DateOnly(endYear, 12, 31), offsetDays, "Asia/Atyrau");
        var window = Ecr.Application.Projects.ProjectWindowResolver.Instance.Resolve(facts, systemDefaultOffsetDays: 45);

        Assert.Equal(expected, RecalculationJob.NightlyYears(facts, window, at));
    }

    /// <summary>
    /// Минулорічний проєкт (2026) у пільговому строку (типово 45 днів): останнього дня строку документ отримує рішення за
    /// 2026 і документну задачу з <c>Year = 2026</c> під ціллю <c>doc{id}-y2026-nightly</c>; закритий грудень і далі поза
    /// скоупом; наступного дня — жодного рішення.
    /// </summary>
    /// <remarks>МУТАЦІЯ: <c>NightlyYears</c> без відступу — рішень 0, червоний.</remarks>
    [Fact]
    public async Task Минулорічний_проєкт_у_пільговому_строку_отримує_рішення_а_закритий_грудень_ні()
    {
        var arranged = await ArrangeAsync();
        var december = new PeriodKey(202612);
        await arranged.Builder.AddPeriodInstanceAsync(arranged.Document, december);
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.Period SET State = {(byte)PeriodState.Closed} WHERE ProjectId = {arranged.Document.ProjectId} AND PeriodKey = {december.Value}");
        }

        // 23:59 на майданчику останнього дня типового вікна (31.12.2026 + типове зміщення) — останній день строку.
        var lastDay = DefaultWindowLastMomentUtc();
        var decided = new ConcurrentBag<int>();
        var inGrace = await NightlyAsync(arranged, lastDay, year: null, probe: c =>
        {
            decided.Add(c.Year!.Value);
            return Task.CompletedTask;
        });

        Assert.Equal([2026], decided);
        var child = Assert.Single(inGrace.Children);
        Assert.Equal(2026, child.Year);
        Assert.Equal(2027, inGrace.Details.GetProperty("year").GetInt32());
        Assert.Equal([2026], inGrace.Details.GetProperty("years").EnumerateArray().Select(y => y.GetInt32()));
        Assert.Equal(1, inGrace.Details.GetProperty("byYear").GetProperty("2026").GetProperty("queued").GetInt32());
        Assert.True(JobProgressMessageCodec.TryDecode(inGrace.LastMessage, out var envelope));
        Assert.Equal("2026", envelope.Params!["year"]);

        // Наступного дня (15.02 00:00 на майданчику) — строк минув.
        var dayAfter = 0;
        var after = await NightlyAsync(arranged, lastDay.AddMinutes(1), year: null, probe: _ =>
        {
            Interlocked.Increment(ref dayAfter);
            return Task.CompletedTask;
        });
        Assert.Empty(after.Children);
        Assert.Equal(0, dayAfter);

        // Дитина рахує відкриті місяці 2026; закритий грудень — ні.
        var runner = await RunChildrenAsync(arranged, inGrace.Children, lastDay);
        Assert.Equal([January.Value, February.Value], runner.Periods);
    }

    /// <summary>Власний відступ проєкту (10 днів): 10.01 — у строку, 11.01 — ні.</summary>
    /// <remarks>МУТАЦІЯ: відступ із типового 45 замість проєктного — 11.01 дає рішення, червоний.</remarks>
    [Fact]
    public async Task Власний_пільговий_строк_проєкту_визначає_межу()
    {
        var arranged = await ArrangeAsync();
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.Projects
                .Where(p => p.Id == arranged.Document.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.WindowOffsetDays, (int?)10));
        }

        var lastDay = new DateTime(2027, 1, 10, 18, 59, 0, DateTimeKind.Utc);
        var inGrace = await NightlyAsync(arranged, lastDay, year: null);
        Assert.Equal(2026, Assert.Single(inGrace.Children).Year);

        var after = await NightlyAsync(arranged, lastDay.AddMinutes(1), year: null);
        Assert.Empty(after.Children);
        Assert.Empty(after.Details.GetProperty("years").EnumerateArray());
    }

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 6): проєкт 2026 з хвостом 180 днів — нічний розклад
    /// рахує 2026 рік до останнього дня вікна (29.06.2027 на майданчику), наступного дня — нічого.
    /// </summary>
    /// <remarks>
    /// ⛔ Червоне без зміни: старе правило «поточний рік і попередній, поки сьогодні ≤ 31.12 + зміщення» рахувало від
    /// календарного 31.12 ПОТОЧНОГО року мінус один, тож спрацьовувало для зміщення до 365 днів, але рік із хвостом понад
    /// рік (другий блок, 400 днів, 15.01.2028) з розкладу випадав: «попередній» там — 2027, якого в проєкті немає.
    /// МУТАЦІЯ: <c>NightlyYears</c> назад на «поточний + попередній» — другий блок без задачі, червоний.
    /// </remarks>
    [Fact]
    public async Task Хвіст_180_днів_і_понад_рік_нічний_рахує_рік_проєкту_до_кінця_вікна()
    {
        var arranged = await ArrangeAsync();
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.Projects
                .Where(p => p.Id == arranged.Document.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.WindowOffsetDays, (int?)180));
        }

        // 31.12.2026 + 180 днів = 29.06.2027: 23:59 на майданчику (UTC+5) — ще у вікні.
        var lastDay = new DateTime(2027, 6, 29, 18, 59, 0, DateTimeKind.Utc);
        var inWindow = await NightlyAsync(arranged, lastDay, year: null);
        Assert.Equal(2026, Assert.Single(inWindow.Children).Year);
        Assert.Equal([2026], inWindow.Details.GetProperty("years").EnumerateArray().Select(y => y.GetInt32()));

        var after = await NightlyAsync(arranged, lastDay.AddMinutes(1), year: null);
        Assert.Empty(after.Children);
        Assert.Empty(after.Details.GetProperty("years").EnumerateArray());

        // Хвіст понад рік: у січні 2028 рік 2026 ще у вікні (31.12.2026 + 400 днів = 04.02.2028).
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.Projects
                .Where(p => p.Id == arranged.Document.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.WindowOffsetDays, (int?)400));
        }

        var secondYear = await NightlyAsync(arranged, new DateTime(2028, 1, 15, 0, 30, 0, DateTimeKind.Utc), year: null);
        Assert.Equal(2026, Assert.Single(secondYear.Children).Year);
    }

    /// <summary>
    /// Проєкт через межу року (2026–2027) у пільговому строку 2026: рішення на документ І рік — дві документні задачі,
    /// кожна зі своїм <c>Year</c> і своєю ціллю черги (не зливаються), кожна рахує лише відкриті місяці свого року.
    /// </summary>
    /// <remarks>МУТАЦІЯ: <c>NightlyYears</c> без відступу — лише задача 2027, червоний.</remarks>
    [Fact]
    public async Task Два_роки_дві_задачі_документа_з_власним_роком_і_ціллю()
    {
        var arranged = await ArrangeAsync();
        var january2027 = new PeriodKey(202701);
        await arranged.Builder.AddPeriodInstanceAsync(arranged.Document, january2027);
        await using (var db = arranged.Builder.CreateContext())
        {
            await db.Projects
                .Where(p => p.Id == arranged.Document.ProjectId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PeriodEnd, new DateOnly(2027, 12, 31)));
        }

        var at = new DateTime(2027, 2, 1, 0, 30, 0, DateTimeKind.Utc);
        var scheduler = (await NightlyAsync(arranged, at, year: null)).Calls;

        Assert.Equal([2026, 2027], scheduler.Select(c => c.Request.Year!.Value).Order());
        Assert.Equal(
            [RecalculationJob.NightlyTargetOf(arranged.Document.DocumentId, 2026),
             RecalculationJob.NightlyTargetOf(arranged.Document.DocumentId, 2027)],
            scheduler.Select(c => c.Target).Order(StringComparer.Ordinal));

        var runner2026 = await RunChildrenAsync(arranged, [.. scheduler.Where(c => c.Request.Year == 2026).Select(c => c.Request)], at);
        Assert.Equal([January.Value, February.Value], runner2026.Periods);
        var runner2027 = await RunChildrenAsync(arranged, [.. scheduler.Where(c => c.Request.Year == 2027).Select(c => c.Request)], at);
        Assert.Equal([january2027.Value], runner2027.Periods);
    }

    /// <summary>
    /// Затверджені аркуші (D-493/D-510, D-557): нічна дитина ніколи не несе перекриття адміністратора, навіть якщо його
    /// несло завдання розкладу; період, де все затверджено, у скоуп дитини не входить і без прогону не будить документ;
    /// затвердження не будить, повернення в роботу — будить.
    /// </summary>
    [Fact]
    public async Task Затверджений_аркуш_нічний_не_переписує_а_повернення_в_роботу_будить()
    {
        var arranged = await ArrangeAsync();
        await using (var db = arranged.Builder.CreateContext())
        {
            var state = new ApprovalState(arranged.Document.DocumentId, arranged.Document.SheetDefId, January.Value);
            state.Submit(userId: 5, QuietSlot);
            state.Approve(userId: 6, QuietSlot);
            db.ApprovalStates.Add(state);
            await db.SaveChangesAsync();
        }

        var baseline = QuietSlot.AddDays(40);
        var first = await NightlyAsync(arranged, baseline, overrideApproved: true);
        var child = Assert.Single(first.Children);
        Assert.False(child.IncludeApproved);
        Assert.Null(child.OverrideUserId);
        Assert.Null(child.OverrideReason);

        // Затверджений січень дитина не рахує взагалі — лише лютий.
        var runner = await RunChildrenAsync(arranged, first.Children, baseline);
        Assert.Equal([February.Value], runner.Periods);

        // Затверджений січень без прогону — не «нема з чим порівняти»: друга ніч пропускає.
        var quiet = await NightlyAsync(arranged, baseline.AddDays(1));
        Assert.Empty(quiet.Children);

        // Повернення в роботу (подія з Approved) — будить.
        await using (var db = arranged.Builder.CreateContext())
        {
            db.ApprovalEvents.Add(new ApprovalEvent(
                arranged.Document.DocumentId, arranged.Document.SheetDefId, January.Value, DocumentStatus.Approved,
                DocumentStatus.Draft, ApprovalAction.Reopen, byUserId: null, baseline.AddHours(30), reason: "PSS-15 test"));
            await db.SaveChangesAsync();
        }

        var woken = await NightlyAsync(arranged, baseline.AddDays(2));
        Assert.Single(woken.Children);
        Assert.Equal("unapproved", Assert.Single(Reasons(woken.Details)).Key);
    }

    /// <summary>
    /// ✎ Огляд H2: виняток у рішенні про ОДИН документ не зриває розклад проєкту: той документ рахується (decisionError),
    /// решта — за своїми рішеннями, прогін журналу — Succeeded.
    /// </summary>
    /// <remarks>МУТАЦІЯ: прибрати try/catch навколо NightlyDecisionAsync — виняток летить із задачі, червоний.</remarks>
    [Fact]
    public async Task Збій_рішення_про_документ_рахує_його_і_не_зупиняє_решту()
    {
        var arranged = await ArrangeAsync();
        long other;
        await using (var db = arranged.Builder.CreateContext())
        {
            var extra = new Document(arranged.Document.ProjectId, $"N15E-{Guid.NewGuid():N}"[..20], 1, QuietSlot);
            db.Documents.Add(extra);
            await db.SaveChangesAsync();
            var loader = new BulkCellLoader(sql.ConnectionString, 1000);
            var id = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
            db.TableInstances.Add(new TableInstance(January, id, extra.Id, arranged.Document.TableDefId, QuietSlot.AddYears(-40)));
            await db.SaveChangesAsync();
            other = extra.Id;
        }

        var failing = arranged.Document.DocumentId;
        var result = await NightlyAsync(
            arranged, QuietSlot.AddDays(60),
            probe: child => child.DocumentId == failing
                ? throw new InvalidOperationException("PSS-15 H2: змодельований збій рішення")
                : Task.CompletedTask);

        Assert.Equal([failing, other], result.Children.Select(c => c.DocumentId).Order());
        var reasons = Reasons(result.Details).ToDictionary(p => p.Key, p => p.Value);
        Assert.Equal(1, reasons["decisionError"]);
        Assert.Equal(1, reasons["noBaseline"]);
    }

    private static IReadOnlyList<KeyValuePair<string, int>> Reasons(JsonElement details)
        => [.. details.GetProperty("reasons").EnumerateObject().Select(p => new KeyValuePair<string, int>(p.Name, p.Value.GetInt32()))];

    private async Task<Arranged> ArrangeAsync()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: January.Value);
        await builder.AddPeriodInstanceAsync(document, February);
        await builder.AddPeriodAsync(document, new PeriodKey(202512));
        return new Arranged(builder, document);
    }

    /// <summary>
    /// Документ-джерело іншого шаблону; шаблон документа — споживач: його формула читає документ джерела (<c>DOCVALUE</c>).
    /// </summary>
    private async Task<SourceBinding> BindSourceAsync(Arranged arranged)
    {
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: January.Value);
        await using var db = arranged.Builder.CreateContext();
        await SourceDependencyWorld.MakeSourceAsync(sql, source.TemplateId);
        var code = await db.Templates.Where(t => t.Id == source.TemplateId).Select(t => t.Code).SingleAsync();
        await DependencyGraphTestKit.MakeConsumerAsync(db, arranged.Document, code);

        // Пряме посилання — у межах проєкту: документ-джерело лежить у проєкті споживача (його нічний прогін — свій).
        await SourceDependencyWorld.MoveAsync(sql, source.DocumentId, arranged.Document.ProjectId);
        return new SourceBinding(source with { ProjectId = arranged.Document.ProjectId });
    }

    /// <summary>Прибирає ознаки джерела — глобальні рядки спільної бази (огляд M4).</summary>
    private static async Task UnbindAsync(Arranged arranged, SourceBinding bound)
    {
        await using var db = arranged.Builder.CreateContext();
        await db.Templates.Where(t => t.Id == bound.Source.TemplateId)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, false));
    }

    private sealed record SourceBinding(TestDocument Source);

    private static async Task<NightlyResult> BaselineAsync(Arranged arranged, DateTime at, long? sourceDocumentId = null)
    {
        var first = await NightlyAsync(arranged, at);
        Assert.Equal(
            sourceDocumentId is { } id ? new[] { arranged.Document.DocumentId, id }.Order() : [arranged.Document.DocumentId],
            first.Children.Select(c => c.DocumentId).Order());
        await RunChildrenAsync(arranged, first.Children, at);
        return first;
    }

    private static async Task<NightlyResult> NightlyAsync(
        Arranged arranged, DateTime at, int? year = Year, bool skipUnchanged = true, bool overrideApproved = false,
        Func<RecalculationRequest, Task>? probe = null)
    {
        var scheduler = new RecordingScheduler();
        var progress = new RecordingProgress($"IRecalculationJob-nightly-test-{Guid.NewGuid():N}");
        var request = new RecalculationRequest(
            arranged.Document.ProjectId, 0, PeriodKey: null, TriggeredByUserId: null, Year: year,
            Nightly: true, NightlySkipUnchanged: skipUnchanged);
        if (overrideApproved)
        {
            request = request with { IncludeApproved = true, OverrideUserId = 9, OverrideReason = "не має дійти до дитини" };
        }

        await using (var db = arranged.Builder.CreateContext())
        {
            var job = NightlyJobParts.Job(db, new RecordingRunner(), scheduler.Substitute, at, probe);
            await job.ExecuteAsync(request, progress, CancellationToken.None);
        }

        Assert.All(scheduler.Calls, c =>
        {
            // ✎ Огляд L1: власна ціль нічної задачі — не зливається з дітьми перерахунку проєкту чи кнопкою «увесь рік».
            Assert.Equal(RecalculationJob.NightlyTargetOf(c.Request.DocumentId, c.Request.Year!.Value), c.Target);
            Assert.Null(c.CreatedBy);
            Assert.Null(c.Request.TriggeredByUserId);
            Assert.Equal(progress.JobId, c.Request.FanOutParentJobId);
        });

        await using var verify = arranged.Builder.CreateContext();
        var runs = await verify.MaintenanceRuns.AsNoTracking()
            .Where(r => r.JobCode == RecalculationJob.NightlyMaintenanceCode && r.StartedAt == at)
            .OrderByDescending(r => r.Id)
            .Select(r => new { r.Status, r.DetailsJson })
            .Take(50)
            .ToListAsync();
        JsonElement? details = null;
        foreach (var run in runs)
        {
            using var parsed = JsonDocument.Parse(run.DetailsJson!);
            if (parsed.RootElement.GetProperty("projectId").GetInt32() == arranged.Document.ProjectId)
            {
                Assert.Equal("Succeeded", run.Status);
                details = parsed.RootElement.Clone();
                break;
            }
        }

        Assert.NotNull(details);
        return new NightlyResult([.. scheduler.Calls.Select(c => c.Request)], details.Value, progress.Last, [.. scheduler.Calls]);
    }

    private static async Task<RecordingRunner> RunChildrenAsync(
        Arranged arranged, IReadOnlyList<RecalculationRequest> children, DateTime at)
    {
        var runner = new RecordingRunner();
        foreach (var child in children)
        {
            await using var db = arranged.Builder.CreateContext();
            await Job(db, runner, Substitute.For<IBackgroundJobScheduler>(), at)
                .ExecuteAsync(child, new RecordingProgress("child"), CancellationToken.None);
        }

        return runner;
    }

    private static async Task<int> RunCountAsync(Arranged arranged)
    {
        await using var db = arranged.Builder.CreateContext();
        return await db.CalculationRuns.AsNoTracking().CountAsync(r => r.DocumentId == arranged.Document.DocumentId);
    }

    private static Task<int> CellChangeAsync(EcrDbContext db, TestDocument document, PeriodKey period, string origin, DateTime at)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                                        ChangedByUserId, Origin)
            VALUES ({at}, {period.Value}, {document.DocumentId}, {document.RowIds[0]}, N'R1', {document.ColumnDefIds[1]},
                    N'1', N'2', 1, {origin})
            """);

    private static Task<int> StructureChangeAsync(EcrDbContext db, int templateVersionId, string entityType, DateTime at)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.StructureChange (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation,
                                             ChangedByUserId)
            VALUES ({at}, {templateVersionId}, {entityType}, 1, 0, N'Update', 1)
            """);

    private static Task<int> PublicationAsync(EcrDbContext db, string entityType, DateTime at, int entityId = 1)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.PublicationEvent (ChangedAt, EntityType, EntityId, ChangeReason, ChangedByUserId)
            VALUES ({at}, {entityType}, {entityId}, N'PSS-15 test', 1)
            """);

    private static Task<int> AnyUserAsync(EcrDbContext db)
        => db.Users.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    private static RecalculationJob Job(EcrDbContext db, ICalculationRunner runner, IBackgroundJobScheduler jobs, DateTime at)
        => NightlyJobParts.Job(db, runner, jobs, at);

    private sealed record Arranged(TestDocumentBuilder Builder, TestDocument Document);

    private sealed record NightlyResult(
        IReadOnlyList<RecalculationRequest> Children, JsonElement Details, string? LastMessage, IReadOnlyList<EnqueueCall> Calls);

    /// <summary>Планувальник, що запам'ятовує документні постановки.</summary>
    private sealed class RecordingScheduler
    {
        public RecordingScheduler()
        {
            Substitute.EnqueueCoalescedAsync<IRecalculationJob>(
                    Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns(ci =>
                {
                    lock (Calls)
                    {
                        Calls.Add(new EnqueueCall(
                            ci.ArgAt<string>(0), Assert.IsType<RecalculationRequest>(ci.ArgAt<object?>(1)), ci.ArgAt<int?>(3)));
                    }

                    return Task.FromResult($"IRecalculationJob~{ci.ArgAt<string>(0)}~x");
                });
        }

        public IBackgroundJobScheduler Substitute { get; } = NSubstitute.Substitute.For<IBackgroundJobScheduler>();

        public List<EnqueueCall> Calls { get; } = [];
    }

    private sealed record EnqueueCall(string Target, RecalculationRequest Request, int? CreatedBy);

    /// <summary>Фейк оркестратора: запам'ятовує періоди, нічого не пише.</summary>
    private sealed class RecordingRunner : ICalculationRunner
    {
        private readonly ConcurrentQueue<int> periods = new();

        public IReadOnlyList<int> Periods => [.. periods];

        public Task<ModuleProfile> RunAsync(
            long calculationRunId, long documentId, PeriodKey periodKey,
            IReadOnlyList<CalculationBindingRef> bindings, IJobProgress progress, CancellationToken ct)
        {
            periods.Enqueue(periodKey.Value);
            return Task.FromResult(new ModuleProfile());
        }
    }

    private sealed class RecordingProgress(string jobId) : IJobProgress, IJobIdentity
    {
        public string JobId => jobId;

        public string? Last { get; private set; }

        public Task ReportAsync(int percent, string? message, CancellationToken ct)
        {
            Last = message;
            return Task.CompletedTask;
        }
    }
}

/// <summary>Збірка <see cref="RecalculationJob"/> для тестів нічного розкладу: фаза формул нічого не пише.</summary>
internal static class NightlyJobParts
{
    public static RecalculationJob Job(
        EcrDbContext db, ICalculationRunner runner, IBackgroundJobScheduler jobs, DateTime at,
        Func<RecalculationRequest, Task>? probe = null, bool withGraph = true,
        IDependencyGraphProvider? graph = null, Microsoft.Extensions.Logging.ILogger<RecalculationJob>? logger = null)
    {
        var clock = new TestClock(at);
        return new RecalculationJob(
            db, runner, RunHandler(db, clock), FormulaService(), clock, jobs,
            dependencyGraph: withGraph ? graph ?? DependencyGraphTestKit.Provider(db) : null, logger: logger)
        {
            NightlyDecisionProbe = probe,
        };
    }

    private static RunCalculationHandler RunHandler(EcrDbContext db, TestClock clock)
        => new(
            Substitute.For<IPeriodStore>(),
            Substitute.For<IWorkflowStore>(),
            new CalculationResultStore(db, clock),
            Substitute.For<IBackgroundJobScheduler>(),
            new UnitOfWork(db),
            Substitute.For<Ecr.Application.Security.IAccessDecisionService>(),
            Substitute.For<ICurrentUser>(),
            clock);

    /// <summary>Фаза формул шаблону нічого не пише — тести про розклад і прогони.</summary>
    private static RecalculationService FormulaService()
    {
        var rows = Substitute.For<IRowStore>();
        rows.GetTableInstancesAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<TableInstanceRef>>([]));

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var header = Substitute.For<IDocumentHeaderStore>();
        header.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, ExpressionValue>());

        return new(
            Substitute.For<ICellStore>(),
            rows,
            Substitute.For<IPeriodStore>(),
            Substitute.For<IMetadataCache>(),
            Substitute.For<ITemplateVersionStore>(),
            Substitute.For<IFormulaEngine>(),
            units,
            Substitute.For<IRegistryStore>(),
            header,
            Substitute.For<IAuditWriter>(),
            new TestClock(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)),
            Substitute.For<IUnitOfWork>(), Substitute.For<ISheetEditGate>());
    }
}
