// src/Ecr.Application/Ports/IPermitTypeStore.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до типів дозволів, їхніх таблиць і надбудови над полями реєстрів (Permits, PM-03).
/// </summary>
/// <remarks>
/// ⚠ Окремий порт, а не метод <see cref="IRegistryStore"/>: ядро реєстрів про дозволи не знає і знати не має
/// (<c>RegistryDef</c> не розширюється). Типів дозволів десятки — це метадані, тож вибірки без сторінок.
/// </remarks>
public interface IPermitTypeStore
{
    /// <summary>Тип за кодом (відстежуваний); <c>null</c> — немає.</summary>
    /// <param name="code">Код типу.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<PermitTypeDef?> FindByCodeAsync(string code, CancellationToken ct);

    /// <summary>
    /// Locks the type until the end of the transaction and reads its version as it is stored now; <c>null</c> - there is no such type.
    /// Reading the type does not wait for this lock, changing it does.
    /// </summary>
    /// <param name="id">Type.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<byte[]?> LockRowVersionAsync(int id, CancellationToken ct);

    /// <summary>
    /// Усі типи, впорядковані за кодом, короткими знімками (без відстеження). ⚠ Текст чернетки не читається, якщо він
    /// більший за <c>PermitTypeLimits.ListDraftSummaryMaxChars</c> (PA2-S-01); повну сутність дає <see cref="FindByCodeAsync"/>.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitTypeSummary>> ListSummariesAsync(CancellationToken ct);

    /// <summary>Таблиці типу в порядку складу (відстежувані).</summary>
    /// <param name="permitTypeDefId">Тип.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitTypeTable>> ListTablesAsync(int permitTypeDefId, CancellationToken ct);

    /// <summary>Таблиці всіх типів (без відстеження) — для переліку типів одним запитом.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitTypeTable>> ListAllTablesAsync(CancellationToken ct);

    /// <summary>Надбудова над полями типу (відстежувана).</summary>
    /// <param name="permitTypeDefId">Тип.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<PermitFieldMeta>> ListFieldMetasAsync(int permitTypeDefId, CancellationToken ct);

    /// <summary>Ставить тип у чергу на вставку.</summary>
    /// <param name="type">Тип.</param>
    public void Add(PermitTypeDef type);

    /// <summary>Ставить таблицю типу в чергу на вставку.</summary>
    /// <param name="table">Таблиця.</param>
    public void Add(PermitTypeTable table);

    /// <summary>Ставить надбудову поля в чергу на вставку.</summary>
    /// <param name="meta">Надбудова.</param>
    public void Add(PermitFieldMeta meta);

    /// <summary>Прибирає надбудову поля.</summary>
    /// <param name="meta">Надбудова.</param>
    public void Remove(PermitFieldMeta meta);

    /// <summary>
    /// Ідентифікатори реєстрів, прихованих від загального переліку «Довідники»: шапки, таблиці типів і
    /// списки «лише для типу» (<c>ListScope = TypeOnly</c>).
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlySet<int>> ListHiddenRegistryIdsAsync(CancellationToken ct);

    /// <summary>
    /// Реєстри ШАПОК опублікованих типів дозволів - єдина підмножина прихованих реєстрів, яку можна обрати ціллю
    /// Lookup (<c>includePermitHeaders</c> переліку довідників).
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlySet<int>> ListPublishedHeaderRegistryIdsAsync(CancellationToken ct);

    /// <summary>
    /// Скільки живих записів у кожному з переданих реєстрів шапок (екземпляри дозволів); реєстр без записів
    /// у словнику відсутній.
    /// </summary>
    /// <param name="headerRegistryDefIds">Реєстри шапок.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<int, int>> CountPermitsAsync(IReadOnlyCollection<int> headerRegistryDefIds, CancellationToken ct);

    /// <summary>Published header fields in display order and how many permits (not deleted) have a value in each.</summary>
    /// <param name="headerRegistryDefId">Header registry of the type.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<Permits.Dto.PermitHeaderFieldUsageDto>> CountHeaderValuesAsync(int headerRegistryDefId, CancellationToken ct);

    /// <summary>
    /// Approved months of the streams whose permits are of this type, once per flag their rules use. The months stay locked until the end
    /// of the transaction, so none is approved in between.
    /// </summary>
    /// <param name="typeCode">Code of the permit type.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<PermitReportMonth>> LockApprovedReportMonthsAsync(string typeCode, CancellationToken ct);

    /// <summary>
    /// F432: the role of the actual end went to another field: the permits whose actual end is now earlier than their term end on it, with the rows
    /// of their keys. A term is never made longer.
    /// </summary>
    /// <param name="headerRegistryDefId">Header registry of the type.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many permits end earlier.</returns>
    public Task<int> EndOnActualEndAsync(int headerRegistryDefId, CancellationToken ct);

    /// <summary>Windows of the permits of this type as the stream reports read them now (<c>rpt.v_CalcSubjectPermitWindow</c>).</summary>
    /// <param name="typeCode">Code of the permit type.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<PermitReportWindow>> ReadReportWindowsAsync(string typeCode, CancellationToken ct);

    /// <summary>
    /// Прибирає ніколи не опублікований тип разом із реєстром шапки й порожніми реєстрами таблиць і списків.
    /// </summary>
    /// <param name="type">Тип у стані чернетки.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task RemoveDraftTypeAsync(PermitTypeDef type, CancellationToken ct);
}

/// <summary>An approved month of a calculation stream.</summary>
/// <param name="StreamCode">Code of the stream.</param>
/// <param name="PeriodKey">Month (YYYYMM).</param>
/// <param name="FlagField">Flag of the permits a rule of the stream uses.</param>
public sealed record PermitReportMonth(string StreamCode, int PeriodKey, string FlagField);

/// <summary>Days a permit is responsible for in the reports of the streams that use the flag.</summary>
/// <param name="FlagField">Flag of the permits.</param>
/// <param name="PermitId">Permit.</param>
/// <param name="PermitNumber">Number the report shows.</param>
/// <param name="ValidFrom">First day.</param>
/// <param name="ValidTo">First day after the window.</param>
public sealed record PermitReportWindow(string FlagField, long PermitId, string? PermitNumber, DateOnly ValidFrom, DateOnly ValidTo);
