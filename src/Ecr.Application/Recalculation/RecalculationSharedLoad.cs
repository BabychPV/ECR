using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Recalculation;

/// <summary>
/// L2: спільні читання ОДНОГО проходу перерахунку документа (усі періоди під одним локом): екземпляри таблиць за період
/// і залежності формул за версію шаблону читаються раз, а не раз на період × ланку ланцюжка.
/// </summary>
/// <remarks>
/// ⛔ Час життя — один прохід (<c>FormulaRecalculationJob.ExecuteAsync</c>), НЕ сервіс і не запит: екземпляри не
/// створюються й не видаляються під час перерахунку (рядки й екземпляри пише PATCH/імпорт до постановки задачі),
/// а залежності версії незмінні. Не потокобезпечний навмисно: прохід послідовний.
/// </remarks>
public sealed class RecalculationSharedLoad(
    IRowStore rowStore, ITemplateVersionStore versions, IOwnerReadSession? ownerReads = null) : IDisposable
{
    // L6: сесія читання комірок власників (Q-17.4) живе весь прохід, а не один період: 12 читачів «місяці в колонках»
    // читали ТІ САМІ введені комірки власників 12 разів (кожне читання — скан ~124 тис. сторінок doc.CellValue).
    // Введені комірки під час проходу не пишуться (перерахунок пише лише похідні), тож кеш залишається чинним.
    // PR3 review: a pass over many periods — the owner year is prefetched in one read (bounded by configuration).
    private readonly IDisposable? _ownerSession = ownerReads?.BeginOwnerReadSession(prefetchYear: true);

    private readonly Dictionary<(long DocumentId, int Period), IReadOnlyList<TableInstanceRef>> _instances = [];
    private readonly Dictionary<int, IReadOnlyList<FormulaDependency>> _dependencies = [];
    private readonly Dictionary<int, IReadOnlyList<TableRelationDef>> _relations = [];

    /// <summary>Скільки разів справді ходили в сховище рядків (для тесту «читається раз»).</summary>
    public int InstanceReads { get; private set; }

    /// <summary>Скільки разів справді читали залежності (для тесту «читається раз»).</summary>
    public int DependencyReads { get; private set; }

    /// <summary>The months of a year with tables of a document, each with the template versions it stands on, by document and year.</summary>
    public Dictionary<(long DocumentId, int Year), IReadOnlyList<(int Sequence, int TemplateVersionId)>> MonthVersions { get; } = [];

    /// <summary>
    /// F201: the template versions the scale of the project gives a document for a year. A move in the middle of the pass asks for a recalculation of its
    /// months, and that one waits for the lock of the document, so the pass may keep what it read; the next one asks again.
    /// </summary>
    public Dictionary<(long DocumentId, int Year), IReadOnlyList<int?>> YearVersions { get; } = [];

    /// <summary>F441: the months of a year in which a document has no table yet, by document and year.</summary>
    public Dictionary<(long DocumentId, int Year), IReadOnlyCollection<int>> NeverOpened { get; } = [];

    /// <summary>Forgets what was read of a month whose tables the pass has just created.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    public void ForgetMonth(long documentId, PeriodKey period)
    {
        _instances.Remove((documentId, period.Value));
        MonthVersions.Remove((documentId, period.Year));
        NeverOpened.Remove((documentId, period.Year));
    }

    /// <summary>Екземпляри таблиць документа за період.</summary>
    public async Task<IReadOnlyList<TableInstanceRef>> InstancesAsync(long documentId, PeriodKey period, CancellationToken ct)
    {
        if (_instances.TryGetValue((documentId, period.Value), out var known))
        {
            return known;
        }

        InstanceReads++;
        var loaded = await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false);
        _instances[(documentId, period.Value)] = loaded;

        return loaded;
    }

    /// <summary>
    /// B179 L2 (perf): версії шаблонів екземплярів документа за періоди — з уже прочитаного в проході, без звернення до
    /// бази; <c>null</c>, якщо котрийсь період у проході не читався (тоді відповіді немає — викликач читає сам).
    /// </summary>
    public IReadOnlySet<int>? TemplateVersionsOf(long documentId, IEnumerable<int> periods)
    {
        ArgumentNullException.ThrowIfNull(periods);
        var result = new HashSet<int>();
        foreach (var period in periods)
        {
            if (!_instances.TryGetValue((documentId, period), out var loaded))
            {
                return null;
            }

            result.UnionWith(loaded.Select(i => i.TemplateVersionId));
        }

        return result;
    }

    /// <inheritdoc />
    public void Dispose() => _ownerSession?.Dispose();

    /// <summary>Relations of the tables of a version, read once in the pass.</summary>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<TableRelationDef>> RelationsAsync(int templateVersionId, CancellationToken ct)
    {
        if (!_relations.TryGetValue(templateVersionId, out var known))
        {
            _relations[templateVersionId] = known = await versions.ListTableRelationsAsync(templateVersionId, ct).ConfigureAwait(false);
        }

        return known;
    }

    /// <summary>Розкриті залежності формул версії шаблону.</summary>
    public async Task<IReadOnlyList<FormulaDependency>> DependenciesAsync(int templateVersionId, CancellationToken ct)
    {
        if (_dependencies.TryGetValue(templateVersionId, out var known))
        {
            return known;
        }

        DependencyReads++;
        var loaded = await versions.ListFormulaDependenciesAsync(templateVersionId, ct).ConfigureAwait(false);
        _dependencies[templateVersionId] = loaded;

        return loaded;
    }
}
