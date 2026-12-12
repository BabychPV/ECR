// src/Ecr.Application/Ports/ISourceDocumentValues.cs
using Ecr.Expressions.Binding;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ hse400-direct-ref P1 (людина 30.11, P-1130-HSE400-DIRECT / -PROJ): значення документа-джерела (HSE400) ПРОЄКТУ
/// документа, що рахується, — для <c>DOCVALUE</c> у формулах шаблонів і скриптах методологій.
/// </summary>
/// <remarks>
/// ⛔ Проєкт — явний аргумент: читач фільтрує документи шаблону за проєктом ДО вибору документа року (AC-10, мутація
/// AC-13: без фільтра проєкт 2027 читав би HSE400 іншого проєкту). Документ проєкту золотих тестів (<c>HSE400_GOLD</c>)
/// джерелом не є ніколи.
/// </remarks>
public interface ISourceDocumentValues
{
    /// <summary>Проєкт документа; <c>null</c> — документа немає.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> ProjectOfDocumentAsync(long documentId, CancellationToken ct);

    /// <summary>Значення документа шаблону <paramref name="templateCode"/> проєкту за рік.</summary>
    /// <param name="projectId">Проєкт документа, що рахується.</param>
    /// <param name="templateCode">Шаблон-джерело (літерал першого аргументу <c>DOCVALUE</c>).</param>
    /// <param name="year">Рік періоду, що рахується.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>null</c> — у проєкті немає документа цього шаблону за рік («немає даних», AC-4).</returns>
    public Task<SourceDocumentData?> GetAsync(int projectId, string templateCode, int year, CancellationToken ct);

    /// <summary>
    /// ✎ огляд #1111 №1: остання зміна документа шаблону <paramref name="templateCode"/> проєкту за рік (рядки таблиць і сам
    /// документ, UTC) — для періодів розрахунків-суб'єктів зі штампом старого формату («змінено після прогону?»).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateCode">Шаблон-джерело.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>null</c> — документа немає або момент невідомий.</returns>
    public Task<DateTime?> LastChangedAtAsync(int projectId, string templateCode, int year, CancellationToken ct)
        => Task.FromResult<DateTime?>(null);

    /// <summary>
    /// ✎ fx-calc-subject-approve-trigger (AC-1): ЗАТВЕРДЖЕНІ частини (таблиці оригіналу аркушів) документа шаблону
    /// <paramref name="templateCode"/> проєкту за рік — місяць, частина і момент затвердження — для штампа періоду
    /// розрахунку-суб'єкта («на якому затвердженні пораховано?»). Місяці — за періодом-власником (річний затверджує всі 12).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateCode">Шаблон-джерело.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Затверджені частини; порожньо — нічого не затверджено.</returns>
    public Task<IReadOnlyList<SourceApprovedPart>> ApprovedPartsAsync(int projectId, string templateCode, int year, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SourceApprovedPart>>([]);

    /// <summary>
    /// ✎ AZ-1: документи шаблону <paramref name="templateCode"/> проєкту з екземплярами оригіналу за рік — надмножина
    /// документа, який вибере <see cref="GetAsync"/>; для перевірки доступу читача ДО читання значень (перегляд скрипта).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateCode">Шаблон-джерело.</param>
    /// <param name="year">Рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Документи; <c>null</c> — читач їх назвати не вміє (викликач відмовляє, а не пропускає).</returns>
    public Task<IReadOnlyList<long>?> SourceDocumentIdsAsync(int projectId, string templateCode, int year, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<long>?>(null);

    /// <summary>Шаблони-джерела (один документ на проєкт) з таблицями й рядками поточної версії — редактор і перевірка.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<SourceTemplateShape>> ListSourceTemplatesAsync(CancellationToken ct);
}

/// <summary>Значення документа-джерела проєкту за рік.</summary>
/// <param name="Values">(місяць, таблиця, рядок) → значення.</param>
public sealed record SourceDocumentData(IReadOnlyList<SourceDocumentValue> Values);

/// <summary>✎ fx-calc-subject-approve-trigger: затверджена частина документа-джерела за місяць.</summary>
/// <param name="Month">Місяць 1..12.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="PartId">Частина (таблиця шаблону).</param>
/// <param name="ApprovedAt">Момент затвердження (UTC); <c>null</c> — невідомо.</param>
public sealed record SourceApprovedPart(int Month, long DocumentId, int PartId, DateTime? ApprovedAt);

/// <summary>Одне значення документа-джерела.</summary>
/// <param name="Month">Місяць, 1..12.</param>
/// <param name="Table">Таблиця (потік HSE400).</param>
/// <param name="Row">Показник (канонічне ім'я складу, як у <c>LAND_HSE400_COMPOSITION.INDICATOR</c>).</param>
/// <param name="Value">Значення.</param>
public sealed record SourceDocumentValue(int Month, string Table, string Row, decimal Value);
