using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Validation;

/// <summary>
/// ✎ D-584 (живий прохід 28.11): назва колонки зауваження мовою читача — для Issues клієнта.
/// </summary>
/// <remarks>
/// Клієнт знає заголовки колонок лише зі зрізу таблиці, яку вже відкрито; для решти таблиць пункт Issues казав
/// «Land_Status is empty» (код), а щойно сітка змонтувалась — «Status is empty». Тепер заголовок приходить разом із
/// зауваженням (з того самого знімка версії, що й тексти правил), тож пункт не змінює вигляду, поки приходять дані.
/// ⚠ Лише для відповіді: у збережений підсумок (<c>MessagesJson</c>) не пишеться — мова в кожного читача своя.
/// </remarks>
public static class ValidationColumnHeaders
{
    /// <summary>Повідомлення з <see cref="ValidationMessage.ColumnHeader"/> мовою <paramref name="language"/>.</summary>
    /// <param name="messages">Повідомлення (вже відфільтровані для читача).</param>
    /// <param name="snapshot">Знімок версії шаблону документа за період.</param>
    /// <param name="language">Мова читача.</param>
    public static List<ValidationMessage> With(
        IEnumerable<ValidationMessage> messages, TemplateVersionSnapshot snapshot, string? language)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var headers = Reader(snapshot, language);

        return [.. messages.Select(m => headers(m) is { } header ? m with { ColumnHeader = header } : m)];
    }

    /// <summary>The header of the column a message stands at, in the language of the reader; <c>null</c> - no such column or header.</summary>
    /// <param name="snapshot">Template version of the document in the period.</param>
    /// <param name="language">Language of the reader.</param>
    public static Func<ValidationMessage, string?> Reader(TemplateVersionSnapshot snapshot, string? language)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var lang = string.IsNullOrEmpty(language) ? "en" : language;
        var tables = snapshot.Sheets.SelectMany(s => s.Tables).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var known = new Dictionary<(int Table, string Column), string?>();

        return message =>
        {
            if (message.ColumnCode is not { } code || !tables.TryGetValue(message.TableDefId, out var table))
            {
                return null;
            }

            if (!known.TryGetValue((table.Id, code), out var header))
            {
                var column = table.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, code, StringComparison.Ordinal));
                header = column?.HeaderL10n?.Get(lang) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
                known[(table.Id, code)] = header;
            }

            return header;
        };
    }
}
