using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Часова шкала версій шаблону проєкту (RPT-STABLE Part B): ЄДИНА точка відповіді «яка версія шаблону діє за період».
/// </summary>
/// <remarks>
/// ⛔ Версію періоду вирішує лише цей порт (і SQL-функції <c>doc.fn_TemplateVersionOf</c> / <c>doc.fn_VersionOf</c> для
/// запитів-приєднань). <c>Project.TemplateVersionId</c> — це «чинна/остання» версія основного шаблону, за якою створюються
/// НОВІ періоди; читати її для відповіді про конкретний період заборонено сторожем <c>ProjectTemplateVersionReadGuardTests</c>.
/// ✎ B2 L0 (A-1, знахідка 1): шкала — пари (проєкт, шаблон), як ключ <c>doc.ProjectTemplateVersion</c>. Кожен метод бере
/// шаблон: <c>Document.TemplateId</c> документа або <c>null</c> — основний шаблон проєкту (шаблон
/// <c>Project.TemplateVersionId</c>), тобто те саме, що <c>doc.fn_VersionOf</c>. Без шаблону рядки ІНШИХ шаблонів проєкту
/// давали б чужу версію.
/// ⚠ Читання йдуть крізь короткий кеш (малий відсортований список на пару); писарі (створення документів,
/// аркушів, екземплярів) беруть <see cref="VersionOfFreshAsync"/> — свіжо з бази, щоб не писати за застарілою шкалою.
/// </remarks>
public interface IProjectVersionTimeline
{
    /// <summary>Версія шаблону, що діє за період (кешоване читання).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон документа; <c>null</c> — основний шаблон проєкту.</param>
    /// <param name="periodKey">Період (<c>Рік*100+№</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Версія; <c>0</c> — пара не має ні шкали, ні чинної версії (SQL-відповідник дає <c>NULL</c>).</returns>
    public Task<int> VersionOfAsync(int projectId, int? templateId, int periodKey, CancellationToken ct);

    /// <summary>Те саме, але свіжо з бази (для писарів і перевірок під блоком проєкту).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон документа; <c>null</c> — основний шаблон проєкту.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Версія; <c>0</c> — пара не має ні шкали, ні чинної версії.</returns>
    public Task<int> VersionOfFreshAsync(int projectId, int? templateId, int periodKey, CancellationToken ct);

    /// <summary>Шкала пари (проєкт, шаблон) за зростанням початку; порожня — пара має одну версію (чинну).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон; <c>null</c> — основний шаблон проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<TimelineEntry>> GetAsync(int projectId, int? templateId, CancellationToken ct);

    /// <summary>
    /// Чинна (остання) версія шаблону в проєкті — для НОВИХ періодів: <c>ProjectTemplate.CurrentTemplateVersionId</c> пари,
    /// далі <c>Project.TemplateVersionId</c>, якщо вона цього шаблону; <c>null</c> — проєкту (чи шаблону в ньому) немає.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">Шаблон; <c>null</c> — основний шаблон проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> CurrentVersionAsync(int projectId, int? templateId, CancellationToken ct);

    /// <summary>Скидає кеш УСІХ шаблонів проєкту (після переносу версії / зміни шкали).</summary>
    /// <param name="projectId">Проєкт.</param>
    public void Invalidate(int projectId);
}
