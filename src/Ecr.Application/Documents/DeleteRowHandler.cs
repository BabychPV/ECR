using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Результат видалення рядка (D3).</summary>
/// <param name="RecalculationJobId">
/// Задача каскадного перерахунку, поставлена видаленням; <c>null</c> — таблиця без колонок
/// (перераховувати нічого).
/// </param>
public sealed record DeleteRowResult(string? RecalculationJobId);

/// <summary>М'яко видаляє динамічний рядок таблиці документа (D3-A).</summary>
/// <remarks>
/// <para>
/// ⛔ Правила (рішення D3-A, 2026-10-12): лише рядки без <c>RowDefId</c> (додані користувачем); лише поки
/// аркуш у <c>Draft</c>/<c>Rejected</c> (рівно та сама перевірка стану, що й у <see cref="CreateRowHandler"/>);
/// право — те саме, що на створення рядка (<c>CanCreateRowsAsync</c>); причина не потрібна.
/// </para>
/// <para>
/// ⚠ Видалення м'яке (<c>TableRow.SoftDelete</c>, ФВ-7.6): комірки й ключ лишаються, а всі читачі вже фільтрують
/// <c>!IsDeleted</c>. Ключ видаленого рядка ЗАЙНЯТИЙ (<c>UQ_TableRow_Key</c> не знає <c>IsDeleted</c>) —
/// повторне створення з тим самим ключем відмовляє <c>ECR-ROW-0409</c>, а не падає на індексі.
/// </para>
/// <para>
/// ⚠ Слід — <c>aud.StructureChange</c> зі складом комірок ДО видалення, у ТІЙ САМІЙ транзакції (за прецедентом
/// <c>SourceEventSyncJob.JournalAndDeleteAsync</c>): відкат видалення забирає й запис.
/// </para>
/// <para>
/// ⛔ Перерахунок: видалення міняє агрегати (<c>SUM</c> по колонці, <c>Rollup</c>), тому ставиться та сама
/// <c>IFormulaRecalculationJob</c>, що й після PATCH; насіння — усі колонки таблиці видаленого рядка. Сам рядок
/// у прогін не потрапляє (живі рядки читаються з <c>!IsDeleted</c>), тому його результатів не пишуть.
/// </para>
/// </remarks>
public sealed class DeleteRowHandler(
    IRowStore rowStore,
    IDocumentStore documents,
    IMetadataCache metadata,
    IAccessDecisionService access,
    ICellStore cells,
    IAuditWriter audit,
    IBackgroundJobScheduler jobs,
    IUnitOfWork uow,
    IClock clock,
    ISheetEditGate sheetGate,

    // ⛔ EA-B / P1-4: повторна перевірка передачі зрізу під блокуванням аркуша (як у `CreateRowHandler`).
    // Контейнер передає завжди; `null` — лише тестові фабрики, і тоді документ із передачами
    // відхиляється (fail-closed).
    IEditAssignmentStore? assignments = null,

    // ✎ Q-17: дзеркальне видалення рядків таблиць «місяці в колонках» (`Collection:MonthColumnRouting`) і перевірка
    // «Closed» місяця. `null` або вимкнений прапор — поведінка до Q-17.
    IMonthColumnRouter? monthRouter = null,
    IPeriodStore? periods = null,

    // ✎ Журнал рядків (`aud.RowChange`): «видалено рядок» у журналі аркуша — тією самою транзакцією, що й видалення
    // (поруч зі складом у `aud.StructureChange`, який журнал аркуша не читає). `null` — лише прямі конструктори тестів.
    IRowChangeAudit? rowAudit = null,

    // ✎ B75: блокування рядків — повторно під замком аркуша. `null` — прямі конструктори тестів.
    IRowLockStore? rowLocks = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null)
{
    /// <summary>Тип сутності запису аудиту (<c>aud.StructureChange.EntityType</c>).</summary>
    public const string AuditEntityType = "doc.TableRow";

    /// <summary>Операція запису аудиту.</summary>
    public const string AuditOperation = "RowDeleted";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Deletes row <paramref name="rowKey"/> of the table instance; <paramref name="shownVersionId"/> - template version the page shows
    /// (<c>null</c> - not compared, F381).
    /// </summary>
    /// <exception cref="Errors.NotFoundException">
    /// Рядка немає АБО його вже видалено (однакова відповідь), документ чи таблиця недоступні.
    /// </exception>
    /// <exception cref="Errors.BusinessRuleException">
    /// Рядок із шаблону або від джерела подій: <c>ECR-ROW-0409</c>.
    /// </exception>
    public async Task<DeleteRowResult> HandleAsync(
        long documentId, long tableInstanceId, string rowKey, AccessProfile profile, CancellationToken ct,
        int? shownVersionId = null)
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

        // ⛔ Належність екземпляра документові з МАРШРУТУ — як у `CreateRowHandler`.
        // ⛔ P3 (оракул існування): «екземпляр чужого документа» і «документ недоступний» — ОДНА відповідь
        // (404 `err.ECR-DOC-0404.document`), інакше за відмінністю тексту можна вгадувати чужі `TableInstanceId`.
        var read = instance.DocumentId == documentId
            ? await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false)
            : EditDecision.Deny(EditDenyReason.NoGrant);
        if (!read.IsAllowed)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // ⛔ PT-8: видимий документ без права Document.View — 403, як на читанні зрізу.
        // Системний записувач збору (`IsIntegrationWriter`) прав ролей не має — для нього як доти.
        if (!profile.IsIntegrationWriter)
        {
            await DocumentVisibility.RequirePermissionAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);
        }

        // ⛔ D-6: схована таблиця для читача НЕ ІСНУЄ — 404 ДО відмови про рядок.
        try
        {
            await DocumentVisibility
                .RequireTableVisibleAsync(
                    access, profile, documentId, instance.TableInstanceId, instance.TableDefId, instance.PeriodKey, ct)
                .ConfigureAwait(false);
        }
        catch (Errors.NotFoundException)
        {
            // S-4: схована таблиця — те саме тіло, що й «документа немає».
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        DocumentStructure.EnsureShown(shownVersionId, instance.TemplateVersionId, documentId);
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets
            .SelectMany(sh => sh.Tables)
            .FirstOrDefault(t => t.Id == instance.TableDefId)
            ?? throw new Errors.NotFoundException(
                "ECR-TMPL-0404", $"Table {instance.TableDefId} is not in the structure of version {instance.TemplateVersionId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.table",
                    ["tableDefId"] = instance.TableDefId.ToString(CultureInfo.InvariantCulture),
                    ["versionId"] = instance.TemplateVersionId.ToString(CultureInfo.InvariantCulture),
                });

        // Ключ, який не може бути ключем рядка, — це «такого рядка немає» (404), а не 400: форма ключа
        // не розрізняє «видалено» від «ніколи не було».
        if (!RowKey.TryCreate(rowKey, out var key))
        {
            throw RowNotFound();
        }

        // Права на РЯДОК — ДО транзакції й блокування аркуша (P3, як у створенні); права на значення
        // колонок рядка — під блокуванням, коли відомий склад (P1-2).
        var (rowDecision, readers) = await RequireDeleteAllowedAsync(profile, tableInstanceId, key, ct).ConfigureAwait(false);
        var sheetCode = snapshot.Sheets.FirstOrDefault(s => s.Id == table.SheetDefId)?.Code;

        string? jobId = null;
        var recalculation = new ChangeRecalculation(jobs, outbox);

        // ✎ Q-17: склад рядків спільний на рік — видаляється в усіх наявних екземплярах таблиці за рік.
        // ⛔ Not for a sheet copy, as in «Add row»: its rows and all their columns are in its own month, so that month decides,
        // and the rows of the year with the same key are the original's.
        var annual = rowDecision.AnnualPeriods;
        var mirror = monthRouter is { Enabled: true }
                     && instance.SheetCopyId is null
                     && monthRouter.AppliesToTable(table)
                     && annual is { Count: > 0 }
                     && await monthRouter.GetDocumentAsync(instance.DocumentId, ct).ConfigureAwait(false) is not null
            ? annual
            : null;

        await uow.WriteDocumentAsync(access, profile, documentId,
            async innerCt =>
            {
                var seeds = await DeleteUnderLockAsync(
                        instance, table, key, profile, rowDecision, readers, sheetCode, mirror,
                        rowsOfEachMonth: snapshot.YearLayout && !AnnualPeriodRule.IsKeptOnce(table.LayoutKind), innerCt)
                    .ConfigureAwait(false);

                // ⛔ MI-02 (в): черга в базі — постановка ВСЕРЕДИНІ транзакції останнім оператором; Quartz — після коміту.
                await recalculation
                    .BeforeCommitAsync(
                        seeds.Count > 0 ? [new CalculationTarget(instance.DocumentId, new PeriodKey(instance.PeriodKey))] : [],
                        async token => jobId = await EnqueueRecalculationAsync(instance, seeds, profile.UserId, token).ConfigureAwait(false),
                        innerCt)
                    .ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);

        return new DeleteRowResult(jobId);
    }

    /// <summary>Рішення служби доступу — те саме питання, що й на створення рядка.</summary>
    /// <returns>The decision, and for each column that formulas of other sheets read — those sheets.</returns>
    private async Task<(EditDecision Row, Dictionary<int, IReadOnlyList<DependentReaderSheet>> Readers)> RequireDeleteAllowedAsync(
        AccessProfile profile, long tableInstanceId, RowKey key, CancellationToken ct)
    {
        var decisions = await access
            .CanCreateRowsAsync(profile, tableInstanceId, [key.Value], ct)
            .ConfigureAwait(false);

        // ⛔ Немає рішення — ВІДМОВА.
        var decision = decisions.TryGetValue(key.Value, out var found)
            ? found.Row
            : EditDecision.Deny(EditDenyReason.NoGrant, "Рішення про доступ на видалення рядка не отримано.");

        if (!decision.IsAllowed)
        {
            if (CreateRowHandler.AnchorPeriodOf(decision) is { } anchor)
            {
                throw CreateRowHandler.AnchorPeriodDenied("err.ECR-ACCS-0403.deleteRowAnchorPeriod", "видаляються", decision.Reason, anchor);
            }

            throw DeleteDenied(decision.Reason);
        }

        return (
            decision,
            found!.Columns
                .Where(c => c.Value.DependentReaderSheets is { Count: > 0 })
                .ToDictionary(c => c.Key, c => c.Value.DependentReaderSheets!));
    }

    private static Errors.AccessDeniedException DeleteDenied(EditDenyReason reason)
        => new(
            "ECR-ACCS-0403",
            $"Рядок із цієї таблиці видалити не можна: {reason}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.deleteRowDenied",
                ["reason"] = reason.ToString(),
            });

    // ⚠ Без ключа рядка й коду таблиці в тексті та деталях (сторож `DenyLeakGuardTests`, T1-01): відмова
    // «немає / уже видалено» мусить бути БАЙТ-в-байт однаковою, а клієнт і так знає, який рядок просив.
    /// <summary>
    /// Відмова через ЗНАЧЕННЯ комірок рядка (колонковий грант, правила періоду). ⚠ Без `{reason}` у тексті й без
    /// назви колонки: reason фіксований (`BusinessRule`) — різні причини розрізняли б приховану колонку.
    /// </summary>
    private static Errors.AccessDeniedException DeleteCellsDenied(bool window)
        => new(
            "ECR-ACCS-0403",
            window
                ? "Рядок видалити не можна: значення в ньому поза вікном доступу до періоду."
                : "Рядок видалити не можна: у ньому є значення, які ви не можете стерти.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = window
                    ? "err.ECR-ACCS-0403.deleteRowOutOfWindow"
                    : "err.ECR-ACCS-0403.deleteRowValuesDenied",
                ["reason"] = nameof(EditDenyReason.BusinessRule),
            });

    private static Errors.NotFoundException RowNotFound()
        => new(
            "ECR-ROW-0404",
            "Рядок у цій таблиці не знайдено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ROW-0404.rowNotFound",
            });

    private static Errors.BusinessRuleException NotDeletable(string messageKey)
        => new(
            "ECR-ROW-0409",
            "Цей рядок видалити не можна.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = messageKey,
            });

    /// <summary>
    /// Shared columns that approved months show, each with those sheets and months: every column with the months of the row's own sheet, and a
    /// column a formula of another sheet reads with the months of that sheet. An approval older than the row doesn't count.
    /// </summary>
    private static Dictionary<int, HashSet<(string Sheet, int Period)>> SharedColumnsOfApprovedMonths(
        List<ColumnDef> columns, Dictionary<int, DocumentStatus> statuses, IReadOnlyList<int>? periodsOfYear, int sheetDefId, string sheetCode,
        EditDecision rowDecision, Dictionary<int, IReadOnlyList<DependentReaderSheet>> readers,
        Dictionary<(int SheetDefId, long? CopyId, int Period), DocumentStatus> readerStatuses)
    {
        if (periodsOfYear is null)
        {
            return [];
        }

        bool Counts(int sheet, int period) => rowDecision.ApprovedBeforeRow?.Contains((sheet, period)) != true;
        var own = periodsOfYear.Where(p => DependentMonthsRule.Blocks(statuses[p]) && Counts(sheetDefId, p))
            .Select(p => (Sheet: sheetCode, Period: p)).ToList();
        var approved = readerStatuses
            .Where(s => DependentMonthsRule.Blocks(s.Value) && Counts(s.Key.SheetDefId, s.Key.Period))
            .ToLookup(s => s.Key.SheetDefId, s => s.Key.Period);
        return columns
            .Where(c => !c.IsMonthColumn)
            .Select(c => (c.Id, Months: own.Concat((readers.GetValueOrDefault(c.Id) ?? [])
                .SelectMany(r => approved[r.SheetDefId].Select(p => (Sheet: r.SheetCode, Period: p)))).ToHashSet()))
            .Where(c => c.Months.Count > 0)
            .ToDictionary(c => c.Id, c => c.Months);
    }

    /// <summary>
    /// fx-shared-value-edit-in-approved-month: a shared (non-month) value of the row belongs to every month of the year, so one
    /// approved month refuses to erase it with the row, as it refuses to edit it. The statuses are read under the sheet locks.
    /// </summary>
    /// <remarks>
    /// ⚠ No read when no month is approved. The answer names the approved months that show a value of the row, each with its sheet (a
    /// month approved on another sheet has nothing to return on this one), as the refusal of an edit does; never the column.
    /// </remarks>
    private async Task EnsureNoSharedValueOfApprovedMonthAsync(
        Dictionary<int, HashSet<(string Sheet, int Period)>> shared, List<TableInstanceRef> instances, RowKey key,
        AccessProfile profile, CancellationToken ct)
    {
        if (shared.Count == 0)
        {
            return;
        }

        var addresses = new List<CellAddress>();
        foreach (var instance in instances)
        {
            var period = new PeriodKey(instance.PeriodKey);
            if (await rowStore.FindLiveRowAsync(instance.TableInstanceId, period, key.Value, ct).ConfigureAwait(false) is { } row)
            {
                addresses.AddRange(shared.Keys.Select(c => new CellAddress(period, row.Id, c)));
            }
        }

        if (addresses.Count == 0)
        {
            return;
        }

        var months = (await cells.ReadCellsAsync(addresses, ct).ConfigureAwait(false))
            .Where(v => v.Value is { IsEmpty: false, IsCalculated: false })
            .SelectMany(v => shared[v.Key.ColumnDefId])
            .Distinct()
            .ToList();
        if (months.Count > 0)
        {
            // ⛔ A formula of another sheet may show the value, and the person need not see that sheet: neither its name nor its code
            // is given then, only whom to ask.
            var scope = await access.ReadScopeAsync(profile, instances[0].DocumentId, ct).ConfigureAwait(false);
            var visible = months.Where(m => scope.InPeriod(new PeriodKey(m.Period)).CanReadSheetCode(m.Sheet)).ToList();
            var sheetNames = (await metadata.GetAsync(instances[0].TemplateVersionId, ct).ConfigureAwait(false)).Sheets
                .DistinctBy(s => s.Code).ToDictionary(s => s.Code, s => s.NameL10n, StringComparer.Ordinal);
            var kind = periods is null || visible.Count == 0
                ? null
                : await periods.FindPeriodKindAsync(instances[0].DocumentId, ct).ConfigureAwait(false);
            throw new Errors.BusinessRuleException(
                "ECR-ROW-0409",
                "The row cannot be deleted: approved months show its shared values.",
                visible.Count == 0
                    ? new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ROW-0409.sharedValueOfApprovedMonthsHidden" }
                    : new Dictionary<string, object?>
                    {
                        // ✎ fx-delete-row-hidden-and-visible: months of a hidden sheet are said in the same refusal, or returning
                        // the named ones earns a second one.
                        ["messageKey"] = visible.Count == months.Count
                            ? "err.ECR-ROW-0409.sharedValueOfApprovedMonths"
                            : "err.ECR-ROW-0409.sharedValueOfApprovedMonthsAndHidden",
                        ["months"] = DependentMonthsRule.Describe(visible, kind),
                        ["sheetMonths"] = DependentMonthsRule.Describe(visible, sheetNames, kind),
                    });
        }
    }

    /// <summary>Перевірки й видалення під блокуванням аркуша; кличеться лише всередині транзакції.</summary>
    /// <returns>Насіння каскаду перерахунку (порожнє — перераховувати нічого).</returns>
    private async Task<IReadOnlyList<RecalculationSeed>> DeleteUnderLockAsync(
        TableInstanceRef instance, TableDef table, RowKey key, AccessProfile profile, EditDecision rowDecision,
        Dictionary<int, IReadOnlyList<DependentReaderSheet>> readers, string? sheetCode, IReadOnlyList<int>? mirrorPeriods,
        bool rowsOfEachMonth, CancellationToken ct)
    {
        var assignmentsPresent = rowDecision.AssignmentsPresent;

        // ⛔ P3: очікування блокувань обмежене (409 ECR-DOC-4091 замість висіння до CommandTimeout) — до всіх блокувань.
        await cells.LimitLockWaitAsync(ct).ConfigureAwait(false);

        // ⛔ L6-02: структура документа — першою, до блокування аркуша (як у створенні).
        DocumentStructure.EnsureUnchanged(
            await sheetGate.EnterStructureForPeriodAsync(instance.DocumentId, exclusive: false, instance.PeriodKey, ct).ConfigureAwait(false),
            instance.TemplateVersionId,
            instance.DocumentId);

        var periodKey = new PeriodKey(instance.PeriodKey);

        // ✎ Q-17: у дзеркальному режимі — екземпляри таблиці за рік і замки ВСІХ задіяних періодів, виняткові, за
        // зростанням ключа (див. `CreateRowHandler.CreateMirroredUnderLockAsync`); стан — за річним агрегатом.
        var mirrorInstances = new List<TableInstanceRef>();
        var statuses = new Dictionary<int, DocumentStatus>();
        var readerStatuses = new Dictionary<(int SheetDefId, long? CopyId, int Period), DocumentStatus>();
        DocumentStatus status;
        if (mirrorPeriods is null)
        {
            await RowWriteLock
                .EnterAsync(sheetGate, instance.DocumentId, table.SheetDefId, periodKey, ct, instance.SheetCopyId)
                .ConfigureAwait(false);
            status = await sheetGate
                .EnterEditOfAsync(instance.DocumentId, table.SheetDefId, periodKey, instance.SheetCopyId, ct)
                .ConfigureAwait(false);
        }
        else
        {
            mirrorInstances.AddRange(await rowStore
                .GetTableInstancesOfTableInYearAsync(instance.DocumentId, instance.TableDefId, periodKey.Year, ct)
                .ConfigureAwait(false));

            var toLock = new SortedSet<int>(mirrorPeriods);
            toLock.UnionWith(mirrorInstances.Select(i => i.PeriodKey));
            toLock.Add(instance.PeriodKey);

            // The sheets that read a shared value of the row are locked with the own ones, in the common order of all writers.
            readerStatuses = await DependentReaderLocks
                .EnterAsync(
                    sheetGate, instance.DocumentId,
                    DependentReaderLocks.Plan(
                        table.SheetDefId, instance.SheetCopyId, toLock, readers.Values.SelectMany(r => r), mirrorPeriods),
                    async period =>
                    {
                        var lockKey = new PeriodKey(period);
                        await RowWriteLock.EnterAsync(sheetGate, instance.DocumentId, table.SheetDefId, lockKey, ct, instance.SheetCopyId).ConfigureAwait(false);
                        statuses[period] = await sheetGate
                            .EnterEditOfAsync(instance.DocumentId, table.SheetDefId, lockKey, instance.SheetCopyId, ct)
                            .ConfigureAwait(false);
                    },
                    ct)
                .ConfigureAwait(false);

            status = AnnualPeriodRule.AggregateStatus(mirrorPeriods.Select(p => statuses[p]));
        }

        var stateReason = status switch
        {
            DocumentStatus.Submitted => (EditDenyReason?)EditDenyReason.DocumentSubmitted,
            DocumentStatus.Approved => EditDenyReason.DocumentApproved,
            _ => null,
        };

        if (stateReason is { } denied)
        {
            throw DeleteDenied(denied);
        }

        // ⛔ P1-4 (EA-B): передача зрізу повторно — під блокуванням аркуша: «Заповнено»/«Валідовано»/строк/
        // ексклюзивність, що з'явилися між рішенням і комітом, відхиляють видалення (рядковий рівень, без колонки).
        await EnsureAssignmentsHoldAsync(instance, table, profile, assignmentsPresent, sheetCode, ct)
            .ConfigureAwait(false);

        // ✎ B75: рядок, заблокований між рішенням і цим замком, — та сама відмова RowLocked.
        var lockedRows = await RowLocks.RowLockRecheck
            .LockedAsync(sheetGate, rowLocks, profile, instance.DocumentId, instance.PeriodKey, clock.UtcNow, ct)
            .ConfigureAwait(false);
        if (RowLocks.RowLockRecheck.AnyLocked(lockedRows, instance.SheetCopyId, sheetCode, table.Code, [key.Value]))
        {
            throw DeleteDenied(EditDenyReason.RowLocked);
        }

        // Живий рядок: «немає» і «уже видалено» — одна відповідь (нерозкриття).
        var row = await rowStore
            .FindLiveRowAsync(instance.TableInstanceId, periodKey, key.Value, ct)
            .ConfigureAwait(false)
            ?? throw RowNotFound();

        // Рядки шаблону (і Fixed-таблиці цілком) видаляти не можна: на них посилаються формули з діапазонами.
        if (row.RowDefId is not null || !table.AllowsDynamicRows)
        {
            throw NotDeletable("err.ECR-ROW-0409.templateRowNotDeletable");
        }

        // ⛔ P1-3: рядок від події джерела або з останнім значенням від інтеграції/імпорту/збору видаляти
        // «рукою» не можна (за замовчуванням): людина стерла б машинні дані, які «відродить» наступний прогін
        // (а ключ видаленого рядка зайнятий). Відмова та сама, що й для `SourceEventLink`.
        if (row.IsSourceManaged
            || await rowStore.HasMachineOriginAsync(instance.DocumentId, periodKey, row.Id, ct).ConfigureAwait(false))
        {
            throw NotDeletable("err.ECR-ROW-0409.sourceRowNotDeletable");
        }

        var columns = table.Columns.Where(c => !c.IsDeleted).ToList();

        // ⛔ Q-17: рядок не видаляється, якщо в якомусь екземплярі він має непорожню ВВЕДЕНУ комірку місячного
        // стовпця, чий місяць Submitted/Approved/Closed (409 ECR-ROW-0409, окремий ключ тексту `monthDataLocked`).
        foreach (var other in mirrorInstances)
        {
            var otherPeriod = new PeriodKey(other.PeriodKey);
            var monthColumns = columns.Where(c => c.IsMonthColumn && c.MonthNumber == otherPeriod.Sequence).ToList();
            if (monthColumns.Count == 0)
            {
                continue;
            }

            var closed = periods is not null
                         && await periods.FindPeriodStateAsync(instance.DocumentId, other.PeriodKey, ct).ConfigureAwait(false)
                             == PeriodState.Closed;
            if (!closed && statuses[other.PeriodKey] is not (DocumentStatus.Submitted or DocumentStatus.Approved))
            {
                continue;
            }

            var mirrorRowId = other.TableInstanceId == instance.TableInstanceId
                ? row.Id
                : (await rowStore.FindLiveRowAsync(other.TableInstanceId, otherPeriod, key.Value, ct).ConfigureAwait(false))?.Id;
            if (mirrorRowId is not { } rowId)
            {
                continue;
            }

            var monthValues = await cells
                .ReadCellsAsync([.. monthColumns.Select(c => new CellAddress(otherPeriod, rowId, c.Id))], ct)
                .ConfigureAwait(false);
            if (monthValues.Values.Any(v => v is { IsEmpty: false, IsCalculated: false })

                // ✎ AC-45: ЗАКРИТИЙ місяць адміністратора всього не зупиняє (зі слідом); поданий/затверджений — як для всіх.
                && (statuses[other.PeriodKey] is DocumentStatus.Submitted or DocumentStatus.Approved
                    || !profile.Bypasses(
                        AdminBypassKind.ClosedPeriod,
                        await access.DocumentProjectIdAsync(instance.DocumentId, ct).ConfigureAwait(false) ?? 0,
                        table.SheetDefId,
                        otherPeriod)))
            {
                throw NotDeletable("err.ECR-ROW-0409.monthDataLocked");
            }
        }

        await EnsureNoSharedValueOfApprovedMonthAsync(
                SharedColumnsOfApprovedMonths(columns, statuses, mirrorPeriods, table.SheetDefId, sheetCode ?? string.Empty, rowDecision, readers, readerStatuses),
                mirrorInstances, key, profile, ct)
            .ConfigureAwait(false);

        var addresses = columns.ConvertAll(c => new CellAddress(periodKey, row.Id, c.Id));
        var values = addresses.Count == 0
            ? new Dictionary<CellAddress, CellValueData>()
            : (await cells.ReadCellsAsync(addresses, ct).ConfigureAwait(false)).ToDictionary(p => p.Key, p => p.Value);

        // ⛔ P1-2 (безпека): право на РЯДОК (`CanCreateRowsAsync` ≈ `CanEdit` із колонкою 0) не бачить грантів
        // на колонки й правил доступу до періоду. Видалення стирає значення КОЖНОЇ непорожньої комірки, тож для
        // кожної питаємо рішення «стерти» (`CanClearCellsAsync`): те саме, що для правки, але БЕЗ ознак колонки
        // «обчислювана»/«лише для читання» (S-2: вони йдуть раніше за грант і ховали б явний Deny).
        // Будь-яка заборона — а також дозвіл «за підтвердженням» і «з позначкою» (S-3) — блокує видалення.
        // ⚠ Видалення СТРОГІШЕ за PATCH: PatchCellsHandler пропускає `Warn` («з позначкою») без підтвердження,
        // а AllowWithConfirmation пише лише з підтвердженням оператора; у DELETE каналу підтвердження немає,
        // тож обидва випадки — відмова. Це прийнятно: стерти значення поза вікном — гірше, ніж виправити його.
        // ⚠ S-4 (нерозкриття): reason ОДИН для всіх заборонених КОМІРОК (`BusinessRule`) і без назви колонки:
        // різні причини розрізняли б «у прихованій колонці є значення» і «у відкритій».
        // ⚠ Рядок лише з порожніми комірками цієї перевірки не проходить (нічого стирати) — вікно періоду для
        // нього перевіряє лише право на рядок (`CanEdit` із ColumnDefId = 0): прийнято свідомо (02-contracts).
        var filled = addresses.Where(a => values.TryGetValue(a, out var v) && v is { IsEmpty: false }).ToList();
        if (filled.Count > 0)
        {
            var decisions = await access
                .CanClearCellsAsync(profile, instance.TableInstanceId, periodKey, filled, ct)
                .ConfigureAwait(false);

            foreach (var address in filled)
            {
                if (!decisions.TryGetValue(address, out var decision))
                {
                    throw DeleteCellsDenied(window: false);
                }

                // Поза вікном доступу: заборона, або «дозволено за підтвердженням»/«з позначкою».
                if (decision.RequiresConfirmation
                    || decision.OutOfWindowMark
                    || decision.Reason is EditDenyReason.OutOfAccessWindow or EditDenyReason.OutsidePermitWindow)
                {
                    throw DeleteCellsDenied(window: true);
                }

                if (!decision.IsAllowed)
                {
                    throw DeleteCellsDenied(window: false);
                }
            }
        }
        // ⛔ Склад ДО видалення — у тій самій транзакції, що й видалення. P2-1: ЛИШЕ склад (колонка, чи
        // обчислена), БЕЗ значень: `GetStructureChangesHandler` читає за `Security.ViewAudit` без звуження
        // за колонками, а значення лишаються в `aud.CellChange` під фільтром видимості (S6).
        var now = clock.UtcNow;
        var oldJson = JsonSerializer.Serialize(
            new
            {
                rowKey = key.Value,
                rowId = row.Id,
                row.Ordinal,
                documentId = instance.DocumentId,
                tableInstanceId = instance.TableInstanceId,
                tableCode = table.Code,
                periodKey = instance.PeriodKey,
                cells = columns
                    .Select(c => (Column: c, Value: values.GetValueOrDefault(new CellAddress(periodKey, row.Id, c.Id))))
                    .Where(x => x.Value is not null)
                    .Select(x => new
                    {
                        column = x.Column.Code,
                        columnDefId = x.Column.Id,
                        isEmpty = x.Value!.IsEmpty,
                        calculated = x.Value.IsCalculated,
                    })
                    .ToList(),
            },
            JsonOptions);
        await audit.WriteStructureChangeAsync(
            new StructureChangeRecord(
                now, instance.TemplateVersionId, AuditEntityType,
                // `EntityId` — int, а `TableRow.Id` — long: повний Id лишається в `OldJson.rowId`.
                (int)Math.Min(row.Id, int.MaxValue),
                ChangeClass.Guarded, AuditOperation,
                oldJson, NewJson: null, ChangeReason: null,
                ChangedByUserId: profile.UserId, CorrelationId: null),
            ct).ConfigureAwait(false);

        var deleted = await rowStore.SoftDeleteRowAsync(row.Id, periodKey, ct).ConfigureAwait(false);
        if (!deleted)
        {
            // Гонитва, якої блокування аркуша не пускає; усе одно — чесна відповідь про живий рядок.
            throw RowNotFound();
        }

        var journal = new List<RowChangeRecord>
        {
            RowDeletedRecord(now, instance.DocumentId, instance.PeriodKey, instance.TableInstanceId, instance.TableDefId, row.Id, key.Value, profile.UserId),
        };

        // ✎ Q-17: дзеркала в решті екземплярів — м'яко видаляються тією ж транзакцією.
        // ✎ Огляд M6: і насіння перерахунку — для КОЖНОГО періоду, де рядок зник (агрегати й формули тих місяців, автоперерахунок
        // методологій після правки), а не лише для періоду запиту.
        var mirrorSeeds = new List<RecalculationSeed>();
        foreach (var other in mirrorInstances.Where(i => i.TableInstanceId != instance.TableInstanceId))
        {
            var mirrorRow = await rowStore
                .FindLiveRowAsync(other.TableInstanceId, new PeriodKey(other.PeriodKey), key.Value, ct)
                .ConfigureAwait(false);
            if (mirrorRow is not null
                && await rowStore.SoftDeleteRowAsync(mirrorRow.Id, new PeriodKey(other.PeriodKey), ct).ConfigureAwait(false))
            {
                mirrorSeeds.AddRange(columns.Select(c => new RecalculationSeed(mirrorRow.Id, c.Id)
                {
                    PeriodKey = other.PeriodKey,
                    TableInstanceId = other.TableInstanceId,
                }));
                journal.Add(RowDeletedRecord(
                    now, instance.DocumentId, other.PeriodKey, other.TableInstanceId, instance.TableDefId, mirrorRow.Id, key.Value, profile.UserId));
            }
        }

        // ⛔ Журнал рядків — у ЦІЙ транзакції: відкат видалення забирає і запис «видалено рядок».
        if (rowAudit is not null)
        {
            await rowAudit.WriteRowChangesAsync(journal, ct).ConfigureAwait(false);
        }

        // ✎ B75 (F13): незняті блокування видаленого рядка (власні, майбутні, прострочені) знімаються тією ж транзакцією —
        // рядка вже немає, і перелік блокувань не мусить показувати його. Журнал — `RowLock/RowDeleted`.
        if (rowLocks is not null && sheetCode is not null)
        {
            var stale = await rowLocks
                .FindUnreleasedForRowAsync(
                    instance.DocumentId, instance.PeriodKey,
                    new RowLockKey(instance.SheetCopyId, sheetCode, table.Code, key.Value), ct)
                .ConfigureAwait(false);
            foreach (var item in stale)
            {
                item.Release(profile.UserId, now);
                await audit.WriteStructureChangeAsync(
                    RowLocks.RowLockAudit.Record(
                        item, instance.TemplateVersionId, businessKey: null, "RowDeleted", now, profile.UserId,
                        correlationId: null),
                    ct).ConfigureAwait(false);
            }
        }

        // ⛔ Видалення рядка — зміна документа (`H-23d`), як і додавання.
        await documents.TouchAsync(instance.DocumentId, profile.UserId, now, ct).ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);

        // As for a new row (CreateRowHandler): an empty one of a table that has rows of its own in each month concerns no other month, and changes no number of a
        // formula. The journal has it, so its own month is out of date.
        if (rowsOfEachMonth && filled.Count == 0 && Recalculation.ColumnDefaultValues.SeedColumns(table).Count == 0)
        {
            return [];
        }

        return [.. columns.Select(c => new RecalculationSeed(row.Id, c.Id)), .. mirrorSeeds];
    }

    /// <summary>Запис «рядок видалено» для журналу рядків; походження — правка людини.</summary>
    private static RowChangeRecord RowDeletedRecord(
        DateTime now, long documentId, int periodKey, long tableInstanceId, int tableDefId, long rowId, string rowKey, int userId)
        => new(
            now, documentId, periodKey, tableInstanceId, tableDefId, rowId, rowKey, RowChangeAction.Deleted, userId,
            CellChangeOrigins.UserEdit, CorrelationId: null);

    /// <summary>Передача зрізу під блокуванням аркуша (дзеркало `CreateRowHandler.EnsureAssignmentsHoldAsync`).</summary>
    private async Task EnsureAssignmentsHoldAsync(
        TableInstanceRef instance, TableDef table, AccessProfile profile, bool assignmentsPresent,
        string? sheetCode, CancellationToken ct)
    {
        if (profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return;
        }

        // ⛔ S-5: прапорець «передачі є» з рішення обчислено ДО блокування, тож під замком передачі читаються
        // ЗАВЖДИ, коли є сховище (видалення рідкісне — один дешевий запит), а не за застарілим прапорцем.
        if (assignments is null)
        {
            if (!assignmentsPresent)
            {
                return;
            }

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
                sheetCode, table.Code, new PeriodKey(instance.PeriodKey), ColumnIsMonth: false,
                ColumnMonthNumber: null, IsRowLevel: true),
            clock.UtcNow, instance.ProjectId is { } projectId && profile.PassesExclusiveAt(
                new((projectId, instance.DocumentId, gate.OwnerUserId), table.SheetDefId, table.Id, ColumnDefId: 0), sheetCode, new PeriodKey(instance.PeriodKey)));

        if (facts.Lock != EditDenyReason.None)
        {
            throw DeleteDenied(facts.Lock);
        }
    }
    /// <summary>Та сама задача, що й після PATCH: масив <c>cells</c> зливається з тією, що чекає.</summary>
    private Task<string> EnqueueRecalculationAsync(
        TableInstanceRef instance, IReadOnlyList<RecalculationSeed> seeds, int editorUserId, CancellationToken ct)
        => jobs.EnqueueCoalescedAsync<IFormulaRecalculationJob>(
            FormulaRecalculationTarget.Of(instance.DocumentId, instance.PeriodKey, editorUserId),
            new
            {
                DocumentId = instance.DocumentId,
                TableInstanceId = instance.TableInstanceId,
                PeriodKey = instance.PeriodKey,
                Cells = ClosedPeriodEditSeeds.Cells(seeds, instance.PeriodKey, instance.TableInstanceId, uow),
            },
            ct,
            createdByUserId: editorUserId);
}
