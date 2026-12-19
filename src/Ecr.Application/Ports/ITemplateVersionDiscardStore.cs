// src/Ecr.Application/Ports/ITemplateVersionDiscardStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// Відкидання (видалення) версії-чернетки шаблону разом з її структурою.
/// </summary>
/// <remarks>
/// Окремий порт за зразком <see cref="IMethodologyVersionDeletionStore"/>. Усі три методи
/// викликаються в ОДНІЙ транзакції: версія читається під блокуванням, тож паралельна
/// публікація чи клон не проскочать між перевіркою й видаленням.
/// </remarks>
public interface ITemplateVersionDiscardStore
{
    /// <summary>Версія під <c>UPDLOCK, HOLDLOCK</c> (без структури).</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>null</c>, якщо версії немає.</returns>
    public Task<TemplateVersion?> LockAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Що поза конфігурацією версії на неї посилається (проєкти, документи, мапінги, клони…).
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Вид використання → кількість; порожньо — версію можна відкинути.</returns>
    public Task<IReadOnlyDictionary<string, int>> FindUsagesAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-pi-binding-next: «сирі» мапінги, які <see cref="DeleteAsync"/> видалить разом із прив'язками версії (якір
    /// збору лише її прив'язок), — під <c>XLOCK, HOLDLOCK</c> до коміту: нова прив'язка іншої версії на них не проскочить
    /// між перевіркою зібраних даних і видаленням, і журнал пише рівно те, що зникло.
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Мапінги (без відстеження).</returns>
    public Task<IReadOnlyList<EntityFieldMap>> LockOwnedFieldMapsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ integ-pi-binding-next (рішення людини «роби як краще і логічне»): мапінги <paramref name="fieldMapIds"/>, за якими
    /// вже зібрано точки PI, переносяться на колонку версії-джерела клону — ту, що має той самий код (аркуш, таблиця,
    /// колонка) і ту саму одиницю. Одним запитом на всі мапінги; тег, одиниці й точки не змінюються. Якщо хоч один мапінг
    /// не має рівно однієї такої колонки — НІЧОГО не змінюється, а результат називає ці мапінги.
    /// </summary>
    /// <param name="templateVersionId">Чернетка, що відкидається.</param>
    /// <param name="sourceVersionId">Версія, з якої її клоновано; <c>null</c> — переносити нікуди.</param>
    /// <param name="fieldMapIds">Мапінги чернетки із зібраними точками (уже під XLOCK).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Перенесені (лише якщо невідповідних немає) і невідповідні мапінги.</returns>
    public Task<FieldMapRepointResult> RepointFieldMapsToSourceAsync(
        int templateVersionId, int? sourceVersionId, IReadOnlyCollection<int> fieldMapIds, CancellationToken ct);

    /// <summary>Видаляє версію і всю її структуру (<c>cfg.*</c>, ресурсні гранти).</summary>
    /// <param name="templateVersionId">Версія, яку дозволив домен.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Таблиця → скільки рядків видалено.</returns>
    public Task<IReadOnlyDictionary<string, int>> DeleteAsync(int templateVersionId, CancellationToken ct);
}

/// <summary>Мапінг, перенесений на колонку версії-джерела.</summary>
/// <param name="FieldMapId">Мапінг.</param>
/// <param name="OldColumnDefId">Колонка чернетки.</param>
/// <param name="NewColumnDefId">Колонка версії-джерела з тим самим кодом і одиницею.</param>
public sealed record RepointedFieldMap(int FieldMapId, int OldColumnDefId, int NewColumnDefId);

/// <summary>Результат <see cref="ITemplateVersionDiscardStore.RepointFieldMapsToSourceAsync"/>.</summary>
/// <param name="Repointed">Перенесені мапінги (порожньо, якщо є невідповідні).</param>
/// <param name="Unmatched">Мапінг → код колонки чернетки, для якої у версії-джерелі немає рівно однієї відповідної.</param>
public sealed record FieldMapRepointResult(
    IReadOnlyList<RepointedFieldMap> Repointed, IReadOnlyList<(int FieldMapId, string ColumnCode)> Unmatched);
