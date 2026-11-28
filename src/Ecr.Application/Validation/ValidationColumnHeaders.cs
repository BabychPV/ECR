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
        ArgumentNullException.ThrowIfNull(snapshot);

        var tables = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .GroupBy(t => t.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var lang = string.IsNullOrEmpty(language) ? "en" : language;

        return
        [
            .. messages.Select(m =>
            {
                if (m.ColumnCode is null || !tables.TryGetValue(m.TableDefId, out var table))
                {
                    return m;
                }

                var column = table.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, m.ColumnCode, StringComparison.Ordinal));
                var header = column?.HeaderL10n?.Get(lang);

                return string.IsNullOrWhiteSpace(header) ? m : m with { ColumnHeader = header };
            }),
        ];
    }
}
