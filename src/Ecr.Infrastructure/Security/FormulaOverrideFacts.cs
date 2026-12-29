using Ecr.Application.Documents.CellSources;
using Ecr.Application.Documents.FormulaOverride;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// ✎ D-461: факти зрізу для рішення «чи можна замінити формулу ручним значенням»: політика формул таблиці
/// (<see cref="FormulaOverridePolicy"/>) і комірки, що вже мають ручне значення (<c>doc.CellFormulaOverride</c>).
/// </summary>
/// <param name="Policy">Формули колонки/комірки таблиці.</param>
/// <param name="Overridden">Комірки з ручним значенням: <c>(RowKey, ColumnDefId)</c>.</param>
/// <param name="Sources">
/// ✎ D-603: діючі прив'язки комірок таблиці до PI: <c>(RowKey, ColumnDefId)</c> → прив'язка; порожньо — немає.
/// </param>
internal sealed record FormulaOverrideFacts(
    FormulaOverridePolicy Policy,
    IReadOnlySet<(string RowKey, int ColumnDefId)> Overridden,
    IReadOnlyDictionary<(string RowKey, int ColumnDefId), CellSourceBindingFact> Sources)
{
    private static readonly IReadOnlySet<(string, int)> NoCells = new HashSet<(string, int)>();

    private static readonly IReadOnlyDictionary<(string, int), CellSourceBindingFact> NoSources =
        new Dictionary<(string, int), CellSourceBindingFact>();

    /// <summary>Таблиця без формул колонки/комірки й без прив'язок до PI: замінювати нічого.</summary>
    public static readonly FormulaOverrideFacts None = new(FormulaOverridePolicy.None, NoCells, NoSources);

    /// <summary>Чи є в таблиці комірочні факти (формули колонки/комірки чи прив'язки до PI) — інакше мемо класу рядка.</summary>
    public bool HasCellFacts => Policy.HasTargets || Sources.Count > 0 || Overridden.Count > 0;

    /// <summary>✎ D-603: комірку живить діюча прив'язка до PI.</summary>
    public bool IsSourced(string rowKey, int columnDefId)
        => Sources.Count > 0 && Sources.ContainsKey((rowKey, columnDefId));

    /// <summary>
    /// Формула комірки дозволяє ручне значення, або комірка вже ручна (її можна повернути до формули й після вимкнення
    /// прапорця). Право <c>Document.OverrideFormula</c> тут НЕ перевіряється — це робить <c>EditRules.CanEdit</c>.
    /// </summary>
    /// <remarks>
    /// ✎ D-603: для комірки, прив'язаної до PI, — те саме правило за прапорцем ПРИВ'ЯЗКИ («Дозволити ручне значення»).
    /// </remarks>
    public bool Overridable(string rowKey, ColumnDef column)
    {
        if (Sources.Count > 0 && Sources.TryGetValue((rowKey, column.Id), out var binding))
        {
            return binding.AllowManualOverride || Overridden.Contains((rowKey, column.Id));
        }

        return Policy.FormulaOf(rowKey, column) is { } formula
            ? formula.AllowManualOverride || Overridden.Contains((rowKey, column.Id))

            // P61: the formula is gone with the version, the number a person typed is still there: only this cell is open.
            : Overridden.Contains((rowKey, column.Id)) && Policy.HasLostFormula(rowKey, column);
    }

    /// <summary>
    /// Факти для екземплярів однієї групи «документ × період» — ОДИН запит позначок на групу і лише для таблиць, де є
    /// формули колонки/комірки або (✎ D-603) діючі прив'язки до PI.
    /// </summary>
    /// <remarks>
    /// ⚡ D-603: прив'язки версії — з кешу похідних версії (<paramref name="bindings"/>), не запитом на таблицю; таблиця
    /// без формул і прив'язок не платить нічого, як і доти.
    /// </remarks>
    public static async Task<IReadOnlyDictionary<long, FormulaOverrideFacts>> LoadAsync(
        EcrDbContext db,
        TemplateVersionSnapshot snapshot,
        IReadOnlyList<(long InstanceId, int TableDefId)> instances,
        PeriodKey periodKey,
        CancellationToken ct,
        CellSourceBindingSet? bindings = null,
        IReadOnlyDictionary<long, OverrideOwners>? owners = null)
        => await LoadManyAsync(
                db, [.. instances.Select(i => (i.InstanceId, i.TableDefId, snapshot, bindings))], periodKey, ct, owners)
            .ConfigureAwait(false);

    /// <summary>
    /// ✎ D-603/D-118 (пакет): <see cref="LoadAsync"/> для екземплярів РІЗНИХ знімків одного періоду — політики з власного
    /// знімка кожного, позначки — одним запитом на всі.
    /// </summary>
    public static async Task<IReadOnlyDictionary<long, FormulaOverrideFacts>> LoadManyAsync(
        EcrDbContext db,
        IReadOnlyList<(long InstanceId, int TableDefId, TemplateVersionSnapshot Snapshot, CellSourceBindingSet? Bindings)> instances,
        PeriodKey periodKey,
        CancellationToken ct,
        IReadOnlyDictionary<long, OverrideOwners>? owners = null)
    {
        var policies = new Dictionary<long, (FormulaOverridePolicy Policy, IReadOnlyDictionary<(string, int), CellSourceBindingFact> Sources)>();
        foreach (var (instanceId, tableDefId, snapshot, bindings) in instances)
        {
            var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == tableDefId);
            if (table is null)
            {
                continue;
            }

            var policy = FormulaOverridePolicy.For(table);
            var sources = bindings?.ForTable(tableDefId) ?? NoSources;
            if (policy.CanHoldTyped || sources.Count > 0)
            {
                policies[instanceId] = (policy, sources);
            }
        }

        var result = new Dictionary<long, FormulaOverrideFacts>(policies.Count);
        if (policies.Count == 0)
        {
            return result;
        }

        var key = periodKey.Value;
        var ids = policies.Keys.ToList();

        List<MarkedCell> marks;
        if (owners is { Count: > 0 })
        {
            marks = await RoutedMarksAsync(db, key, ids, owners, ct).ConfigureAwait(false);
        }
        else
        {
            // ⚠ Рівність за PeriodKey на ОБОХ таблицях — відсічка партицій; IX_CellFormulaOverride_Instance — пошук.
            marks = await db.CellFormulaOverrides.AsNoTracking()
                .Where(o => o.PeriodKeyValue == key && ids.Contains(o.TableInstanceId))
                .Join(
                    db.TableRows.Where(r => r.PeriodKeyValue == key && !r.IsDeleted),
                    o => new { o.PeriodKeyValue, o.TableRowId },
                    r => new { r.PeriodKeyValue, TableRowId = r.Id },
                    (o, r) => new MarkedCell(o.TableInstanceId, r.RowKeyValue, o.ColumnDefId))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        var byInstance = marks
            .GroupBy(m => m.TableInstanceId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlySet<(string, int)>)g.Select(m => (m.RowKeyValue, m.ColumnDefId)).ToHashSet());

        foreach (var (instanceId, (policy, sources)) in policies)
        {
            result[instanceId] = new FormulaOverrideFacts(policy, byInstance.GetValueOrDefault(instanceId) ?? NoCells, sources);
        }

        return result;
    }

    /// <summary>
    /// The marks as the opened month shows them, still in one command: a column kept in another month takes its mark from the
    /// instance of that month, by the key of the row.
    /// </summary>
    private static async Task<List<MarkedCell>> RoutedMarksAsync(
        EcrDbContext db, int opened, List<long> ids, IReadOnlyDictionary<long, OverrideOwners> owners, CancellationToken ct)
    {
        var periods = owners.Values.SelectMany(o => o.Columns.Values).Append(opened).Distinct().ToList();
        var documents = owners.Values.Select(o => o.DocumentId).Distinct().ToList();
        var tables = owners.Values.Select(o => o.TableDefId).Distinct().ToList();

        var found = await (
                from i in db.TableInstances.AsNoTracking()
                where periods.Contains(i.PeriodKeyValue)
                      && (ids.Contains(i.Id)
                          || (documents.Contains(i.DocumentId) && tables.Contains(i.TableDefId) && i.SheetCopyId == null))
                join o in db.CellFormulaOverrides.AsNoTracking()
                    on new { i.PeriodKeyValue, TableInstanceId = i.Id } equals new { o.PeriodKeyValue, o.TableInstanceId }
                join r in db.TableRows
                    on new { o.PeriodKeyValue, o.TableRowId } equals new { r.PeriodKeyValue, TableRowId = r.Id }
                where !r.IsDeleted
                select new { i.PeriodKeyValue, i.Id, i.DocumentId, i.TableDefId, r.RowKeyValue, o.ColumnDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var openedInstance = owners.ToDictionary(o => (o.Value.DocumentId, o.Value.TableDefId), o => o.Key);
        var result = new List<MarkedCell>();
        foreach (var mark in found)
        {
            // Of the opened month itself: a routed column there is not the owner's one.
            if (mark.PeriodKeyValue == opened)
            {
                if (!owners.TryGetValue(mark.Id, out var own) || !own.Columns.ContainsKey(mark.ColumnDefId))
                {
                    result.Add(new MarkedCell(mark.Id, mark.RowKeyValue, mark.ColumnDefId));
                }
            }
            else if (openedInstance.TryGetValue((mark.DocumentId, mark.TableDefId), out var shown)
                     && owners[shown].Columns.GetValueOrDefault(mark.ColumnDefId) == mark.PeriodKeyValue)
            {
                result.Add(new MarkedCell(shown, mark.RowKeyValue, mark.ColumnDefId));
            }
        }

        return result;
    }

    private sealed record MarkedCell(long TableInstanceId, string RowKeyValue, int ColumnDefId);
}

/// <summary>A table of the opened month whose calculated columns are partly kept in other months.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="TableDefId">Table.</param>
/// <param name="Columns">Calculated column → the month its cells are kept in.</param>
internal sealed record OverrideOwners(long DocumentId, int TableDefId, IReadOnlyDictionary<int, int> Columns);
