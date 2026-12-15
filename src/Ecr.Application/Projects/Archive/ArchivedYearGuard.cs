using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;

namespace Ecr.Application.Projects.Archive;

/// <summary>
/// ✎ project-window (етап 7, §10.6 п. 1): проєкт не створюється й не клонується на рік, перенесений в архів
/// (<c>itg.ArchiveRun</c>, останній завершений прогін — <c>ToArchive</c>).
/// </summary>
/// <remarks>
/// ⛔ Партиції гарячих таблиць для такого року вже <c>TRUNCATE</c>-нуті й перемкнені в <c>arc.*</c>: новий проєкт писав би
/// дані року в ті самі партиції, а читач архіву (<c>ArchiveAwareCellReader</c>) за рік, що «в архіві», читав би лише
/// <c>arc.*</c> — нові дані тихо зникали б із читання, а повторна архівація року впала б на непорожньому архіві. Тому
/// відмова до транзакції — <c>422 ECR-PRJ-0422 yearArchived</c>.
/// </remarks>
public static class ArchivedYearGuard
{
    /// <summary>Відмовляє, якщо будь-який місяць діапазону вже в архіві.</summary>
    /// <param name="check">Перевірка; <c>null</c> — тестові фабрики (без перевірки).</param>
    /// <param name="periodStart">Початок проєкту.</param>
    /// <param name="periodEnd">Кінець проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-PRJ-0422</c> — рік уже перенесено в архів.</exception>
    public static async Task EnsureNotArchivedAsync(
        IArchivedYearCheck? check, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct)
    {
        if (check is null)
        {
            return;
        }

        var from = (periodStart.Year * 100) + periodStart.Month;
        var to = (periodEnd.Year * 100) + periodEnd.Month;
        var archived = await check.ArchivedPeriodKeysAsync(from, to, ct).ConfigureAwait(false);
        if (archived.Count == 0)
        {
            return;
        }

        var years = archived.Select(k => k / 100).Distinct().Order().ToList();
        throw new BusinessRuleException(
            ErrorCodes.ProjectActivationInvalid,
            $"Рік {string.Join(", ", years)} уже перенесено в архів: проєкт на нього не створюється.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRJ-0422.yearArchived",
                ["year"] = string.Join(", ", years.Select(y => y.ToString(CultureInfo.InvariantCulture))),
                ["periodKeys"] = archived,
            });
    }
}
