using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// <c>P3</c> (перф-аудит шляху запису): звернень до БД на одне подання аркуша
/// не більшає з кількістю таблиць документа.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Що було: <c>SubmitSheetHandler</c> читав зріз (<c>ReadSliceAsync</c>) і
/// рядки (<c>GetRowIdsAsync</c>) ПО ОДНОМУ екземпляру таблиці — і у валідації,
/// і в знімку подання, — під винятковим блокуванням аркуша
/// (<c>ISheetEditGate.EnterSubmitAsync</c>). На документі з ~90 таблицями —
/// ~90+ послідовних походів у базу, поки правки аркуша чекають.
/// </para>
/// <para>
/// ⚠ Лічильник — <see cref="SqlClientCommandCounter"/> (бачить і сирі команди
/// повз EF) з <c>AsyncLocal</c>-фільтром: зараховується лише те, що виконало
/// саме подання, а не сусідні тести процесу.
/// </para>
/// <para>
/// ⚠ Обсяг храповика — клітинки, рядки й перевірка прив'язок методологій.
/// <c>IMethodologyStore</c> тут справжній: доти прив'язки питались
/// <c>GetMethodologyIdsBoundToTableAsync</c> у циклі по таблицях аркуша (N
/// звернень, коли жодна таблиця не прив'язана або прив'язана остання); тепер —
/// одним <c>GetMethodologyIdsBoundToTablesAsync</c>. Обидва випадки —
/// «не прив'язано» і «прив'язана остання таблиця» — під лічильником.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed class SubmitSheetQueryCountTests(SqlServerFixture sql)
{
    private const int UserId = 1;

    private const int RowsPerTable = 3;

    private const int ColumnsPerTable = 3;

    /// <summary>Стеля звернень до БД на одне подання — незалежно від кількості таблиць.</summary>
    /// <remarks>
    /// ⛔ Лише знижується. Точка відліку — замір на коміті P3: 14 на 3 і на 12
    /// таблицях. До P3 (виміряно тим самим тестом): 3 таблиці — 20, 12 таблиць —
    /// 47, тобто 11 + 3N (зріз і рядки на таблицю у валідації, зріз на таблицю
    /// в знімку).
    /// <para>
    /// ✎ Сховище методологій стало справжнім (доти — підставне, 0 звернень):
    /// стеля 14 + 1 (прив'язки аркуша одним запитом) = 15 для аркуша без
    /// прив'язки, + 1 (свіжість результатів методологій) = 16 для аркуша з
    /// прив'язкою. До пакетного методу на тому самому обсязі: без прив'язки
    /// 17 на 3 і 26 на 12 таблицях, з прив'язкою останньої — 18 і 27.
    /// </para>
    /// <para>
    /// ✎ AN-36: подання бере ще два спільні applock-и перед винятковим блокуванням
    /// аркуша — структури документа (L6-02, перенос версії) і шапки (L6-06,
    /// правка шапки). Свідомі +2, не дрейф: без прив'язки 14 → 16, з
    /// прив'язкою 15 → 17 (стелі 15/16 мали по одному запасу).
    /// </para>
    /// <para>
    /// ✎ F5: ворота «місяць чекає каскаду джерела» (<see cref="Ecr.Infrastructure.Jobs.SourceCascadePendingGate"/>) — справжні, рівно ОДИН
    /// запит черги (і розширений ланками джерел, коли в графі є ребра) на подання документа без живої задачі каскаду. Свідомі +1:
    /// 16 → 17, 17 → 18.
    /// </para>
    /// </remarks>
    private const int MaxCommandsUnbound = 17;

    private const int MaxCommandsBound = 18;

    /// <summary>
    /// ✎ Огляд M1 (D-577, L6): кожна таблиця аркуша — своя методологія з опублікованою версією й обов'язковим входом.
    /// Перевірка входів подання планує ОДИН раз на аркуш: прив'язки таблиць, межі періоду, версії, правила, вимоги, поля
    /// читання, підписи — по одному зверненню на вид даних для всіх методологій (<c>MethodologyRequiredInputs.PrefetchAsync</c>),
    /// зрізи екземплярів уже прочитано валідацією. Замір 27.11: 25 = 18 + 7 під замком аркуша, однаково на 3 і на 12 таблицях.
    /// Без наперед прочитаного — 35 і 80 (по 5 звернень на таблицю): мутація червонить рівність.
    /// </summary>
    private const int MaxCommandsRequiredInputs = MaxCommandsBound + 7;

    /// <summary>
    /// The commands before the transaction, when no edit waits yet. Every submission asks whether the source data changed since the
    /// calculation (<c>DocumentSourceIssues.ListAsync</c>): the version of the source settings, one aggregate over <c>cfg.Template</c>;
    /// if the database has a source at all, also the approval states of this document's month and the source state its run
    /// recorded. No recorded state, as here - the question ends. They grow neither with the tables nor with the documents.
    /// Exactly these: one more must turn the test red. The ceilings above exist because of the exclusive lock and hold inside the transaction.
    /// </summary>
    private static readonly string[] CommandsBeforeLocks =
    [
        // Is there a table of the document this month doesn't have yet (SheetNameRecalculation.OpenMonthAsync): sheets, tables, the month.
        "SELECT [s].[Id], [s].[Code], [s].[TemplateVersionId]",
        "SELECT [t].[Id], [t].[SheetDefId]",
        "SELECT [t].[TableDefId], [t].[SheetCopyId]",
        "SourceStateChangedAt",
        "SELECT [a].[Id], [a].[DocumentId], [a].[PeriodKey], [a].[SheetDefId], [a].[SheetCopyId], [a].[Status], [a].[ApprovedAt]",

        // The recorded state of the run of the month, own SQL since the marks are read for many documents at once: still one command.
        "WITH a AS (SELECT j.D, d.ProjectId, j.Periods",
    ];

    /// <summary>
    /// The question whether a registry is being saved (<c>RegistrySaves.FreeAtAsync</c>): one command in a short transaction of its own, over before
    /// the submission takes its first lock. It is counted inside a transaction, but not under the exclusive lock the ceilings are for.
    /// </summary>
    private const string RegistryMoment = "SET LOCK_TIMEOUT 0;";

    /// <summary>
    /// F335: a rule in every table reads a methodology's result - the bindings and the results of all tables, once for the sheet. Without such a rule
    /// the ceilings above hold as they were: the submission is built with the reader of results in every case.
    /// </summary>
    private const int MaxCommandsResultInRule = MaxCommandsBound + 2;

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    private static int _counter;

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(true, false, true)]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P3")]
    public async Task Подання_аркуша_робить_стільки_ж_звернень_до_БД_на_3_і_на_12_таблицях(
        bool bindLastTable, bool requiredInputs, bool resultInRule = false)
    {
        var warm = await ArrangeAsync(tableCount: 1, bindLastTable, requiredInputs);

        // ⚠ Прив'язана саме ОСТАННЯ таблиця аркуша: поштучний цикл, що
        // виходить на першій прив'язаній, пройшов би тоді всі N таблиць.
        // ✎ Огляд M1: з обов'язковими входами — прив'язана КОЖНА таблиця (план на аркуш, а не на таблицю).
        var small = await ArrangeAsync(tableCount: 3, bindLastTable, requiredInputs);
        var large = await ArrangeAsync(tableCount: 12, bindLastTable, requiredInputs);

        // A source in the database, as a database in use has one. Without it the question ends at the first command, so the number
        // depended on whether an earlier test had left a source behind.
        var source = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(monthColumns: 1);
        await using (var db = CreateContext())
        {
            await db.Templates.Where(t => t.Id == source.TemplateId)
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.SingleDocumentPerProject, true));
        }

        // The first submission pays for the EF model and the plan cache. It comes after ALL documents are arranged: the settings of the
        // sources are remembered for one set of templates (SourceLinks.LoadCachedAsync, read before the transaction and its locks),
        // and every arranged document adds a template, so the next submission reads them once more, whatever its number of tables.
        await SubmitMeasuredAsync(warm, requiredInputs, resultInRule);

        var (smallCount, _, smallDetail) = await SubmitMeasuredAsync(small, requiredInputs, resultInRule);
        var (largeCount, largeLocked, largeDetail) = await SubmitMeasuredAsync(large, requiredInputs, resultInRule);

        // ⛔ Подання справді зняло всі клітинки — інакше «мало звернень»
        // доводило б лише, що зріз порожній.
        Assert.Equal(12 * RowsPerTable * ColumnsPerTable, (await SubmittedAsync(large)).Cells.Count);

        Assert.True(
            largeCount == smallCount,
            $"Подання: 3 таблиці — {smallCount} звернень, 12 таблиць — {largeCount}. "
            + "Кількість звернень росте з кількістю таблиць (N+1 під винятковим блокуванням аркуша).\n"
            + $"— 3 таблиці —\n{smallDetail}\n— 12 таблиць —\n{largeDetail}");

        // ✎ F5: ворота каскаду — рівно один запит черги, хоч би скільки таблиць.
        Assert.Equal(1, CountOf(largeDetail, "ecr:f5-cascade-gate"));
        Assert.Contains("ecr:f5-cascade-gate */ DECLARE @t", largeDetail, StringComparison.Ordinal); // розширений шлях

        var ceiling = resultInRule ? MaxCommandsResultInRule : requiredInputs ? MaxCommandsRequiredInputs : bindLastTable ? MaxCommandsBound : MaxCommandsUnbound;
        Assert.Equal(1, CountOf(largeDetail, RegistryMoment));
        Assert.True(
            largeDetail.IndexOf(RegistryMoment, StringComparison.Ordinal) < largeDetail.IndexOf("sp_getapplock", StringComparison.Ordinal),
            $"The registries are asked after the submission took a lock: their saves would wait until it ends.\n{largeDetail}");
        Assert.True(
            largeLocked - 1 <= ceiling,
            $"Submission: {largeLocked - 1} commands inside the transaction, ceiling {ceiling}.\n{largeDetail}");
        var notOnce = Array.FindAll(CommandsBeforeLocks, c => CountOf(largeDetail, c) != 1);
        Assert.True(
            largeCount - largeLocked == CommandsBeforeLocks.Length && notOnce.Length == 0,
            $"Submission: {largeCount - largeLocked} commands before the transaction, expected {CommandsBeforeLocks.Length}. "
            + $"Not found exactly once: {(notOnce.Length == 0 ? "none" : string.Join("; ", notOnce))}. The commands as sent:\n{largeDetail}");
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P3")]
    public async Task Зріз_подання_й_ContentHash_ті_самі_що_з_поштучного_читання_кожної_таблиці()
    {
        var doc = await ArrangeAsync(tableCount: 5);

        // Очікуване — рівно так, як рахував обробник до P3: поштучний
        // `ReadSliceAsync` кожного екземпляра, фільтр за періодом, той самий
        // серіалізатор і той самий SHA-256.
        string expected;
        await using (var db = CreateContext())
        {
            var bulk = new BulkCellLoader(sql.ConnectionString, 1000);
            var rows = new RowStore(db, bulk, new FixedClock(DateTime.UtcNow));
            var cells = new NormalizedCellStore(db);
            var instances = await rows.GetTableInstancesAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
            Assert.Equal(5, instances.Count);

            var all = new List<CellRecord>();
            foreach (var instance in instances)
            {
                all.AddRange(await cells.ReadSliceAsync(instance.TableInstanceId, CancellationToken.None));
            }

            expected = SubmissionPayload.Write(all.Where(c => c.Address.PeriodKey.Value == doc.PeriodKey.Value));
        }

        await SubmitMeasuredAsync(doc);
        var (payload, hash, cellsRead) = await SubmittedAsync(doc);

        Assert.Equal(5 * RowsPerTable * ColumnsPerTable, cellsRead.Count);
        Assert.Equal(expected, payload);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(expected))), hash);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P3")]
    public async Task Пакетні_прив_язки_таблиць_дорівнюють_об_єднанню_поштучних()
    {
        var doc = await ArrangeAsync(tableCount: 4, bindLastTable: true);
        var tableIds = doc.Tables.Select(t => t.TableDefId).ToList();

        await using var db = CreateContext();
        var store = new MethodologyStore(db);

        var expected = new SortedSet<int>();
        foreach (var id in tableIds)
        {
            expected.UnionWith(await store.GetMethodologyIdsBoundToTableAsync(id, CancellationToken.None));
        }

        Assert.Single(expected);
        Assert.Equal([.. expected], await store.GetMethodologyIdsBoundToTablesAsync(tableIds, CancellationToken.None));

        // Без прив'язаної (останньої) таблиці — порожньо: чужі прив'язки не просочуються.
        Assert.Empty(await store.GetMethodologyIdsBoundToTablesAsync(tableIds[..^1], CancellationToken.None));
        Assert.Empty(await store.GetMethodologyIdsBoundToTablesAsync([], CancellationToken.None));
    }

    /// <summary>
    /// F335: "Validate" with a rule over a result in every table: the bindings and the results are read once, for 12 tables as for 3. Without such a
    /// rule it is what it was.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F335")]
    public async Task A_check_reads_the_results_once_for_all_tables()
    {
        var docs = new Dictionary<int, Scenario>
        {
            [3] = await ArrangeAsync(tableCount: 3, bindLastTable: true),
            [12] = await ArrangeAsync(tableCount: 12, bindLastTable: true),
        };
        var seen = new Dictionary<(int Tables, bool Rule), (int Commands, long Pages)>();
        foreach (var (tables, doc) in docs)
        {
            foreach (var rule in new[] { false, true })
            {
                seen[(tables, rule)] = await CheckMeasuredAsync(doc, rule);
            }
        }

        var report = string.Join("; ", seen.Select(x => string.Create(
            CultureInfo.InvariantCulture, $"{x.Key.Tables} tables, rule {x.Key.Rule}: {x.Value.Commands} commands, {x.Value.Pages} pages")));
        Assert.True(seen[(3, false)].Commands == seen[(12, false)].Commands, report);
        Assert.True(seen[(3, true)].Commands == seen[(12, true)].Commands, report);
        Assert.True(seen[(12, true)].Commands == seen[(12, false)].Commands + 2, report);
        Assert.True(seen[(12, true)].Pages - seen[(12, false)].Pages <= MaxPagesOfResults, report);
    }

    /// <summary>The bindings and the results of a small document; a scan of either table would be far above.</summary>
    private const int MaxPagesOfResults = 200;

    private async Task<(int Commands, long Pages)> CheckMeasuredAsync(Scenario doc, bool resultInRule)
    {
        await using var db = CreateContext();
        var clock = new FixedClock(new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc));
        var methodologies = new MethodologyStore(db);
        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>()).Returns(new Dictionary<string, ExpressionValue>());
        var handler = new Ecr.Application.Documents.ValidateDocumentHandler(
            new NormalizedCellStore(db), new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), clock), Metadata(doc, resultInRule),
            Substitute.For<IValidationResultStore>(), new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()), headers, clock,
            Substitute.For<IUnitOfWork>(), Substitute.For<IAccessDecisionService>(), User(), new RegistryStore(db), new TemplateVersionStore(db),
            methodologies: methodologies,
            shownResults: new Ecr.Application.Calculations.ShownResults(methodologies, new CalculationResultStore(db, clock), router: null));

        // The first call pays for the model and the plans.
        await handler.RevalidateAsSystemAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
        int commands;
        using (var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true }))
        {
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            try
            {
                await handler.RevalidateAsSystemAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            counter.AssertObserved();
            commands = counter.Tally.Snapshot().Total;
        }

        var (pages, _) = await PagesOf.SmallestAsync(db, async () =>
        {
            await handler.RevalidateAsSystemAsync(doc.DocumentId, doc.PeriodKey, CancellationToken.None);
            return true;
        });
        return (commands, pages);
    }

    /// <summary>Одне подання під лічильником; повертає число звернень і їх розклад.</summary>
    private async Task<(int Total, int Locked, string Detail)> SubmitMeasuredAsync(
        Scenario doc, bool requiredInputs = false, bool resultInRule = false)
    {
        await using var db = CreateContext();
        var handler = BuildSubmit(db, doc, requiredInputs, resultInRule);

        var texts = new List<string>();
        using var counter = new SqlClientCommandCounter(new CommandTally(), command =>
        {
            if (Measuring.Value is not { Value: true })
            {
                return false;
            }

            lock (texts)
            {
                texts.Add(command.CommandText ?? string.Empty);
            }

            return true;
        });

        counter.Tally.Reset();
        var flag = new StrongBox<bool>(true);
        Measuring.Value = flag;
        try
        {
            await handler.HandleAsync(
                doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value, acknowledgeWarnings: resultInRule, CancellationToken.None);
        }
        finally
        {
            flag.Value = false;
            Measuring.Value = null;
        }

        counter.AssertObserved();
        var seen = counter.Tally.Snapshot();

        var detail = new StringBuilder(seen.Format());
        var i = 0;
        foreach (var text in texts)
        {
            var flat = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            detail.AppendLine(CultureInfo.InvariantCulture, $"  {++i,2}. {(flat.Length > 160 ? flat[..160] + "…" : flat)}");
        }

        return (seen.Total, seen.InTransaction, detail.ToString());
    }

    private async Task<(string Payload, string Hash, IReadOnlyList<SubmissionPayloadCell> Cells)> SubmittedAsync(Scenario doc)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT TOP (1) PayloadJson, ContentHash FROM calc.SubmissionSnapshot "
            + $"WHERE DocumentId = {doc.DocumentId} AND SheetDefId = {doc.SheetDefId} "
            + $"AND PeriodKey = {doc.PeriodKey.Value} ORDER BY Id DESC";
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "Зрізу подання немає.");
        var payload = reader.GetString(0);
        // `ContentHash` у базі — varbinary; обробник рахує його hex-рядком.
        var hash = Convert.ToHexStringLower((byte[])reader.GetValue(1));
        return (payload, hash, SubmissionPayload.Read(payload));
    }

    /// <summary>
    /// Документ з <paramref name="tableCount"/> таблицями одного аркуша; у кожній
    /// перша колонка обов'язкова (щоб валідація читала кожну таблицю), усі
    /// клітинки заповнені (щоб подання пройшло).
    /// </summary>
    private async Task<Scenario> ArrangeAsync(int tableCount, bool bindLastTable = false, bool requiredInputs = false)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: ColumnsPerTable, rowCount: RowsPerTable);
        var now = new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
        var loader = new BulkCellLoader(sql.ConnectionString, 1000);

        var tables = new List<(int TableDefId, IReadOnlyList<int> ColumnIds, IReadOnlyList<long> RowIds)>
        {
            (doc.TableDefId, doc.ColumnDefIds, doc.RowIds),
        };

        await using (var db = builder.CreateContext())
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
            if (bindLastTable)
            {
                // A sheet with a methodology is submitted after a calculation.
                var run = new Ecr.Domain.Entities.Calculations.CalculationRun(doc.ProjectId, doc.PeriodKey.Value, triggeredByUserId: null, now, doc.DocumentId);
                run.Complete("Succeeded", now, "{}", errorMessage: null);
                run.MakeCurrent();
                db.CalculationRuns.Add(run);
            }

            for (var t = 1; t < tableCount; t++)
            {
                var tag = $"{Interlocked.Increment(ref _counter)}X{Guid.NewGuid():N}"[..12].ToUpperInvariant();
                var table = new TableDef(
                    doc.SheetDefId, EcrCode.Create($"TQ{tag}"), Name($"Table {tag}"), t + 1,
                    TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
                db.TableDefs.Add(table);
                await db.SaveChangesAsync();

                var columns = new List<ColumnDef>();
                for (var c = 1; c <= ColumnsPerTable; c++)
                {
                    var column = new ColumnDef(table.Id, EcrCode.Create($"Q{c}_{tag}"), Name($"Col {c}"), c, CellDataType.Decimal);
                    columns.Add(column);
                    db.ColumnDefs.Add(column);
                }

                await db.SaveChangesAsync();

                var instanceId = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None);
                var firstRowId = await loader.ReserveIdsAsync("doc.TableRowSeq", RowsPerTable, CancellationToken.None);
                db.TableInstances.Add(new TableInstance(doc.PeriodKey, instanceId, doc.DocumentId, table.Id, now));

                var rowIds = new List<long>();
                for (var r = 0; r < RowsPerTable; r++)
                {
                    db.TableRows.Add(new TableRow(
                        doc.PeriodKey, firstRowId + r, instanceId, RowKey.Create($"R{r + 1}_{tag}"), r + 1, now));
                    rowIds.Add(firstRowId + r);
                }

                await db.SaveChangesAsync();
                tables.Add((table.Id, [.. columns.Select(c => c.Id)], rowIds));
            }

            if (requiredInputs)
            {
                // ✎ Огляд M1: кожна таблиця — своя методологія з опублікованою версією (правило «усі рядки») і обов'язковим
                // входом у другій (числовій) колонці, як на live (методологія на таблицю). Клітинки заповнені — подання проходить.
                foreach (var (tableId, columnIds, _) in tables)
                {
                    var methodology = new Ecr.Domain.Entities.Calculations.Methodology(
                        EcrCode.Create($"SQ_{Guid.NewGuid():N}"[..20]), Name("m"));
                    db.Methodologies.Add(methodology);
                    await db.SaveChangesAsync();
                    var version = new Ecr.Domain.Entities.Calculations.MethodologyVersion(
                        methodology.Id, "1.0", CalculationLevel.Configuration, 1, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                    version.Publish(2, "m1", new DateOnly(2026, 1, 1), testsPassed: true, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
                    db.MethodologyVersions.Add(version);
                    await db.SaveChangesAsync();
                    db.MethodologyRules.Add(new Ecr.Domain.Entities.Calculations.MethodologyRule(version.Id, EcrCode.Create("ALL"), "{}", 100));
                    db.CalculationBindings.Add(new CalculationBinding(tableId, columnIds[^1], methodology.Id, "tons", "{}"));
                    db.MethodologyRequiredInputs.Add(new Ecr.Domain.Entities.Calculations.MethodologyRequiredInput(
                        version.Id, columnIds[1], RequiredInputSeverity.Block, hint: null));
                }

                await db.SaveChangesAsync();
            }
            else if (bindLastTable)
            {
                // `MethodologyId` навмисно без FK (Q-222) — самої методології не треба.
                var (lastTableId, lastColumns, _) = tables[^1];
                db.CalculationBindings.Add(new CalculationBinding(
                    lastTableId, lastColumns[^1], methodologyId: 900_000 + Interlocked.Increment(ref _counter),
                    "tons", "{}"));
                await db.SaveChangesAsync();
            }
        }

        var values = new StringBuilder();
        var n = 0;
        foreach (var (tableDefId, columnIds, rowIds) in tables)
        {
            foreach (var rowId in rowIds)
            {
                foreach (var columnId in columnIds)
                {
                    values.Append(values.Length == 0 ? string.Empty : ", ")
                          .Append(CultureInfo.InvariantCulture,
                              $"({doc.PeriodKey.Value}, {rowId}, {columnId}, {tableDefId}, {++n}.25, 0, 0)");
                }
            }
        }

        await using (var connection = new SqlConnection(sql.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty) VALUES "
                + values;
            await command.ExecuteNonQueryAsync();
        }

        return new Scenario(doc, tables);
    }

    private static SubmitSheetHandler BuildSubmit(
        EcrDbContext db, Scenario doc, bool requiredInputs = false, bool resultInRule = false)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);
        var clock = new FixedClock(new DateTime(2026, 2, 1, 9, 0, 0, DateTimeKind.Utc));

        var documents = Substitute.For<IDocumentStore>();
        documents.HasSheetAsync(doc.DocumentId, doc.SheetDefId, Arg.Any<CancellationToken>()).Returns(true);
        documents.FindProjectIdAsync(doc.DocumentId, Arg.Any<CancellationToken>()).Returns(doc.ProjectId);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(Profile());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CanSubmitAsync(
                  Arg.Any<AccessProfile>(), doc.DocumentId, doc.SheetDefId, Arg.Any<PeriodKey>(),
                  Arg.Any<CancellationToken>())
              .Returns(EditDecision.Allow());
        access.CurrentApprovalStepAsync(doc.DocumentId, doc.SheetDefId, Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
              .Returns((ApprovalStepView?)null);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());
        headers.GetValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<int, DocumentHeaderValueData>());

        // ⛔ Справжнє сховище методологій: перевірка прив'язок аркуша (та
        // сама, що визначає, чи питати про застарілість) — у храповику.
        var methodologies = new MethodologyStore(db);

        var metadata = Metadata(doc, resultInRule);
        var snapshot = metadata.GetAsync(doc.TemplateVersionId, CancellationToken.None).GetAwaiter().GetResult();
        access.ReadScopeAsync(Arg.Any<AccessProfile>(), doc.DocumentId, Arg.Any<CancellationToken>())
              .Returns(call => DocumentReadScope.For(call.Arg<AccessProfile>(), doc.ProjectId, snapshot));

        return new SubmitSheetHandler(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), new WorkflowStore(db), documents,
            metadata, access,
            new Ecr.Application.Validation.ValidationEngine(new RealFormulaEngine()),
            headers,
            new UnitOfWork(db), User(), clock, new SheetEditGate(db),
            Recalculation(db, doc, metadata, clock),
            methodologies,
            new TemplateVersionStore(db),
            new RegistryStore(db),
            new AuditWriter(db),
            cascadeGate: NonConsumerCascadeGate(db),
            requiredInputs: requiredInputs ? new Ecr.Application.Documents.RequiredInputs.RequiredInputsScanner(methodologies, new PeriodStore(db)) : null,
            registrySaves: new RegistrySaves(db, clock),
            shownResults: new Ecr.Application.Calculations.ShownResults(methodologies, new CalculationResultStore(db, clock), router: null));
    }

    /// <summary>
    /// ✎ F5 (п. 1 огляду): у графі Є ребро «джерело → споживач», але не для шаблону цього документа — ворота йдуть
    /// розширеним запитом (ланки джерел) і однаково роблять рівно ОДНЕ звернення: стелі не зростають.
    /// </summary>
    private static Ecr.Infrastructure.Jobs.SourceCascadePendingGate NonConsumerCascadeGate(EcrDbContext db)
    {
        var graph = Substitute.For<IDependencyGraphProvider>();
        graph.GetAsync(Arg.Any<CancellationToken>()).Returns(new Ecr.Application.DocumentDependencies.DependencyGraphSnapshot(
            "f5", [], [],
            [new Ecr.Application.DocumentDependencies.TemplateDependency(
                -1, -2, new Ecr.Expressions.Binding.PeriodScope(Ecr.Expressions.Binding.PeriodScopeKind.Year, 0), true, false)],
            [], [], []));
        return new Ecr.Infrastructure.Jobs.SourceCascadePendingGate(db, gateCache: null, graph)
        {
            AutoBindingsProbe = _ => Task.FromResult<IReadOnlyCollection<int>>([1]),
        };
    }

    private static int CountOf(string text, string fragment)
    {
        var count = 0;
        for (var at = text.IndexOf(fragment, StringComparison.Ordinal); at >= 0; at = text.IndexOf(fragment, at + 1, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>Перерахунок аркуша на реальних сховищах (формул у знімку немає).</summary>
    private static RecalculationService Recalculation(EcrDbContext db, Scenario doc, IMetadataCache metadata, IClock clock)
    {
        var bulk = new BulkCellLoader(db.Database.GetConnectionString()!, 1000);

        var periods = Substitute.For<IPeriodStore>();
        periods.FindPeriodBoundsAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns(new PeriodBounds(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31)));
        periods.FindPeriodStateAsync(doc.DocumentId, doc.PeriodKey.Value, Arg.Any<CancellationToken>())
               .Returns((PeriodState?)PeriodState.Open);

        var versions = Substitute.For<ITemplateVersionStore>();
        versions.ListFormulaDependenciesAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);

        var units = Substitute.For<IUnitCatalog>();
        units.GetAsync(Arg.Any<CancellationToken>()).Returns(UnitCatalogSnapshot.Empty);

        var headers = Substitute.For<IDocumentHeaderStore>();
        headers.GetExpressionValuesAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
               .Returns(new Dictionary<string, ExpressionValue>());

        return new RecalculationService(
            new NormalizedCellStore(db), new RowStore(db, bulk, clock), periods, metadata, versions,
            new RealFormulaEngine(), units, Substitute.For<IRegistryStore>(), headers,
            new AuditWriter(db), clock, new UnitOfWork(db), new SheetEditGate(db));
    }

    /// <summary>Знімок структури з реальними ідентифікаторами; перша колонка кожної таблиці обов'язкова.</summary>
    private static IMetadataCache Metadata(Scenario doc, bool resultInRule = false)
    {
        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create($"SH{doc.SheetDefId}"), Name("Sheet"), 1);
        SetId(sheet, doc.SheetDefId);

        var columnsById = new Dictionary<int, ColumnDef>();
        var ordinal = 0;
        foreach (var (tableDefId, columnIds, _) in doc.Tables)
        {
            var table = new TableDef(doc.SheetDefId, EcrCode.Create($"TB{tableDefId}"), Name("Table"), ++ordinal,
                TableLayoutKind.PerPeriodInstance, TableRowMode.Dynamic);
            SetId(table, tableDefId);

            for (var c = 0; c < columnIds.Count; c++)
            {
                var column = new ColumnDef(tableDefId, EcrCode.Create($"C{columnIds[c]}"), Name("Col"), c + 1,
                    resultInRule && c == columnIds.Count - 1 ? CellDataType.Calculated : CellDataType.Decimal);
                SetId(column, columnIds[c]);
                column.SetRequired(c == 0);
                table.AddColumn(column);
                columnsById[column.Id] = column;
            }

            if (resultInRule)
            {
                table.AddValidationRule(new ValidationRule(
                    tableDefId, EcrCode.Create("RESULT"), ValidationSeverity.Warning, scope: 1, $"[C{columnIds[^1]}] >= 0", Name("Not below zero")));
            }

            sheet.AddTable(table);
        }

        var snapshot = new TemplateVersionSnapshot(
            TemplateVersionId: doc.TemplateVersionId, PresentationRevision: 0, Sheets: [sheet],
            ColumnsById: columnsById,
            RowsByKey: new Dictionary<(int, string), RowDef>());

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(snapshot);
        return metadata;
    }

    private static void SetId(object entity, int id)
        => typeof(Entity<int>).GetProperty("Id")!.SetValue(entity, id);

    private static LocalizedText Name(string value)
        => new(new Dictionary<string, string> { ["en"] = value });

    private static AccessProfile Profile() => new()
    {
        OwnerScopedProjectIds = new HashSet<int>(),
        CacheKey = "p", UserId = UserId, SecurityStamp = "s",
        Permissions = new HashSet<string>(), Grants = new Dictionary<string, GrantLevel>(),
        Denies = new HashSet<string>(), RoleIds = new HashSet<int>(),
    };

    private static ICurrentUser User()
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);
        return user;
    }

    private EcrDbContext CreateContext()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);

    private sealed record Scenario(
        TestDocument Document,
        IReadOnlyList<(int TableDefId, IReadOnlyList<int> ColumnIds, IReadOnlyList<long> RowIds)> Tables)
    {
        public long DocumentId => Document.DocumentId;

        public int SheetDefId => Document.SheetDefId;

        public int TemplateVersionId => Document.TemplateVersionId;

        public int ProjectId => Document.ProjectId;

        public PeriodKey PeriodKey => Document.PeriodKey;
    }

    private sealed class FixedClock(DateTime utcNow) : IClock
    {
        public DateTime UtcNow { get; } = utcNow;
    }
}
