using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;

namespace Ecr.Application.Documents;

/// <summary>
/// Чи є період у календарі проєкту документа — перевірка ПЕРЕД тим, як шлях читання заводить екземпляри таблиць
/// (<c>IRowStore.EnsureTableInstancesAsync</c>) за ключем, що прийшов ззовні.
/// </summary>
/// <remarks>
/// ⛔ CNT-4 (аудит 2026-12). <c>EnsureTableInstancesAsync</c> сам період не перевіряє: версію шаблону дає
/// <c>doc.fn_VersionOf</c>, а та для будь-якого ключа повертає якусь версію (наймолодшу чи версію проєкту). Тож ключ із
/// запиту чи з карти книги імпорту (209912) заводив <c>doc.TableInstance</c> і ставив перерахунок для періоду, якого в
/// проєкті немає. Календар періодів будується при читанні календаря (його ж показує клієнт), тож період, який людина
/// може обрати, у ньому є. Межі — тим самим запитом документ → проєкт → період, що й <c>FindPeriodBoundsAsync</c> скрізь.
/// </remarks>
public static class DocumentPeriodGuard
{
    /// <summary>Період є в проєкті документа.</summary>
    /// <param name="periods">Сховище періодів; <c>null</c> — лише в ручних конструкціях тестів (перевірки немає).</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Ключ періоду з запиту чи файлу.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — період існує (або сховища немає).</returns>
    public static async Task<bool> ExistsAsync(IPeriodStore? periods, long documentId, int periodKey, CancellationToken ct)
        => periods is null
           || await periods.FindPeriodBoundsAsync(documentId, periodKey, ct).ConfigureAwait(false) is not null;

    /// <summary>
    /// ⛔ S-2 (аудит 17.12): вимагає період у проєкті документа — інакше та сама відмова «періоду немає», що в імпорті
    /// (<c>404 ECR-DOC-0404 periodEmpty</c>), і ДО будь-якого запису (екземплярів, рядків дозволів, перерахунку).
    /// </summary>
    /// <param name="periods">Сховище періодів; <c>null</c> — лише в ручних конструкціях тестів (перевірки немає).</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Ключ періоду з запиту чи завдання.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — періоду немає в проєкті документа.</exception>
    public static async Task RequireAsync(IPeriodStore? periods, long documentId, int periodKey, CancellationToken ct)
    {
        if (!await ExistsAsync(periods, documentId, periodKey, ct).ConfigureAwait(false))
        {
            throw PeriodMissing(documentId, periodKey);
        }
    }

    /// <summary>Відмова «документа за період не існує» — та сама, що в імпорті книги (CNT-4).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період.</param>
    public static NotFoundException PeriodMissing(long documentId, int periodKey)
        => new(
            "ECR-DOC-0404",
            $"Документа {documentId} за період {periodKey} не існує або він порожній.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.periodEmpty",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
            });
}
