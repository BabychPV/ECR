// src/Ecr.Application/Ports/ICellStore.cs

using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до комірок. Ховає фізичну модель зберігання: нормалізовану або
/// гібридну (D-21). Use-case про різницю не знає.
/// </summary>
public interface ICellStore
{
    /// <summary>
    /// Зріз таблиці за період. Порожні комірки <b>не повертаються</b> — клієнт
    /// бере <c>ColumnDef.DefaultValue</c> (ФВ-3.8).
    /// Бюджет: p95 &lt; 600 мс на 500×60 (tz/08 §8.2).
    /// </summary>
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, CancellationToken ct);

    /// <summary>
    /// Те саме, що <see cref="ReadSliceAsync(long, CancellationToken)"/>, коли
    /// період екземпляра викликачеві вже відомий.
    /// </summary>
    /// <remarks>
    /// ⚠ O3b (<c>WR-05</c>). Період — ключ партиції <c>doc.TableInstance</c>;
    /// без нього пошук екземпляра за <c>Id</c> читає всі партиції. Передавати
    /// треба період САМОГО екземпляра: з чужим результат порожній.
    /// </remarks>
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// ✎ perf-doc93: те саме, що <see cref="ReadSliceAsync(long, PeriodKey, CancellationToken)"/>, але лише комірки рядків
    /// <paramref name="rowIds"/> — перший екран великої таблиці (HSE401: 292 тис. комірок, ~1 с SQL на весь зріз).
    /// </summary>
    /// <remarks>Реалізація за замовчуванням читає весь зріз і фільтрує (тестові двійники); сховище БД фільтрує в SQL.</remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadSliceOfRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        var all = await ReadSliceAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);
        return [.. all.Where(c => rowIds.Contains(c.Address.TableRowId))];
    }

    /// <summary>
    /// Зрізи кількох таблиць ОДНИМ запитом; екземпляр без жодної непорожньої
    /// комірки в результат не потрапляє (шукай його ключ через
    /// <see cref="IReadOnlyDictionary{TKey,TValue}.TryGetValue"/>, а не
    /// індексатор).
    /// </summary>
    /// <remarks>
    /// ⛔ Q-165 (аудит фази 2, продуктивність). <see cref="ReadSliceAsync(long, CancellationToken)"/> у
    /// циклі по таблицях документа — це похід у базу на кожну з ~90 таблиць;
    /// сам метод-виклювач (<c>ValidateDocumentHandler</c>) вже документує
    /// бюджет 3с p95 на документ, у який ~90 запитів не вкладаються.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, CancellationToken ct);

    /// <summary>
    /// Те саме, що <see cref="ReadSlicesAsync(IReadOnlyList{long}, CancellationToken)"/>,
    /// коли всі екземпляри — одного відомого періоду (документо-період
    /// перерахунку).
    /// </summary>
    /// <remarks>
    /// ⚠ O3b (<c>WR-05</c>): екземпляр ІНШОГО періоду в результат не потрапляє.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Значення конкретних комірок.</summary>
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);

    /// <summary>
    /// ⚡ b31 issues-sql: те саме, що <see cref="ReadCellsAsync"/>, але адреси кількох періодів — ОДНИМ запитом (відповідь
    /// «за рік»: раніше — запит на період). Результат той самий.
    /// </summary>
    /// <remarks>Реалізація за замовчуванням — <see cref="ReadCellsAsync"/> (запит на період; тестові двійники).</remarks>
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsOfPeriodsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => ReadCellsAsync(addresses, ct);

    /// <summary>
    /// Застосовує набір змін однією транзакцією. Часткове застосування
    /// заборонене: або весь батч, або нічого (B04 §2.3).
    /// Бюджет: p95 &lt; 150 мс на 100 комірок.
    /// </summary>
    /// <returns>
    /// Нові версії «торкнутих» рядків: <c>TableRow.Id</c> → <c>RowVersion</c> у
    /// Base64 — ті самі, що зафіксує коміт (тригерів на <c>doc.TableRow</c>
    /// немає, а після «дотику» транзакція рядків не змінює).
    /// </returns>
    /// <remarks>
    /// ⚠ <c>WR-04</c> п. 4: версії повертаються з самих <c>UPDATE</c> «дотику»
    /// (<c>OUTPUT inserted.RowVersion</c>), тож викликачеві не треба
    /// перечитувати їх після коміту. Рядка, якого «дотик» не знайшов (зник
    /// паралельно), у результаті немає — викликач вирішує, чи дочитувати.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, string>> ApplyAsync(CellChangeSet changes, CancellationToken ct);

    /// <summary>
    /// Застосовує набори змін КІЛЬКОХ екземплярів одним пакетом — те саме, що
    /// <see cref="ApplyAsync"/> на кожен, але кожен крок (захоплення, видалення,
    /// <c>MERGE</c>, «дотик») один на весь пакет (P8, застосування імпорту книги).
    /// </summary>
    /// <returns>Екземпляр → нові версії його рядків (як у <see cref="ApplyAsync"/>).</returns>
    /// <remarks>
    /// ⚠ Екземпляри в пакеті — різні (інакше <see cref="ArgumentException"/>).
    ///
    /// ⚠ Транзакція — як у <see cref="ApplyAsync"/>: відкрита викликачем —
    /// приєднатися й не комітити (DAT-05 «усе або нічого» тримає він); немає —
    /// одна коротка власна на весь пакет.
    ///
    /// ⛔ Конфлікт версії — той самий <c>ECR-CELL-0409</c>, що дав би поштучний
    /// виклик на ПЕРШОМУ (у порядку входу) наборі з застарілими рядками:
    /// <see cref="CellChangeSet.StaleRowIdsDetail"/> — лише його рядки, а на
    /// пакеті з кількох екземплярів — ще й <c>tableInstanceId</c>.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> ApplyBatchAsync(
        IReadOnlyCollection<CellChangeSet> changes, CancellationToken ct);

    /// <summary>
    /// Обмежує очікування блокувань у відкритій транзакції запису комірок — до першого оператора,
    /// що може впертися в чуже блокування (стеля рядків, нові рядки).
    /// </summary>
    /// <param name="ct">Скасування.</param>
    /// <returns>Завдання.</returns>
    /// <remarks>
    /// ⛔ AN-106 (P1-01): без цього вставка нових рядків під ескальованим блокуванням переносу версії
    /// чекала весь <c>CommandTimeout</c> і закінчувалась 500. Вичерпане очікування — <c>409
    /// ECR-DOC-4091</c> (<c>err.ECR-DOC-4091.lockTimeout</c>). Поза транзакцією й у сховищ без SQL —
    /// нічого.
    /// </remarks>
    public Task LimitLockWaitAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Комірка з адресою і значенням.</summary>
