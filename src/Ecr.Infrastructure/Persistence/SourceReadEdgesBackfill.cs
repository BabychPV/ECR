using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ no-hardcode PR3: дозапис таблиці / довідника R у ребра <c>DOCVALUE</c> (<c>cfg.FormulaDependency</c>, вид 6), записані
/// до PR3, і ребер опублікованих версій методологій, що читають <c>DOCVALUE</c>. Те саме правило, що й публікація
/// (<see cref="SourceTableReads"/>, <see cref="SourceReadBinder"/>).
/// </summary>
/// <remarks>
/// <para>
/// Виконує застосунок на старті (як <see cref="MethodologyRegistryUseBackfill"/>): розбір виразів — не SQL, тож не міграція.
/// Ідемпотентний: формули — лише ребра виду 6 без опису (<c>SourceTableKind IS NULL</c>), після проходу таких немає;
/// методології — лише версії без жодного свого ребра. Другий старт нічого не змінює.
/// </para>
/// <para>
/// ⛔ Наявні ребра формули не перенумеровуються: ребро шаблону лишається на своїй позиції, додаткові читання — після
/// найбільшого <c>SortOrder</c> формули (позиції діапазонів читає <c>PublishedRanges</c>).
/// </para>
/// <para>⚠ Не кидає (крім скасування): збій — попередження в журнал, додане знімається з відстеження контексту старту.</para>
/// </remarks>
/// <param name="db">Контекст бази.</param>
/// <param name="logger">Журнал старту; <c>null</c> — без журналу.</param>
public sealed partial class SourceReadEdgesBackfill(EcrDbContext db, ILogger? logger = null)
{
    private const int MaxItems = 5_000;
    private const string DocValue = Ecr.Expressions.Evaluation.SourceDocumentForms.Name;
    private static readonly Parser Parser = new();

    /// <summary>Лише тести: обмежити версіями методологій (спільна тестова база).</summary>
    internal IReadOnlyCollection<int>? OnlyMethodologyVersions { get; init; }

    /// <summary>Лише тести: обмежити формулами шаблонів (спільна тестова база).</summary>
    internal IReadOnlyCollection<int>? OnlyFormulas { get; init; }

    /// <summary>Виконує дозапис.</summary>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки ребер описано чи додано (0 — і при збої).</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        try
        {
            var changed = await FormulasAsync(ct).ConfigureAwait(false) + await MethodologiesAsync(ct).ConfigureAwait(false);
            if (changed > 0)
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                if (logger is not null)
                {
                    LogBackfilled(logger, changed);
                }
            }

