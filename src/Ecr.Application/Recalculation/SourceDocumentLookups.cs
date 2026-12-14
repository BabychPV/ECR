// src/Ecr.Application/Recalculation/SourceDocumentLookups.cs
using System.Collections.Concurrent;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Recalculation;

/// <summary>
/// ✎ hse400-direct-ref P1: підготовка значень документів-джерел для <c>DOCVALUE</c> одного прогону — ПРОЄКТ документа
/// прогону, рік його періоду, шаблони з літералів формул (один запит проєкту + один на шаблон; нуль — без <c>DOCVALUE</c>).
/// </summary>
/// <remarks>
/// Викликачі: <c>RecalculationService</c> (PATCH, задача формул, подання), модулі методологій (оркестратор, симуляція,
/// тест-кейс). Прогін без документа (ідентифікатор ≤ 0 або документа немає) — <c>null</c>: <c>DOCVALUE</c>
/// дає <c>null</c> з причиною «немає проєкту» (AC-10), а не значення чужого проєкту.
/// </remarks>
public static class SourceDocumentLookups
{
    /// <summary>Шаблони-джерела з літералів <c>DOCVALUE</c> у розібраних виразах.</summary>
    /// <param name="roots">Корені виразів.</param>
    public static IReadOnlyList<string> TemplateCodes(IEnumerable<AstNode?> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);