public sealed record CellRecord(CellAddress Address, int TableDefId, CellValueData Value);

/// <summary>
/// Набір змін комірок в одній транзакції.
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="Upserts">Комірки для запису або оновлення.</param>
/// <param name="Deletes">Комірки для видалення (<c>"value": null</c>, R-B4).</param>
/// <param name="TouchedRowIds">Рядки, яким треба підняти <c>ModifiedAt</c> — інакше
/// <c>RowVersion</c> не зміниться і оптимістичне блокування тихо не працює (B04 §2.4).</param>
/// <param name="ChangedByUserId">Автор зміни (R-A2).</param>
/// <param name="IsLateEdit">Зміна в стані <c>Grace</c> або після <c>Reopen</c> (D-70).</param>
/// <param name="ExpectedRowVersions">
/// <c>TableRow.Id</c> → <c>RowVersion</c> у Base64, від якої відштовхується
/// автор батчу. Реалізація зобов'язана звірити версію <b>тим самим запитом</b>,
/// що й пише — див. нижче. <c>null</c> або порожньо = звіряти нічого.
/// </param>
/// <remarks>
/// ⛔ <paramref name="ExpectedRowVersions"/> заведено по сліду тихого
/// загубленого оновлення на сітці документа. До нього звірка <c>baseVersion</c>
/// жила ТІЛЬКИ в пам'яті C# (<c>PatchCellsHandler.EnsureNoVersionConflicts</c>)
/// і виконувалась ПОЗА транзакцією запису, а сам запис не ніс жодного предиката
/// на <c>RowVersion</c>. Між читанням версії й записом лишалося вікно, у яке
/// вміщався ВЕСЬ чужий батч: обидва аналітики діставали <c>200</c>, другий
/// мовчки затирав першого, і рядок аудиту стверджував перехід значення, якого
/// ніколи не було. Перевірка, відірвана від запису, не є перевіркою.
///
/// ⚠ <c>null</c> — це не «дозволено затирати», а «автор батчу версії не
/// заявляв»: так пише <c>RecalculationService</c>, чиє джерело істини — формули,
/// а не чиясь відкрита сітка. Робити звірку обов'язковою означало б вимагати
/// версію там, де її нема кому назвати.
/// </remarks>
public sealed record CellChangeSet(
    long TableInstanceId,
    IReadOnlyList<CellRecord> Upserts,
    IReadOnlyList<CellAddress> Deletes,
    IReadOnlyList<long> TouchedRowIds,
    int ChangedByUserId,
    bool IsLateEdit,
    IReadOnlyDictionary<long, string>? ExpectedRowVersions = null)
{
    /// <summary>
    /// Ключ у <c>Details</c> конфлікту: перелік <c>TableRow.Id</c>, чия версія
    /// змінилася між читанням і записом.
    /// </summary>
    /// <remarks>
    /// ⚠ Константа живе тут, а не в <c>Ecr.Infrastructure</c>: кидає конфлікт
    /// сховище, а перекладає його на <c>RowKey</c> прикладний шар, і залежність
    /// іде лише всередину. Рядковий літерал у двох місцях розійшовся б до
    /// першої правки одного з них.
    /// </remarks>
    public const string StaleRowIdsDetail = "staleRowIds";
}
