using Ecr.Application.Ports;
using Ecr.Expressions.Binding;

namespace Ecr.TestKit;

/// <summary>
/// ✎ hse400-direct-ref P1 (AC-10): підставний <see cref="ISourceDocumentValues"/> — значення документа-джерела по проєктах,
/// задані тестом (золоті набори — з тієї самої фікстури, що й довідник складу; без БД).
/// </summary>
/// <remarks>
/// ⛔ Вибір за ПРОЄКТОМ, як у справжнього читача: документ іншого проєкту не підставляється ніколи.
/// </remarks>
public sealed class FakeSourceDocumentValues : ISourceDocumentValues
{
    private readonly Dictionary<long, int> _projects = [];
    private readonly Dictionary<(int Project, string Template, int Year), List<SourceDocumentValue>> _documents = [];

    /// <summary>Скільки разів читали значення (проєкт, шаблон, рік).</summary>
    public List<(int Project, string Template, int Year)> Reads { get; } = [];

    /// <summary>Шаблони-джерела для редактора й перевірки.</summary>
    public List<SourceTemplateShape> Templates { get; } = [];

    /// <summary>Документ <paramref name="documentId"/> належить проєкту <paramref name="projectId"/>.</summary>
    public FakeSourceDocumentValues Document(long documentId, int projectId)
    {
        _projects[documentId] = projectId;
        return this;
    }

    /// <summary>Документ шаблону в проєкті за рік (порожній — документ є, значень немає).</summary>
    public FakeSourceDocumentValues Source(int projectId, string templateCode, int year)
    {
        _documents.TryAdd((projectId, templateCode.ToUpperInvariant(), year), []);
        return this;
    }

    /// <summary>Значення документа шаблону в проєкті.</summary>
    public FakeSourceDocumentValues Value(
        int projectId, string templateCode, int year, int month, string table, string row, decimal value)
    {
        var key = (projectId, templateCode.ToUpperInvariant(), year);
        if (!_documents.TryGetValue(key, out var values))
        {
            values = [];
            _documents[key] = values;
        }

        values.RemoveAll(v => v.Month == month
                              && string.Equals(v.Table, table, StringComparison.OrdinalIgnoreCase)
                              && string.Equals(v.Row, row, StringComparison.OrdinalIgnoreCase));
        values.Add(new SourceDocumentValue(month, table, row, value));
        return this;
    }

    /// <inheritdoc />
    public Task<int?> ProjectOfDocumentAsync(long documentId, CancellationToken ct)
        => Task.FromResult(_projects.TryGetValue(documentId, out var project) ? project : (int?)null);

    /// <inheritdoc />
    public Task<SourceDocumentData?> GetAsync(int projectId, string templateCode, int year, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateCode);
        Reads.Add((projectId, templateCode, year));
        return Task.FromResult(
            _documents.TryGetValue((projectId, templateCode.ToUpperInvariant(), year), out var values)
                ? new SourceDocumentData([.. values])
                : null);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SourceTemplateShape>> ListSourceTemplatesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SourceTemplateShape>>([.. Templates]);
}
