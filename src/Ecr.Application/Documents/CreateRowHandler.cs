using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Додає рядок у динамічну таблицю.</summary>
public sealed class CreateRowHandler(
    IRowStore rowStore,
    IDocumentStore documents,
    IMetadataCache metadata,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IClock clock,
    ISheetEditGate sheetGate,

    // ⛔ EA-B: повторна перевірка передачі зрізу під блокуванням аркуша (заборона «Заповнено»/
    // ексклюзивність між рішенням і комітом). Контейнер передає завжди; `null` — лише тестові
    // фабрики, і тоді документ із передачами відхиляється (fail-closed).
    IEditAssignmentStore? assignments = null,

    // ✎ Q-17: дзеркальні рядки таблиць «місяці в колонках» (`Collection:MonthColumnRouting`). `null` або вимкнений
    // прапор — поведінка до Q-17 (рядок лише в екземплярі запиту).
    IMonthColumnRouter? monthRouter = null,

    // ✎ Журнал рядків (`aud.RowChange`): «додано рядок» у журналі аркуша — тією самою транзакцією, що й вставка.
    // Контейнер передає завжди; `null` — лише прямі конструктори тестів.
    IRowChangeAudit? rowAudit = null,

    // ✎ SHEETNAME (борг 09.11): перерахунок колонок SHEETNAME нового рядка. Контейнер передає завжди; `null` — лише
    // прямі конструктори тестів, і тоді задачі немає.
    IBackgroundJobScheduler? jobs = null,

    // ✎ B75: блокування рядків — повторно під замком аркуша. `null` — прямі конструктори тестів.
    IRowLockStore? rowLocks = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null,

    // F13: how the approved months that do not take the row are named, and in which language. `null` - only handlers built by hand in tests.
    IPeriodStore? periods = null,
    Common.ICurrentUser? currentUser = null)
{
    /// <summary>Походження запису журналу рядків для POST row — правка людини.</summary>
    public const string RowAuditOrigin = CellChangeOrigins.UserEdit;

    /// <summary>Створює рядок і повертає його ключ.</summary>
    /// <exception cref="Errors.BusinessRuleException">
    /// Таблиця не дозволяє динамічні рядки, перевищено <c>MaxDynamicRows</c>,
    /// або <c>RowKey</c> уже існує (<c>ECR-ROW-0409</c>).
    /// </exception>
    public async Task<RowKey> HandleAsync(long documentId, long tableInstanceId, RowKey? requestedKey,
                                          AccessProfile profile, CancellationToken ct)
        => (await CreateAsync(documentId, tableInstanceId, requestedKey, profile, ct).ConfigureAwait(false)).RowKey;

    /// <summary>Створює рядок; разом із ключем — ідентифікатор поставленої задачі формул (або <c>null</c>).</summary>
    /// <remarks>
    /// ✎ SHEETNAME (борг 09.11): колонкова формула <c>SHEETNAME()</c> нового рядка не має насіння (рядок порожній), і
    /// без окремої задачі комірка лишалась порожньою до ручного перерахунку. Задача — та сама, що після PATCH
    /// (<see cref="IFormulaRecalculationJob"/>), насіння «рядок × колонка SHEETNAME»; клієнт стежить за нею
    /// (<c>recalculationJobId</c>) і оновлює зріз, коли вона завершиться.
    /// </remarks>
    /// <param name="documentId">Документ із маршруту.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="requestedKey">Бажаний ключ; <c>null</c> — згенерувати.</param>
    /// <param name="profile">Профіль доступу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="shownVersionId">Template version the page shows; <c>null</c> - not compared (F381).</param>
    public async Task<CreateRowResult> CreateAsync(long documentId, long tableInstanceId, RowKey? requestedKey,
                                                   AccessProfile profile, CancellationToken ct, int? shownVersionId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ⛔ S-4: ВІДСУТНІЙ екземпляр дає те саме тіло 404, що й чужий/недоступний (без оракула існування).
        TableInstanceRef instance;
        try
        {
            instance = await rowStore.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false);
        }
        catch (Errors.NotFoundException)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // ⛔ Належність екземпляра таблиці документові з МАРШРУТУ + видимість документа (V-02): 404, не 403.
        // ⛔ P3 (оракул існування): «екземпляр чужого документа» і «документ недоступний» — ОДНА відповідь
        // (404 `err.ECR-DOC-0404.document`); окремий текст дозволяв вгадувати чужі `TableInstanceId`.
        var read = instance.DocumentId == documentId
            ? await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false)
            : EditDecision.Deny(EditDenyReason.NoGrant);
        if (!read.IsAllowed)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // ⛔ PT-8: видимий документ без права Document.View — 403, як на читанні зрізу (грант Write сам рядка не додає).
        // Системний записувач збору (`IsIntegrationWriter`) прав ролей не має — для нього як доти.
        if (!profile.IsIntegrationWriter)
        {
            await DocumentVisibility.RequirePermissionAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        }

        // ⛔ D-6: схована таблиця для читача НЕ ІСНУЄ — 404 ДО відмови «RowMode = Fixed», що називала її код.
        //
        // ⚠ EA6-D1: тіло — `tableInstance` (як у поштучного PATCH, книги й GET зрізу; D-6 і `HiddenTableConflictLeakTests`
        // це закріплюють). Відсутній і ЧУЖИЙ екземпляр вище — `document`, без оракула існування екземплярів.
        await DocumentVisibility
            .RequireTableVisibleAsync(
                access, profile, documentId, instance.TableInstanceId, instance.TableDefId, instance.PeriodKey, ct)
            .ConfigureAwait(false);

        DocumentStructure.EnsureShown(shownVersionId, instance.TemplateVersionId, documentId);
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);

        var table = snapshot.Sheets
            .SelectMany(sh => sh.Tables)
            .FirstOrDefault(t => t.Id == instance.TableDefId)
            // ⚠ Той самий факт, що й `ColumnDefHandlers.FindTable`/
            // `ValidationRuleHandlers` (2026-09-23): «таблиці з таким Id немає
            // в цій версії», незалежно від того, звідки до нього дійшли —
            // тому наявний ключ, а не новий.
            ?? throw new Errors.NotFoundException(
                "ECR-TMPL-0404", $"Table {instance.TableDefId} is not in the structure of version {instance.TemplateVersionId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.table",
                    ["tableDefId"] = instance.TableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["versionId"] = instance.TemplateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        // 1. Рядок можна додати лише туди, де це дозволяє режим. У Fixed склад
        //    рядків заданий шаблоном, і поява «зайвого» зламала б і формули з
        //    діапазонами, і звірку з еталоном.
        //
        // ⛔ Питаємо ДОМЕН (`AllowsDynamicRows`), а не режим напряму. Тут
        // стояло `RowMode != Dynamic` — власне, вужче визначення того самого
        // поняття, і через нього режим `Mixed` не приймав жодного рядка:
        // «фіксовані плюс свої» на практиці дорівнювало `Fixed`. Домен же
        // вважає `Mixed` динамічним, і на це спирається прив'язка виразів —
        // тобто два місця системи розуміли один режим по-різному.
        if (!table.AllowsDynamicRows)
        {
            throw new Errors.BusinessRuleException(
                "ECR-ROW-0409",
                $"Таблиця {table.Code} має RowMode = {table.RowMode}: рядки задані шаблоном і не додаються.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ROW-0409.rowsFromTemplate",
                    ["tableCode"] = table.Code,
                    ["tableName"] = table.NameL10n,
                    ["rowMode"] = table.RowMode.ToString(),
                });
        }

        // 2. Ключ: заданий користувачем або GUID у форматі "N" (ФВ-2.5). Потрібен
        //    уже тут — від нього залежить рішення про права (`RowIsReadOnly`).
        var key = requestedKey ?? RowKey.NewDynamic();

        // 3. Права — ДО транзакції й ВИНЯТКОВОГО блокування аркуша (P3).
        var createDecision = await RequireCreateAllowedAsync(profile, tableInstanceId, key, ct).ConfigureAwait(false);
        var sheetCode = snapshot.Sheets.FirstOrDefault(s => s.Id == table.SheetDefId)?.Code;

        // ⛔ C3. Решта — стан аркуша, стеля рядків, дубль ключа, `ordinal` і сама
        // вставка — ОДНІЄЮ транзакцією під блокуванням аркуша × періоду. Доти
        // все читалося поза транзакцією: поки подання тримало аркуш, POST row
        // бачив під RCSI `Draft` і вставляв рядок, якого немає в зрізі подання;
        // а два одночасні POST обидва бачили `existing.Count < max` і обидва
        // брали `ordinal = Count + 1` — стелю перевищено, порядковий номер
        // задвоєно (`CreateRowRaceTests`).
        // ✎ Q-17: склад рядків таблиці «місяці в колонках» — спільний на рік (якір авторитетний): рядок створюється в
        // якорі й у всіх наявних екземплярах таблиці за рік. Умова: прапор, MonthsInColumns, місячний проєкт, перегляд
        // у календарі (рішення несе `AnnualPeriods`) і є якір. Інакше — старий шлях.
        var mirror = await TryResolveMirrorAsync(instance, table, createDecision, ct).ConfigureAwait(false);

        // SHEETNAME: насіння лише для звичайного шляху (дзеркальні рядки Q-17 — таблиці місяців, без копій аркушів).
        IReadOnlyList<int> sheetNameColumns = jobs is null || mirror is not null
            ? []
            : SheetNameRecalculation.NewRowColumns(table, snapshot.ColumnsById);

        // ✎ B124 (D-491): дефолт колонки (`DefaultValue`) підставляється у формулах при читанні — і в агрегатах. Новий
        // рядок з дефолтом ЗМІНЮЄ SUM/COUNT/AVERAGE колонки (порожній без дефолту — ні), тож без насіння агрегати лишались
        // старими до наступної правки — у дзеркальному режимі Q-17 у ВСІХ місяцях року. Насіння «рядок × колонка з
        // дефолтом» живе в екземплярі запиту: каскад перераховує його період, а `inputColumns` будить читачів власника
        // в інших екземплярах (`CrossPeriodFanOut.RoutedInputsAsync`).
        IReadOnlyList<int> seedColumns = jobs is null
            ? []
            : [.. sheetNameColumns.Union(NewRowDefaultColumns(table))];
        // An empty row is told to the other months as well, rather once too often than not at all: see ColumnForOtherMonths. Not one of a table that has
        // rows of its own in each month: a script of another month never sees it. A formula may read rows of another month, but an empty one changes no number
        // of it, and one with defaults goes its own way (NewRowDefaultColumns).
        if (jobs is not null && mirror is null && snapshot.YearLayout && AnnualPeriodRule.IsKeptOnce(table.LayoutKind)
            && !table.Columns.Any(c => c.IsMonthColumn && seedColumns.Contains(c.Id))
            && ColumnForOtherMonths(table) is { } any)
        {
            seedColumns = [.. seedColumns.Union([any])];
        }

        var recalculation = jobs is null ? null : new ChangeRecalculation(jobs, outbox);
        long rowId = 0;
        IReadOnlySet<int>? closed = null;
        string? jobId = null;

        await uow.WriteDocumentAsync(access, profile, documentId,
            async innerCt =>
            {
                if (mirror is null)
                {
                    rowId = await CreateUnderLockAsync(
                            instance, table, tableInstanceId, key, profile, createDecision.AssignmentsPresent, sheetCode, innerCt)
                        .ConfigureAwait(false);
                }
                else
                {
                    (rowId, closed) = await CreateMirroredUnderLockAsync(
                            instance, table, key, profile, createDecision.AssignmentsPresent, sheetCode, mirror, innerCt)
                        .ConfigureAwait(false);
                }

                // ⛔ MI-02 (в): черга в базі — постановка ВСЕРЕДИНІ транзакції останнім оператором; Quartz — після коміту.
                if (recalculation is not null)
                {
                    await recalculation
                        .BeforeCommitAsync(
                            seedColumns.Count > 0 && rowId != 0 ? [new CalculationTarget(instance.DocumentId, new PeriodKey(instance.PeriodKey))] : [],
                            async token => jobId = await SheetNameRecalculation
                                .EnqueueNewRowAsync(jobs!, instance, rowId, seedColumns, profile.UserId, token)
                                .ConfigureAwait(false),
                            innerCt)
                        .ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        if (recalculation is not null)
        {
            await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);
        }

        var leftOut = closed is null
            ? null
            : await RowsLeftOut
                .ToldAsync(rowStore, access, periods, profile, instance, table, closed, [key.Value], currentUser?.Language, ct)
                .ConfigureAwait(false);
        return new CreateRowResult(key, jobId, leftOut);
    }

    /// <summary>
    /// ✎ B124: введені колонки таблиці з придатним дефолтом (D-491) — новий рядок змінює їхні агрегати. Умова — одна
    /// на всі шляхи створення рядків (<see cref="Recalculation.ColumnDefaultValues.SeedColumns"/>, B131).
    /// </summary>
    private static IEnumerable<int> NewRowDefaultColumns(TableDef table)
        => Recalculation.ColumnDefaultValues.SeedColumns(table);

    /// <summary>
    /// A column to name the new row by when no month column of it has a value. In a year layout the row is kept once, under the first month, and a script of
    /// another month may count the rows (<c>Count(T)</c>): only the job of the formulas tells those months, and a formula column is no input for it. A month
    /// column, if the table has one: by it the job finds also the months that are not calculated again, to mark them. In other layouts every month has the row,
    /// and its journal says so.
    /// </summary>
    /// <remarks>
    /// A table whose rows are kept in every month (<see cref="TryResolveMirrorAsync"/>) does not come here: the journal of each month has the row. Both of these
    /// keep to the safe side. The column named is the first one, so an empty row is told as an edit of January: February to December may be marked for it,
    /// also where a script takes only January and the row has nothing there. And a table without month columns is named by its first common column, though
    /// a script may take another one.
    /// </remarks>
    private static int? ColumnForOtherMonths(TableDef table)
        => table.Columns
            .Where(c => !c.IsDeleted && !c.IsComputed)
            .OrderByDescending(c => c.IsMonthColumn)
            .ThenBy(c => c.Ordinal)
            .Select(c => (int?)c.Id)
            .FirstOrDefault();

    /// <summary>Параметри дзеркального створення рядка.</summary>
    /// <param name="Document">Документ місячного проєкту.</param>
    /// <param name="Anchor">Якір року.</param>
    /// <param name="AnnualPeriods">Періоди календаря року (за зростанням) — їхній агрегат керує дозволом.</param>
    private sealed record Mirror(MonthRoutingDocument Document, PeriodKey Anchor, IReadOnlyList<int> AnnualPeriods);

    private async Task<Mirror?> TryResolveMirrorAsync(
        Ports.TableInstanceRef instance, TableDef table, EditDecision decision, CancellationToken ct)
    {
        // ⛔ Not for a sheet copy, as in PATCH (`PrepareRowMirrorAsync`): its rows are its own, the mirrors are the original's.
        if (monthRouter is not { Enabled: true }
            || instance.SheetCopyId is not null
            || !monthRouter.AppliesToTable(table)
            || decision.AnnualPeriods is not { Count: > 0 } annual)
        {
            return null;
        }

        var document = await monthRouter.GetDocumentAsync(instance.DocumentId, ct).ConfigureAwait(false);
        if (document is null)
        {
            return null;
        }

        var anchor = await monthRouter.AnchorOfAsync(document.ProjectId, PeriodKeyOf(instance).Year, ct).ConfigureAwait(false);
        return anchor is { } a ? new Mirror(document, a, [.. annual.Order()]) : null;
    }

    /// <summary>
    /// Q-17: створення рядка в якорі й усіх наявних екземплярах таблиці за рік — ОДНА транзакція.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⛔ Замки: ВСІ задіяні періоди (наявні екземпляри таблиці ∪ календар року) беруться ВИНЯТКОВО за зростанням
    /// ключа — так само, як <c>PatchCellsHandler</c> бере спільні (інакше «3→5» проти «5→3» дає дедлок). Обрано
    /// впорядковані замки періодів, а не один замок «документ-рік»: ключ замка в <c>sheetGate</c> — (документ, аркуш,
    /// період), окремого рівня «рік» немає, а новий ключ не зупинив би правки, які тримають замок свого місяця.
    /// </para>
    /// <para>
    /// ⚠ Стан — за ЛІНІЄЮ річного правила (<see cref="AnnualPeriodRule.AggregateStatus"/> над станами аркуша, взятими
    /// під замками), а не за станом якоря. Стеля <c>MaxDynamicRows</c> і дубль ключа — за якорем. Порядковий номер —
    /// якоря + 1 для всіх екземплярів. Екземпляр, що вже має цей ключ (розбіжність складу), пропускається.
    /// </para>
    /// <para>
    /// ⚠ Відомий проміжок: екземпляр, що з'явився між читанням переліку і комітом, отримає рядки якоря з його стану
    /// на момент свого створення (RCSI) — рядок цього запиту він не побачить. Закривається перевіркою складу
    /// (<c>ConsistencyCheck</c>, окремий крок Q-17).
    /// </para>
    /// </remarks>
    private async Task<(long RowId, IReadOnlySet<int> Closed)> CreateMirroredUnderLockAsync(
        Ports.TableInstanceRef instance, TableDef table, RowKey key, AccessProfile profile, bool assignmentsPresent,
        string? sheetCode, Mirror mirror, CancellationToken ct)
    {
        // ⛔ L6-02: структура документа — першою, до блокування аркуша.
        DocumentStructure.EnsureUnchanged(
            await sheetGate.EnterStructureForPeriodAsync(instance.DocumentId, exclusive: false, instance.PeriodKey, ct).ConfigureAwait(false),
            instance.TemplateVersionId,
            instance.DocumentId);

        // Якір авторитетний за складом: його екземпляр створюється ліниво, вузько (лише ця таблиця). ✎ B134: спільне з
        // PATCH/книгою (`MirroredRowCreation`).
        var (instances, anchorInstance) = await MirroredRowCreation
            .InstancesWithAnchorAsync(rowStore, instance, mirror.Anchor, ct)
            .ConfigureAwait(false);

        // ⛔ Замки — за зростанням ключа періоду.
        var periodsToLock = new SortedSet<int>(mirror.AnnualPeriods);
        periodsToLock.UnionWith(instances.Select(i => i.PeriodKey));
        periodsToLock.Add(instance.PeriodKey);

        var statuses = new Dictionary<int, DocumentStatus>();
        foreach (var period in periodsToLock)
        {
            var periodKey = new PeriodKey(period);
            await RowWriteLock.EnterAsync(sheetGate, instance.DocumentId, table.SheetDefId, periodKey, ct, instance.SheetCopyId).ConfigureAwait(false);
            statuses[period] = await sheetGate
                .EnterEditOfAsync(instance.DocumentId, table.SheetDefId, periodKey, instance.SheetCopyId, ct)
                .ConfigureAwait(false);
        }

        var aggregate = AnnualPeriodRule.AggregateStatus(mirror.AnnualPeriods.Select(p => statuses[p]));
        var stateReason = aggregate switch
        {
            DocumentStatus.Submitted => (EditDenyReason?)EditDenyReason.DocumentSubmitted,
            DocumentStatus.Approved => EditDenyReason.DocumentApproved,
            _ => null,
        };

        if (stateReason is { } denied)
        {
            throw new Errors.AccessDeniedException(
                "ECR-ACCS-0403",
                $"Рядок у цю таблицю додати не можна: {denied}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                    ["reason"] = denied.ToString(),
                });
        }

        // R4: the row would be later than the approval of the month on the screen, so the user would not see it there. The page of a
        // yearly version always stands on the first month and shows the rows of the whole year: there one open month is enough (above).
        if (statuses[instance.PeriodKey] == DocumentStatus.Approved
            && monthRouter?.RoutesComputedVersion(instance.TemplateVersionId) != true)
        {
            // The key: with the document beside it the answer names the month, the quarter or the year (`ReadableNames`).
            var month = instance.PeriodKey.ToString(System.Globalization.CultureInfo.InvariantCulture);
            throw new Errors.AccessDeniedException(
                "ECR-ACCS-0403",
                $"No row can be added while period {month} is shown: the sheet is approved for it.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.addRowMonthApproved",
                    ["reason"] = nameof(EditDenyReason.DocumentApproved),
                    ["month"] = month,
                    ["documentId"] = instance.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        await EnsureAssignmentsHoldAsync(instance, table, profile, assignmentsPresent, sheetCode, ct)
            .ConfigureAwait(false);

        // ✎ B75: ключ рядка, заблокований між рішенням і цим замком, — та сама відмова RowLocked.
        await EnsureKeyNotLockedAsync(instance, table, key, profile, sheetCode, ct).ConfigureAwait(false);

        // Стеля й дубль ключа — за якорем.
        var anchorRows = await rowStore.GetRowIdsAsync(anchorInstance.TableInstanceId, mirror.Anchor, ct).ConfigureAwait(false);
        if (table.MaxDynamicRows is { } max && anchorRows.Count >= max)
        {
            throw RowLimitReached(table, max);
        }

        if (anchorRows.ContainsKey(key.Value))
        {
            throw RowKeyExists(key);
        }

        var ordinal = await rowStore.GetMaxOrdinalAsync(anchorInstance.TableInstanceId, mirror.Anchor, ct)
            .ConfigureAwait(false) + 1;

        // Екземпляр, що вже має ключ (розбіжність складу), пропускається (✎ B134: спільне з PATCH/книгою).
        var (batches, present, closed) = await MirroredRowCreation
            .BatchesAsync(
                rowStore, instances, [key], ordinal, ct,
                new MirroredRowCreation.ApprovedMonths(table.SheetDefId, [anchorInstance.TableInstanceId]))
            .ConfigureAwait(false);

        // ✎ B124: екземпляр запиту вже мав ключ (розбіжність складу) — його наявний рядок і є насінням: рядок з'явився в
        // інших місяцях, і читачі власника мусять це побачити.
        var ownExisting = present.TryGetValue(instance.TableInstanceId, out var ownPresent)
            ? ownPresent.GetValueOrDefault(key.Value)
            : 0;

        var created = await rowStore.CreateRowsBatchAsync(batches, ct).ConfigureAwait(false);

        // Журнал рядків — кожен створений екземпляр (свій період): у журналі аркуша кожного місяця видно, звідки рядок.
        var now = clock.UtcNow;
        await WriteRowAuditAsync(
            [.. batches.SelectMany((batch, i) => created[i].Select(rowId => new RowChangeRecord(
                now, instance.DocumentId, batch.PeriodKey.Value, batch.TableInstanceId, instance.TableDefId, rowId,
                key.Value, RowChangeAction.Added, profile.UserId, RowAuditOrigin, CorrelationId: null)))],
            ct).ConfigureAwait(false);

        await documents
            .TouchAsync(instance.DocumentId, profile.UserId, now, ct)
            .ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // ✎ B124: рядок у екземплярі ЗАПИТУ — насіння перерахунку (новий або, якщо екземпляр мав ключ, наявний).
        var own = batches.FindIndex(b => b.TableInstanceId == instance.TableInstanceId);
        return (own >= 0 && created[own].Count > 0 ? created[own][0] : ownExisting, closed);
    }

    /// <summary>Рішення служби доступу на створення рядка з цим ключем.</summary>
    /// <remarks>
    /// <para>
    /// ⛔ До цього місця обробник колись не звертався до
    /// <c>IAccessDecisionService</c> ЖОДНОГО разу: залежність була вприснута й
    /// не читана (<c>CS9113</c>). Наслідок вимірювався живим прогоном: рядок
    /// додавався в ЗАКРИТИЙ період. Питається ДО вставки, з уже відомим ключем.
    /// </para>
    /// <para>
    /// ⚠ Питається рішення на РЯДОК, не на комірки: колонок у цей момент ніхто
    /// не назвав, і вимагати дозволу на кожну означало б відмовляти там, де одна
    /// колонка обчислювана. Комірки перевіряє той, хто їх пише, —
    /// <c>PatchCellsHandler</c>.
    /// </para>
    /// <para>
    /// ✎ P3: винесено З-ПІД виняткового блокування аркуша. Рішення — кілька
    /// читань (екземпляр, знімок, документ + проєкт + період + стан аркуша,
    /// правила періоду), і під замком вони тримали правки, подання й інші
    /// створення рядків цього аркуша. Чому це не відкриває TOCTOU: з усього,
    /// що рішення читає, блокування аркуша × періоду серіалізує ЛИШЕ стан
    /// аркуша (його змінює подання, яке теж бере це блокування), — і стан під
    /// замком перевіряється окремо (<c>EnterEditAsync</c> у
    /// <see cref="CreateUnderLockAsync"/>). Стан проєкту й періоду (закриття,
    /// архівація, перевідкриття), гранти й правила доступу до періоду цього
    /// блокування не беруть узагалі, тож і під замком рішення бачило їх лише
    /// як знімок під RCSI — захисту, який тут знято, у них не було. Опис рядка
    /// в шаблоні (<c>RowIsReadOnly</c>) — з незмінної версії шаблону.
    /// </para>
    /// </remarks>
    private async Task<EditDecision> RequireCreateAllowedAsync(
        AccessProfile profile, long tableInstanceId, RowKey key, CancellationToken ct)
    {
        var decisions = await access
            .CanCreateRowsAsync(profile, tableInstanceId, [key.Value], ct)
            .ConfigureAwait(false);

        // ⛔ Немає рішення — ВІДМОВА. «Рішення немає, отже можна» — це той
        // самий дефект, лише переписаний акуратніше.
        var decision = decisions.TryGetValue(key.Value, out var found)
            ? found.Row
            : EditDecision.Deny(EditDenyReason.NoGrant, $"Рішення про доступ на рядок {key.Value} не отримано.");

        if (!decision.IsAllowed)
        {
            if (AnchorPeriodOf(decision) is { } anchor)
            {
                throw AnchorPeriodDenied("err.ECR-ACCS-0403.addRowAnchorPeriod", "додаються", decision.Reason, anchor);
            }

            throw new Errors.AccessDeniedException(
                "ECR-ACCS-0403",
                $"Рядок у цю таблицю додати не можна: {decision.Reason}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                    // ⛔ B-06: без `detail` — він дублював стандартний член
                    // `problem+json` українським реченням (див. `PatchCellsHandler`).
                    ["reason"] = decision.Reason.ToString(),
                });
        }

        return decision;
    }

    /// <summary>
    /// Q-17b: якір року, коли відмову дала відсутність гранта в ньому (рядки таблиці «місяці в колонках» додаються й
    /// видаляються в періоді-якорі; роль без якоря в області отримує NoGrant). Інакше — <c>null</c> (звичайний текст).
    /// </summary>
    internal static int? AnchorPeriodOf(EditDecision decision)
        => decision.Reason == EditDenyReason.NoGrant && decision.AnnualPeriods is { Count: > 0 } annual ? annual[0] : null;

    /// <summary>Той самий 403 <c>ECR-ACCS-0403</c> без нового коду, але з ключем тексту, що називає період-якір.</summary>
    internal static Errors.AccessDeniedException AnchorPeriodDenied(string key, string verb, EditDenyReason reason, int anchor)
    {
        var period = anchor.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return new Errors.AccessDeniedException(
            "ECR-ACCS-0403",
            $"Рядки цієї таблиці {verb} в періоді {period}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = key,
                ["reason"] = reason.ToString(),
                ["anchorPeriod"] = period,
            });
    }

    /// <summary>
    /// Перевірки й вставка рядка під блокуванням аркуша; кличеться лише
    /// всередині транзакції <see cref="HandleAsync"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Блокування ВИНЯТКОВЕ (<c>EnterSubmitAsync</c>), а не спільне, як у
    /// правки комірок: спільне сумісне саме з собою, тож два POST row його
    /// тримали б одночасно, і «порахував — вставив» лишилося б гонкою. Виняткове
    /// серіалізує створення рядків між собою, із правками й поданням ЦЬОГО
    /// аркуша за ЦЕЙ період; сусідні аркуші й періоди не чекають. Стан аркуша
    /// читає <c>EnterEditAsync</c> — той самий власник транзакції вже тримає
    /// виняткове, тож спільне видається одразу й лише читає стан після блокування.
    /// </remarks>
    /// <summary>✎ B75: блокування рядка з ключем <paramref name="key"/> — повторно під уже взятим замком аркуша.</summary>
    private async Task EnsureKeyNotLockedAsync(
        Ports.TableInstanceRef instance, TableDef table, RowKey key, AccessProfile profile, string? sheetCode,
        CancellationToken ct)
    {
        var locked = await RowLocks.RowLockRecheck
            .LockedAsync(sheetGate, rowLocks, profile, instance.DocumentId, instance.PeriodKey, clock.UtcNow, ct)
            .ConfigureAwait(false);
        if (!RowLocks.RowLockRecheck.AnyLocked(locked, instance.SheetCopyId, sheetCode, table.Code, [key.Value]))
        {
            return;
        }

        throw new Errors.AccessDeniedException(
            "ECR-ACCS-0403",
            $"Рядок у цю таблицю додати не можна: {EditDenyReason.RowLocked}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                ["reason"] = nameof(EditDenyReason.RowLocked),
            });
    }

    private async Task<long> CreateUnderLockAsync(
        Ports.TableInstanceRef instance, TableDef table, long tableInstanceId, RowKey key,
        AccessProfile profile, bool assignmentsPresent, string? sheetCode, CancellationToken ct)
    {
        // ⛔ L6-02: структура документа — першою, до блокування аркуша.
        DocumentStructure.EnsureUnchanged(
            await sheetGate.EnterStructureForPeriodAsync(instance.DocumentId, exclusive: false, instance.PeriodKey, ct).ConfigureAwait(false),
            instance.TemplateVersionId,
            instance.DocumentId);

        // ⛔ Y7-03: відмова «зайнято» — про рядок, а не про подання (див. `RowWriteLock`).
        await RowWriteLock
            .EnterAsync(sheetGate, instance.DocumentId, table.SheetDefId, PeriodKeyOf(instance), ct, instance.SheetCopyId)
            .ConfigureAwait(false);
        var status = await sheetGate
            .EnterEditOfAsync(instance.DocumentId, table.SheetDefId, PeriodKeyOf(instance), instance.SheetCopyId, ct)
            .ConfigureAwait(false);

        var stateReason = status switch
        {
            DocumentStatus.Submitted => (EditDenyReason?)EditDenyReason.DocumentSubmitted,
            DocumentStatus.Approved => EditDenyReason.DocumentApproved,
            _ => null,
        };

        if (stateReason is { } denied)
        {
            // ⚠ Той самий код, ключ і форма, що й відмова служби доступу
            // (`RequireCreateAllowedAsync`, до блокування):
            // для людини це та сама відмова, на якому б кроці її не спіймали.
            throw new Errors.AccessDeniedException(
                "ECR-ACCS-0403",
                $"Рядок у цю таблицю додати не можна: {denied}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                    ["reason"] = denied.ToString(),
                });
        }

        // ⚠ LimitLockWaitAsync у створенні рядків немає (давній стан обробника, не змінюється тут):
        // очікування блокувань передач обмежене лише загальним CommandTimeout.
        //
        // ⛔ EA-B (P2-R4): передача зрізу повторно — під блокуванням аркуша. «Заповнено»,
        // «Валідовано», строк чи ексклюзивність чужої передачі, що з'явилися між рішенням і
        // коммітом, відхиляють створення рядка тією ж відмовою, що й служба доступу.
        await EnsureAssignmentsHoldAsync(instance, table, profile, assignmentsPresent, sheetCode, ct)
            .ConfigureAwait(false);

        // ✎ B75: ключ рядка, заблокований між рішенням і цим замком, — та сама відмова RowLocked.
        await EnsureKeyNotLockedAsync(instance, table, key, profile, sheetCode, ct).ConfigureAwait(false);

        var existing = await rowStore.GetRowIdsAsync(tableInstanceId, PeriodKeyOf(instance), ct).ConfigureAwait(false);

        // 4. Стеля кількості рядків — захист від того, щоб таблиця на 5000
        //    рядків не з'явилася випадково і не зруйнувала бюджет читання зрізу.
        if (table.MaxDynamicRows is { } max && existing.Count >= max)
        {
            throw RowLimitReached(table, max);
        }

        // 5. Дубль ключа — під блокуванням: два одночасні POST з тим самим
        //    ключем серіалізуються тут.
        if (existing.ContainsKey(key.Value))
        {
            throw RowKeyExists(key);
        }

        // 6. Порядковий номер — НАЙБІЛЬШИЙ наявний + 1 (D3), а не кількість + 1: після видалення рядка
        //    «живих + 1» повторював би номер уже наявного рядка (і номер видаленого в аудиті). Рахується
        //    під тим самим блокуванням аркуша, що й вставка, тож два одночасні створення номер не задвоюють.
        var ordinal = await rowStore
            .GetMaxOrdinalAsync(tableInstanceId, PeriodKeyOf(instance), ct)
            .ConfigureAwait(false) + 1;

        // 7. Id береться з SEQUENCE ДО вставки — саме це дозволяє вантажити
        //    рядок і його комірки одним проходом SqlBulkCopy.
        var rowId = await rowStore.CreateRowAsync(tableInstanceId, PeriodKeyOf(instance), key,
                                      ordinal, ct).ConfigureAwait(false);

        // ⛔ Журнал рядків — у ЦІЙ транзакції: відкат вставки забирає і запис «додано рядок».
        await WriteRowAuditAsync(
            [new RowChangeRecord(
                clock.UtcNow, instance.DocumentId, instance.PeriodKey, tableInstanceId, instance.TableDefId, rowId,
                key.Value, RowChangeAction.Added, profile.UserId, RowAuditOrigin, CorrelationId: null)],
            ct).ConfigureAwait(false);

        // ⛔ Новий рядок — це зміна документа (`H-23d`). Без цього «додав рядок»
        // не змінювало ані `ModifiedAt`, ані автора: у переліку документ
        // виглядав недоторканим із дня створення.
        //
        // ⚠ Адресат береться з `instance.DocumentId`, а не з параметра
        // `documentId`: перший прийшов зі сховища разом із самим екземпляром
        // таблиці, другий — із запиту, і збігаються вони лише доти, доки
        // клієнт не помилиться.
        await documents
            .TouchAsync(instance.DocumentId, profile.UserId, clock.UtcNow, ct)
            .ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        return rowId;
    }

    /// <summary>Запис журналу рядків; без сховища (прямі конструктори тестів) — нічого.</summary>
    private Task WriteRowAuditAsync(IReadOnlyList<RowChangeRecord> records, CancellationToken ct)
        => rowAudit is null || records.Count == 0 ? Task.CompletedTask : rowAudit.WriteRowChangesAsync(records, ct);

    /// <summary>Відмова «досягнуто межу динамічних рядків» — спільна для звичайного й дзеркального шляху.</summary>
    private static Errors.BusinessRuleException RowLimitReached(TableDef table, int max)
        => new(
            "ECR-ROW-0409",
            $"Досягнуто межу динамічних рядків таблиці {table.Code}: {max}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ROW-0409.rowLimitReached",
                ["tableCode"] = table.Code,
                ["tableName"] = table.NameL10n,
                ["max"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>Відмова «ключ рядка вже існує» — спільна для звичайного й дзеркального шляху.</summary>
    private static Errors.BusinessRuleException RowKeyExists(RowKey key)
        => new(
            "ECR-ROW-0409", $"Рядок із ключем {key.Value} у цій таблиці вже існує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ROW-0409.rowKeyExists",
                ["rowKey"] = key.Value,
            });

    private async Task EnsureAssignmentsHoldAsync(
        Ports.TableInstanceRef instance, TableDef table, AccessProfile profile, bool assignmentsPresent,
        string? sheetCode, CancellationToken ct)
    {
        if (!assignmentsPresent || profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return;
        }

        if (assignments is null)
        {
            throw new InvalidOperationException(
                "Передачі зрізу діють, але сховища для повторної перевірки під блокуванням немає.");
        }

        var gate = await assignments
            .ReadFactsForGateAsync(instance.DocumentId, profile.UserId, ct)
            .ConfigureAwait(false);

        // Рівень рядка: без колонки й місяця, без підйому (D5) — лише заборони передачі.
        var facts = EditAssignmentGuard.Evaluate(
            profile.UserId,
            gate.OwnerUserId,
            isIntegrationWriter: false,
            gate.Facts,
            new EditSliceFacts(
                sheetCode, table.Code, PeriodKeyOf(instance), ColumnIsMonth: false, ColumnMonthNumber: null,
                IsRowLevel: true),
            clock.UtcNow, instance.ProjectId is { } projectId && profile.PassesExclusiveAt(
                new((projectId, instance.DocumentId, gate.OwnerUserId), table.SheetDefId, table.Id, ColumnDefId: 0), sheetCode, PeriodKeyOf(instance)));

        if (facts.Lock == EditDenyReason.None)
        {
            return;
        }

        throw new Errors.AccessDeniedException(
            "ECR-ACCS-0403",
            $"Рядок у цю таблицю додати не можна: {facts.Lock}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.addRowDenied",
                ["reason"] = facts.Lock.ToString(),
            });
    }

    // Період екземпляра таблиці зберігається разом із ним; на Етапі 1 його
    // несе адреса рядків, тому беремо його з першого відомого джерела.
    private static Domain.ValueObjects.PeriodKey PeriodKeyOf(Ports.TableInstanceRef instance)
        => new(instance.PeriodKey);
}

/// <summary>Результат створення рядка.</summary>
/// <param name="RowKey">Ключ нового рядка.</param>
/// <param name="RecalculationJobId">Задача формул нового рядка (SHEETNAME); <c>null</c> — задачі немає.</param>
/// <param name="LeftOut">F13: the approved months that do not take the row; <c>null</c> - every month takes it.</param>
public sealed record CreateRowResult(RowKey RowKey, string? RecalculationJobId, Dto.RowsLeftOutDto? LeftOut = null);