            return changed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var entry in db.ChangeTracker.Entries<FormulaDependency>().Where(e => e.State != EntityState.Unchanged).ToList())
            {
                entry.State = EntityState.Detached;
            }

            if (logger is not null)
            {
                LogFailed(logger, ex.GetType().Name, ex.Message);
            }

            return 0;
        }
    }

    private async Task<int> FormulasAsync(CancellationToken ct)
    {
        var query = db.FormulaDependencies.Where(d => d.SourceKind == 0 && d.FormulaDefId != null
                                                      && d.DependsOnKind == FormulaDependency.SourceDocumentKind
                                                      && d.SourceTableKind == null);
        if (OnlyFormulas is { } only)
        {
            query = query.Where(d => only.Contains(d.FormulaDefId!.Value));
        }

        var stale = await query.OrderBy(d => d.Id).Take(MaxItems).ToListAsync(ct).ConfigureAwait(false);
        if (stale.Count == 0)
        {
            return 0;
        }

        var formulaIds = stale.Select(d => d.FormulaDefId!.Value).Distinct().ToList();
        var formulas = await db.FormulaDefs.AsNoTracking().Where(f => formulaIds.Contains(f.Id))
            .Select(f => new { f.Id, f.Expression, f.Dialect }).ToDictionaryAsync(f => f.Id, ct).ConfigureAwait(false);
        var maxOrder = await db.FormulaDependencies.AsNoTracking()
            .Where(d => d.FormulaDefId != null && formulaIds.Contains(d.FormulaDefId.Value))
            .GroupBy(d => d.FormulaDefId!.Value)
            .Select(g => new { g.Key, Max = g.Max(d => d.SortOrder) })
            .ToDictionaryAsync(g => g.Key, g => g.Max, ct).ConfigureAwait(false);

        var added = new List<FormulaDependency>();
        foreach (var group in stale.GroupBy(d => d.FormulaDefId!.Value))
        {
            var formulaId = group.Key;
            var root = formulas.TryGetValue(formulaId, out var f) ? Parser.Parse(f.Expression, f.Dialect).Expression?.Root : null;

            // Межа нумерації — найбільший SortOrder УСІХ ребер формули, а не лише ребер виду 6.
            var anchor = FormulaDependency.ForFormula(formulaId, 0, null, null, null, null, null, maxOrder.GetValueOrDefault(formulaId));
            var edges = new List<FormulaDependency>(group) { anchor };
            added.AddRange(SourceTableReads.Attach(
                edges,
                SourceTableReads.Of(root),
                (template, sortOrder) => FormulaDependency.ForFormula(
                    formulaId, FormulaDependency.SourceDocumentKind, null, template, null, null, null, sortOrder)));
        }

        // Нові ребра — до тих самих шаблонів, що й ребро формули (той самий код у виразі).
        foreach (var edge in added)
        {
            edge.BindSourceTemplate(stale.First(s => s.FormulaDefId == edge.FormulaDefId
                                                    && string.Equals(s.RowKey, edge.RowKey, StringComparison.OrdinalIgnoreCase)).SourceTemplateId!.Value);
        }

        await SourceReadBinder.BindAsync(db, [.. stale, .. added], ct).ConfigureAwait(false);
        await db.FormulaDependencies.AddRangeAsync(added, ct).ConfigureAwait(false);
        return stale.Count + added.Count;
    }

    private async Task<int> MethodologiesAsync(CancellationToken ct)
    {
        var query = db.MethodologyVersions.AsNoTracking();
        if (OnlyMethodologyVersions is { } only)
        {
            query = query.Where(v => only.Contains(v.Id));
        }

        var versions = await query
            .Where(v => (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                        && ((v.ScriptText != null && v.ScriptText.Contains(DocValue))
                            || db.MethodologyFormulas.Any(f => f.MethodologyVersionId == v.Id && f.Expression.Contains(DocValue)))
                        && !db.FormulaDependencies.Any(d => d.SourceKind == FormulaDependency.MethodologyVersionSource
                                                            && d.MethodologyVersionId == v.Id))
            .OrderBy(v => v.Id)
            .Select(v => new
            {
                v.Id,
                v.Engine,
                v.ScriptText,
                v.NumericMode,
                v.Level,
                Library = db.Methodologies.Any(m => m.Id == v.MethodologyId && m.Kind == MethodologyKind.Library),
            })
            .Take(MaxItems)
            .ToListAsync(ct).ConfigureAwait(false);

        var store = new MethodologySourceReadStore(db);
        var added = 0;
        foreach (var version in versions)
        {
            IEnumerable<AstNode?> roots;
            if (version.Engine == MethodologyEngine.Script)
            {
                roots = Ecr.Scripting.ScriptCompiler.Compile(
                        version.ScriptText ?? string.Empty,
                        new Ecr.Scripting.ScriptCompileOptions(
                            version.NumericMode, version.Library, IsModuleLevel: version.Level == CalculationLevel.Module))
                    .Script?.SourceCalls ?? [];
            }
            else
            {
                var texts = await db.MethodologyFormulas.AsNoTracking()
                    .Where(f => f.MethodologyVersionId == version.Id && f.Expression.Contains(DocValue))
                    .Select(f => f.Expression).ToListAsync(ct).ConfigureAwait(false);
                roots = texts.Select(t => Parser.Parse(t, ExpressionDialect.Methodology).Expression?.Root);
            }

            added += await store.ReplaceAsync(version.Id, SourceTableReads.OfAll(roots), ct).ConfigureAwait(false);
        }

        return added;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "no-hardcode PR3: описано/дозаписано {Edges} ребер DOCVALUE (таблиця / довідник джерела) у cfg.FormulaDependency.")]
    private static partial void LogBackfilled(ILogger logger, int edges);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "no-hardcode PR3: дозапис ребер DOCVALUE не вдався ({Kind}: {Error}) — наступний старт повторить.")]
    private static partial void LogFailed(ILogger logger, string kind, string error);
}
