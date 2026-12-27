// src/Ecr.Application/Documents/RequiredInputs/GetRequiredInputsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// ✎ D-577 (L6): <c>GET /documents/{id}/tables/{tableInstanceId}/required-inputs</c> — які обов'язкові входи методологій
/// порожні в рядках таблиці, одразу при відкритті (третє джерело моделі «потрібне значення» клієнта, §4.1 плану).
/// </summary>
/// <remarks>
/// ⚠ Доступ — як у зрізу (<c>GetTableSliceHandler</c>): <c>Document.View</c>, видимий документ, екземпляр цього документа,
/// видима таблиця (інакше одна й та сама 404); комірки схованих від читача колонок у переліку відсутні.
/// <para>⚠ Ціна — <see cref="RequiredInputsScanner"/>: без методологій з вимогами — без читання зрізу.</para>
/// </remarks>
public sealed class GetRequiredInputsHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IRowStore rowStore,
    ICellStore cellStore,
    IMetadataCache metadata,
    RequiredInputsScanner scanner,
    // ✎ Огляд M2: пам'ять переліку на (екземпляр, версії рядків, мова); без неї (тести) — щоразу зріз.
    Microsoft.Extensions.Caching.Memory.IMemoryCache? memory = null,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>
    /// ✎ Огляд M2: скільки живе перелік у пам'яті. Ключ — найновіша версія рядків екземпляра (будь-яка правка рядка її піднімає),
    /// тож правка в самому екземплярі перелік оновлює одразу; запис у колонку місяця-власника (Q-17) — щонайпізніше за цей час.
    /// </summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    /// <summary>Стеля комірок у відповіді (решта — у <see cref="RequiredInputsDto.Total"/>).</summary>
    public const int MaxCells = 5000;

    /// <summary>Перелік порожніх обов'язкових входів таблиці.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<RequiredInputsDto> HandleAsync(long documentId, long tableInstanceId, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, "Document.View", ct)
            .ConfigureAwait(false);
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);

        var instance = await DocumentVisibility
            .ResolveInDocumentAsync(rowStore, documentId, tableInstanceId, ct).ConfigureAwait(false);
        var period = new Domain.ValueObjects.PeriodKey(instance.PeriodKey);
        var anyPeriod = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriod.InPeriod(period);
        if (!readable.CanReadTable(instance.TableDefId))
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == instance.TableDefId);
        var plan = table is null
            ? null
            : await scanner.PlanAsync(documentId, instance.PeriodKey, instance.TemplateVersionId, table, ct, snapshot, instance.SheetCopyId).ConfigureAwait(false);
        if (plan is null || table is null)
        {
            return new RequiredInputsDto(tableInstanceId, [], 0, Truncated: false);
        }

        var all = await ScanAsync(instance, period, plan, table, snapshot, ct).ConfigureAwait(false);
        if (!anyPeriod.DependsOnPeriod)
        {
            return ToDto(tableInstanceId, all, plan, table, readable);
        }

        var blocked = await MonthOwnerReadScope
            .BlockedColumnsAsync(monthRouter, documentId, table, instance.PeriodKey, anyPeriod, ct)
            .ConfigureAwait(false);
        return ToDto(tableInstanceId, all, plan, table, readable.Without(blocked));
    }

    /// <summary>
    /// Відповідь з переліку сканера: лише колонки цієї таблиці, які читач бачить, до <see cref="MaxCells"/> комірок. Спільне для
    /// таблиці й документа (<see cref="GetDocumentRequiredInputsHandler"/>).
    /// </summary>
    /// <param name="tableInstanceId">Екземпляр.</param>
    /// <param name="all">Перелік сканера (без фільтра читача).</param>
    /// <param name="plan">План таблиці.</param>
    /// <param name="table">Таблиця.</param>
    /// <param name="readable">Що бачить читач.</param>
    /// <param name="maxCells">✎ perf-missing-inputs-panel: стеля комірок цієї відповіді (документ ділить свою стелю між таблицями).</param>
    internal static RequiredInputsDto ToDto(
        long tableInstanceId, List<Validation.ValidationMessage> all, RequiredInputPlan plan,
        Domain.Entities.Configuration.TableDef table, DocumentReadScope readable, int maxCells = MaxCells)
    {
        var columnIds = table.Columns.Where(c => !c.IsDeleted)
            .GroupBy(c => c.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var visible = all
            .Where(m => m.ColumnCode is not null && columnIds.ContainsKey(m.ColumnCode) && readable.CanReadAt(table.Id, m.ColumnCode))
            .ToList();

        return new RequiredInputsDto(
            tableInstanceId,
            [
                .. visible.Take(maxCells).Select(m => new RequiredInputCellDto(
                    m.RowKey!, m.ColumnCode!, m.Severity == Domain.Enums.ValidationSeverity.Error ? RequiredInputLevels.Block : m.Severity == Domain.Enums.ValidationSeverity.Info ? "info" : RequiredInputLevels.Warn,
                    m.Methodologies ?? [], m.Message,
                    Derived: m.Severity == Domain.Enums.ValidationSeverity.Error && !m.BlocksSave)),
            ],
            visible.Count,
            Truncated: visible.Count > maxCells)
        {
            ExclusionColumns = ExclusionColumnsOf(plan, table),
        };
    }

    // ✎ R3 F2 (AC-5): колонки, від яких залежить «рядок рахується», — правила методологій і правило таблиці.
    internal static IReadOnlyList<string> ExclusionColumnsOf(RequiredInputPlan plan, Domain.Entities.Configuration.TableDef table)
    {
        var ids = plan.Applicable
            .SelectMany(a => a.Exclusion?.ColumnIds ?? [])
            .Concat(plan.TableRule?.ColumnIds ?? [])
            .ToHashSet();
        return [.. table.Columns.Where(c => !c.IsDeleted && ids.Contains(c.Id)).Select(c => c.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// ✎ Огляд M2: перелік без фільтра видимості — з пам'яті, якщо версії рядків екземпляра не змінились (одне легке читання
    /// версій замість повного зрізу), інакше зріз і сканування; фільтр читача — завжди після пам'яті.
    /// </summary>
    private async Task<List<Validation.ValidationMessage>> ScanAsync(
        TableInstanceRef instance, Domain.ValueObjects.PeriodKey period, RequiredInputPlan plan,
        Domain.Entities.Configuration.TableDef table, Domain.Entities.Configuration.TemplateVersionSnapshot snapshot,
        CancellationToken ct)
    {
        var tableInstanceId = instance.TableInstanceId;

        // R4: without the rows added after the approval of the month. The memory knows nothing of approvals, so it is not used then.
        var late = await rowStore.GetLateRowIdsAsync([tableInstanceId], period, Security.LateRowsOf.Month, ct).ConfigureAwait(false);
        var lateCells = Security.LateCells.Of(
            table, period,
            instance.HasLateColumns == false
                ? []
                : await rowStore.GetLateColumnsAsync([tableInstanceId], period, Security.LateRowsOf.Month, ct).ConfigureAwait(false));
        string? key = null;
        if (memory is not null && late.Count == 0 && lateCells.Columns.Count == 0)
        {
            var versions = await rowStore.GetRowVersionsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
            key = CacheKey(tableInstanceId, versions.Values, currentUser.Language);
            if (memory.TryGetValue(key, out List<Validation.ValidationMessage>? cached) && cached is not null)
            {
                return cached;
            }
        }

        var rowIds = await rowStore.GetRowIdsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
        var cells = await cellStore.ReadSliceAsync(tableInstanceId, period, ct).ConfigureAwait(false);
        if (late.Count > 0)
        {
            rowIds = Security.LateRows.Without(rowIds, late);
            cells = Security.LateRows.Without(cells, late);
        }

        cells = lateCells.Empty(cells, rowIds);
        var scanned = RequiredInputsScanner.Scan(
            plan, table, snapshot.ColumnsById, cells, rowIds, currentUser.Language, lateCells.LeftOut);
        if (key is not null)
        {
            Remember(memory!, key, scanned);
        }

        return scanned;
    }

    /// <summary>
    /// ✎ Огляд M2 / perf-missing-inputs-panel: ключ переліку таблиці в пам'яті — (екземпляр, кількість і найновіша версія рядків,
    /// мова). ОДИН для таблиці й документа (<see cref="GetDocumentRequiredInputsHandler"/>): користувачі того самого документа
    /// ділять записи, і перечитується лише таблиця, чиї рядки змінились.
    /// </summary>
    internal static string CacheKey(long tableInstanceId, IEnumerable<string> rowVersions, string? language)
    {
        var count = 0;
        var newest = string.Empty;
        foreach (var version in rowVersions)
        {
            count++;
            if (string.CompareOrdinal(version, newest) > 0)
            {
                newest = version;
            }
        }

        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture, $"reqin:{tableInstanceId}:{count}:{newest}:{language}");
    }

    /// <summary>Запам'ятати перелік таблиці (<see cref="CacheLifetime"/>) — спільне для таблиці й документа.</summary>
    internal static void Remember(IMemoryCache memory, string key, List<Validation.ValidationMessage> scanned)
        => memory.Set(key, scanned, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = CacheLifetime,
            Size = 1 + (scanned.Count / 100),
        });
}

/// <summary>✎ D-577 (L6): порожні обов'язкові входи методологій таблиці.</summary>
/// <param name="TableInstanceId">Екземпляр.</param>
/// <param name="Cells">Комірки (рядки за порядком на екрані, до <see cref="GetRequiredInputsHandler.MaxCells"/>).</param>
/// <param name="Total">Скільки всього.</param>
/// <param name="Truncated">Перелік обрізано стелею.</param>
public sealed record RequiredInputsDto(long TableInstanceId, IReadOnlyList<RequiredInputCellDto> Cells, int Total, bool Truncated)
{
    // ✎ R3 row-active-condition F2 (AC-5): коди колонок, зміна яких змінює, ЧИ рядок рахується (статус правила таблиці,
    // умови активності/відбору методологій); збереження такої комірки — клієнт перечитує перелік одразу. ⚠ Звичайний
    // коментар, не XML: генерований кеш XML-коментарів OpenAPI вже на межі стеку (stack overflow у GenerateCacheEntries).
#pragma warning disable CS1591
    public IReadOnlyList<string> ExclusionColumns { get; init; } = [];
#pragma warning restore CS1591
}

/// <summary>Порожній обов'язковий вхід.</summary>
/// <param name="RowKey">Рядок.</param>
/// <param name="ColumnCode">Колонка.</param>
/// <param name="Level">
/// <c>block</c> — не дасть подати (Q6); <c>warn</c> — попередження. Зберегти рядок не дасть лише заведений методологом Block
/// (<paramref name="Derived"/> = <c>false</c>); виведений (D-578) блокує тільки подання.
/// </param>
/// <param name="Derived">✎ D-578: вимогу виведено з полів, які читає скрипт (а не заведено методологом).</param>
/// <param name="Methodologies">Коди методологій, що вимагають колонку.</param>
/// <param name="Message">Текст мовою читача (як у відповіді PATCH, <c>ECR-CALC-0437</c>).</param>
public sealed record RequiredInputCellDto(
    string RowKey, string ColumnCode, string Level, IReadOnlyList<string> Methodologies, string Message, bool Derived = false);

/// <summary>Рівні <see cref="RequiredInputCellDto.Level"/>.</summary>
public static class RequiredInputLevels
{
    /// <summary>Блокує подання і збереження рядка.</summary>
    public const string Block = "block";

    /// <summary>Попередження.</summary>
    public const string Warn = "warn";
}