        return [.. roots.SelectMany(SourceDocumentForms.TemplateCodes).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Готує значення джерел для документа прогону.</summary>
    /// <param name="values">Порт читання; <c>null</c> — немає (тестові фабрики): «немає проєкту».</param>
    /// <param name="documentId">Документ, що рахується; ≤ 0 — прогін без документа.</param>
    /// <param name="templateCodes">Шаблони-джерела з формул; порожньо — нуль запитів і <c>null</c>.</param>
    /// <param name="year">Рік періоду, що рахується.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Значення джерел проєкту; <c>null</c> — формули джерел не читають або проєкту немає.</returns>
    public static async Task<PreparedSourceDocuments?> ForDocumentAsync(
        ISourceDocumentValues? values, long documentId, IReadOnlyCollection<string> templateCodes, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCodes);

        if (templateCodes.Count == 0 || values is null || documentId <= 0)
        {
            return null;
        }

        if (await values.ProjectOfDocumentAsync(documentId, ct).ConfigureAwait(false) is not { } projectId)
        {
            return null;
        }

        return await ForProjectAsync(values, projectId, templateCodes, year, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ integ-calc-subject: те саме для прогону БЕЗ документа, коли проєкт джерел названо явно (суб'єкт розрахунку,
    /// <c>calc.CalcSubject.SourceProjectId</c> — HSE400 для FG-розрахунків факелів).
    /// </summary>
    /// <param name="values">Порт читання; <c>null</c> — немає.</param>
    /// <param name="projectId">Проєкт документів-джерел.</param>
    /// <param name="templateCodes">Шаблони-джерела; порожньо — <c>null</c>.</param>
    /// <param name="year">Рік періоду.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Значення джерел проєкту; <c>null</c> — формули джерел не читають або порту немає.</returns>
    public static async Task<PreparedSourceDocuments?> ForProjectAsync(
        ISourceDocumentValues? values, int projectId, IReadOnlyCollection<string> templateCodes, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCodes);

        if (templateCodes.Count == 0 || values is null || projectId <= 0)
        {
            return null;
        }

        var data = new Dictionary<string, SourceDocumentData?>(StringComparer.OrdinalIgnoreCase);
        foreach (var code in templateCodes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            data[code] = await values.GetAsync(projectId, code, year, ct).ConfigureAwait(false);
        }

        return new PreparedSourceDocuments(projectId, year, data);
    }
}

/// <summary>Значення документів-джерел одного проєкту за рік, підготовлені до обчислення.</summary>
public sealed class PreparedSourceDocuments : ISourceDocumentLookup
{
    private readonly int _year;
    private readonly Dictionary<string, Dictionary<(int Month, string Table, string Row), decimal>?> _values =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<(string Template, SourceDocumentMiss Miss), byte> _misses = new();

    /// <summary>Показники кожної таблиці за будь-який місяць — для псевдоніма ключа <c>F_X</c> (суфікс версії).</summary>
    private readonly Dictionary<string, HashSet<(string Table, string Row)>?> _indicators = new(StringComparer.OrdinalIgnoreCase);

    private readonly ConcurrentDictionary<(string Template, string Table, string Row), string?> _aliases = new();

    /// <summary>Створює набір.</summary>
    /// <param name="projectId">Проєкт документа прогону.</param>
    /// <param name="year">Рік.</param>
    /// <param name="data">Шаблон → значення документа проєкту; <c>null</c> — документа в проєкті немає.</param>
    public PreparedSourceDocuments(int projectId, int year, IReadOnlyDictionary<string, SourceDocumentData?> data)
    {
        ArgumentNullException.ThrowIfNull(data);

        ProjectId = projectId;
        _year = year;
        foreach (var (code, document) in data)
        {
            if (document is null)
            {
                _values[code] = null;
                _indicators[code] = null;
                continue;
            }

            var byKey = new Dictionary<(int, string, string), decimal>(KeyComparer.Instance);
            var indicators = new HashSet<(string, string)>(PairComparer.Instance);
            foreach (var value in document.Values)
            {
                byKey.TryAdd((value.Month, value.Table, value.Row), value.Value);
                indicators.Add((value.Table, value.Row));
            }

            _values[code] = byKey;
            _indicators[code] = indicators;
        }
    }

    /// <summary>Проєкт, чиї документи читаються.</summary>
    public int ProjectId { get; }

    /// <summary>Шаблони-джерела, документа яких у проєкті немає за рік (AC-4).</summary>
    public IReadOnlyCollection<string> MissingTemplates => [.. _values.Where(v => v.Value is null).Select(v => v.Key)];

    /// <summary>Причини порожніх відповідей прогону.</summary>
    public IReadOnlyCollection<(string Template, SourceDocumentMiss Miss)> Misses => [.. _misses.Keys];

    /// <inheritdoc />
    public SourceDocumentRead Read(string templateCode, int year, int month, string table, string row)
    {
        if (year != _year || !_values.TryGetValue(templateCode, out var values) || values is null)
        {
            return new SourceDocumentRead(null, SourceDocumentMiss.NoSourceDocument);
        }

        if (values.TryGetValue((month, table, row), out var value))
        {
            return new SourceDocumentRead(value, null);
        }

        // ✎ fx-fg-density-alias (live b71): опубліковані версії незмінні й читають ключем рядка шаблону F_X — той самий
        // показник, що читач віддає для цього рядка (Hse400CompositionMapping); нові версії перевірка публікації пускає лише
        // з іменами показників.
        var alias = _aliases.GetOrAdd((templateCode, table, row), key => Hse400CompositionMapping.LegacyCalculatedIndicator(
            key.Table, key.Row, indicator => _indicators[key.Template]!.Contains((key.Table, indicator))));
        return alias is not null && values.TryGetValue((month, table, alias), out var aliased)
            ? new SourceDocumentRead(aliased, null)
            : new SourceDocumentRead(null, SourceDocumentMiss.NoValue);
    }

    /// <inheritdoc />
    public void Note(string templateCode, SourceDocumentMiss miss) => _misses.TryAdd((templateCode, miss), 0);

    /// <summary>Пара (таблиця, показник) без регістру.</summary>
    private sealed class PairComparer : IEqualityComparer<(string Table, string Row)>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals((string Table, string Row) x, (string Table, string Row) y)
            => StringComparer.OrdinalIgnoreCase.Equals(x.Table, y.Table) && StringComparer.OrdinalIgnoreCase.Equals(x.Row, y.Row);

        public int GetHashCode((string Table, string Row) obj)
            => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table), StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Row));
    }

    /// <summary>Ключ (місяць, таблиця, рядок) без регістру — як ключ довідника складу.</summary>
    private sealed class KeyComparer : IEqualityComparer<(int Month, string Table, string Row)>
    {
        public static readonly KeyComparer Instance = new();

        public bool Equals((int Month, string Table, string Row) x, (int Month, string Table, string Row) y)
            => x.Month == y.Month
               && StringComparer.OrdinalIgnoreCase.Equals(x.Table, y.Table)
               && StringComparer.OrdinalIgnoreCase.Equals(x.Row, y.Row);

        public int GetHashCode((int Month, string Table, string Row) obj)
            => HashCode.Combine(
                obj.Month,
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Table),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Row));
    }
}
