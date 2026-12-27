using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Нормалізоване сховище комірок — **базова модель** (D-21).
/// </summary>
/// <remarks>
/// Бюджет: <c>ReadSliceAsync</c> — p95 &lt; 600 мс на 500×60,
/// <c>ApplyAsync</c> — p95 &lt; 150 мс на 100 комірок (tz/08 §8.2).
/// Ці числа і є критерієм гейта Етапу 0: якщо не проходить після індексів і
/// стиснення — вибірково по таблицях вмикається гібрид, а не глобально.
/// </remarks>
public sealed class NormalizedCellStore(EcrDbContext db, ArchiveAwareCellReader? archive = null) : ICellStore
{
    // ⚠ F-13. `archive` необов'язковий — той самий компроміс, що й у
    // `RowStore` (див. коментар там): десятки тестів конструюють
    // `NormalizedCellStore(db)` одним аргументом поза списком файлів цього
    // фіксу. `null` вимикає архівний фолбек, не ламає виклик.
    /// <summary>
    /// Скільки адрес іде в один запит там, де кожна несе власні параметри.
    /// </summary>
    /// <remarks>
    /// Обмеження не з голови: SQL Server приймає максимум 2100 параметрів на
    /// запит. Лишилися три такі місця — <see cref="ClaimRowsAsync"/> (2 на
    /// рядок), <see cref="DeleteAsync"/> (3 на комірку) і
    /// <see cref="TouchRowsAsync"/> (1 на рядок); 100 × 3 = 300, із запасом.
    ///
    /// ⚠ Раніше константа звалася <c>MergeChunkSize</c> і стосувалася
    /// насамперед <c>MERGE</c>. Після <c>WR-02</c> це неправда: батч значень
    /// їде ОДНИМ табличним параметром будь-якого розміру
    /// (<see cref="UpsertAsync"/>), і чанкування його не стосується. Ім'я
    /// перейменоване разом зі зміною, бо константа з брехливим іменем
    /// переживає будь-який коментар.
    /// </remarks>
    private const int ParameterChunkSize = 100;

    /// <summary>
    /// PSS-05: найбільше рядків одного оператора запису в <c>doc.CellValue</c> / <c>aud.CellChange</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Профілактика ескалації блокувань: SQL Server пробує замінити рядкові/сторінкові замки таблицею
    /// при ≈5000 замків ОДНОГО оператора (<c>LOCK_ESCALATION = TABLE</c>), а таблична блокування в
    /// типовий момент тиші зупиняє ВСІХ письменників (409 <c>ECR-DOC-4091</c> через 15 с). Ліміт нижче порогу
    /// тримає кожен оператор поза ескалацією; транзакція ЗАЛИШАЄТЬСЯ тією самою — чанки комітяться чи
    /// відкочуються разом. Послідовність чанків зберігає порядок замків AN-139 (вхід уже впорядкований).
    /// Не покладатися на <c>LOCK_ESCALATION = AUTO</c>: усе змагання — в одній партиції.
    /// </remarks>
    internal const int CellWriteChunkSize = 4000;

    /// <summary>
    /// Форма <c>doc.CellValueTvp</c> — колонка в колонку зі скриптом
    /// <c>15-cell-tvp.sql</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>WR-02</c>. Типи мусять збігатися з типами стовпців точно, інакше
    /// SQL Server ставить неявну конверсію і план знову залежить від того, що
    /// приїхало — тобто зникає рівно те, заради чого табличний параметр і
    /// заводили. Числа ті самі, що в <see cref="NumericPrecision"/>,
    /// <see cref="NumericScale"/> і <see cref="DateScale"/>, і походять із
    /// <c>CellValueConfiguration.cs:40-42</c>.
    ///
    /// ⛔ <c>ValueString</c> — <c>nvarchar(max)</c>, хоча стовпець
    /// <c>nvarchar(1000)</c>. Причина та сама, що вела до <c>Size = -1</c> у
    /// параметрі рядка до <c>WR-02</c>, і вона важить більше за точність типу:
    /// <see cref="SqlMetaData"/> з
    /// оголошеною довжиною ОБРІЗАЄ довше значення на клієнті (його
    /// <c>Adjust</c> робить це мовчки), тобто <c>DAT-03</c> повернувся б через
    /// іншу двері. Межу тримає стовпець: задовге значення доїжджає до СУБД і
    /// падає помилкою усічення — гучно, як і має.
    ///
    /// ⚠ Масив статичний і спільний на всі виклики: <see cref="SqlMetaData"/>
    /// незмінний, а будувати дванадцять описів на кожен батч на шляху з
    /// бюджетом p95 150 мс — марна робота.
    /// </remarks>
    private static readonly SqlMetaData[] CellTvpShape =
    [
        new("PeriodKey", SqlDbType.Int),
        new("TableRowId", SqlDbType.BigInt),
        new("ColumnDefId", SqlDbType.Int),
        new("TableDefId", SqlDbType.Int),
        new("ValueString", SqlDbType.NVarChar, SqlMetaData.Max),
        new("ValueNumeric", SqlDbType.Decimal, NumericPrecision, NumericScale),
        new("ValueDate", SqlDbType.DateTime2, 0, DateScale),
        new("ValueBool", SqlDbType.Bit),
        new("ValueRegistryEntryId", SqlDbType.Int),
        new("ValueUnitId", SqlDbType.Int),
        new("IsCalculated", SqlDbType.Bit),
        new("IsEmpty", SqlDbType.Bit),
    ];

    /// <summary>Ім'я табличного типу в СУБД.</summary>
    private const string CellTvpTypeName = "doc.CellValueTvp";

    /// <summary>Точність <c>doc.CellValue.ValueNumeric</c> — <c>decimal(34,16)</c>.</summary>
    /// <remarks>
    /// ⛔ <c>WR-01</c>. Без явних <c>Precision</c>/<c>Scale</c>
    /// <c>Microsoft.Data.SqlClient</c> виводить їх ЗІ ЗНАЧЕННЯ: <c>1m</c> їде як
    /// <c>decimal(1,0)</c>, <c>1.25m</c> — як <c>decimal(3,2)</c>, <c>0.0001m</c>
    /// — як <c>decimal(5,4)</c>. Сигнатура запиту, а з нею й ключ кешу планів,
    /// змінюється від САМИХ ЧИСЕЛ, тож кожен батч із новим масштабом компілює
    /// власний план. Виміряно лінійкою <c>MS-01</c> (§3.2): 20 <c>PATCH</c> із
    /// різним масштабом → <b>21 план</b> <c>MERGE doc.CellValue</c> у кеші.
    ///
    /// ⚠ Числа взяті з <c>CellValueConfiguration.cs:41</c>
    /// (<c>HasPrecision(34, 16)</c>), а не «з голови»: параметр вужчий за
    /// стовпець округлював би значення на клієнті ще до відправки — рівно та
    /// вада класу <c>DAT-03</c>, тільки для чисел.
    ///
    /// ⚠ 34, а не 28 (<c>D-148</c>, 2026-09-21). Precision 28 при масштабі 16
    /// лишає лише <b>12</b> цілих розрядів, а каталог одиниць має множник
    /// <c>MWh → 3 600 000 000</c> (база — джоуль), тобто вже 278 МВт·год
    /// упираються в межу: <c>decimal(28,16)</c> відмовляє такому значенню
    /// «Arithmetic overflow» (виміряно). 34 дає 18 цілих розрядів.
    /// </remarks>
    private const byte NumericPrecision = 34;

    /// <summary>
    /// Масштаб <c>doc.CellValue.ValueNumeric</c> — шістнадцять знаків
    /// (<c>D-148</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Мусить збігатися зі стовпцем і з <c>doc.CellValueTvp</c>
    /// (<c>15-cell-tvp.sql</c>) ТОЧНО. Менше значення тут не падає нічим:
    /// <c>SqlMetaData.Adjust</c> округлює на КЛІЄНТІ, тобто СУБД отримує вже
    /// огризок і чесно його зберігає. Саме тому всі три числа переводяться
    /// одним комітом, а не «по черзі, як зручно».
    /// </remarks>
    private const byte NumericScale = 16;

    /// <summary>Масштаб <c>doc.CellValue.ValueDate</c> — <c>datetime2(3)</c>.</summary>
    /// <remarks>
    /// ⚠ На відміну від <see cref="NumericScale"/>, у кеші планів це НЕ
    /// змінює нічого, і сказати інакше було б неправдою: виміряно окремим
    /// тестом (<c>WritePathPlanCacheTests</c>, «різняться лише датою») — двадцять
    /// записів із двадцятьма різними датами давали ОДИН план і до цієї правки.
    /// <c>SqlClient</c> для <c>DateTime2</c> без явного масштабу бере сталий
    /// типовий (7), а не виводить його зі значення.
    ///
    /// ⛔ Причина масштабу інша, і без нього <c>WR-06</c> тихо не працював би
    /// на живих даних. Стовпець <c>datetime2(3)</c>
    /// (<c>CellValueConfiguration.cs:42</c>) зберігає значення, округлене до
    /// мілісекунд, а параметр масштабу 7 везе ще й «хвіст» тиків
    /// (<c>DateTime.UtcNow</c> його завжди має). Порівняння «збережене проти
    /// надісланого» тоді не збігається НІКОЛИ, і умовний <c>MERGE</c>
    /// переписував би дату на кожному записі — тобто робив би рівно те, проти
    /// чого його ставили, і виглядав би при цьому справним.
    /// </remarks>
    private const byte DateScale = 3;

    /// <summary>
    /// Двійкове порівняння рядків у предикаті <c>WR-06</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього <c>WR-06</c> був би ТИХИМ ЗАГУБЛЕНИМ ОНОВЛЕННЯМ, а не
    /// оптимізацією. Порівняння в <c>EXCEPT</c> іде в колації стовпця, а вона
    /// тут <c>Latin1_General_100_CI_AS_SC</c> — <b>регістронечутлива</b>
    /// (перевірено запитом до розгорнутої бази, а не з документації). Тобто
    /// правка «київ» → «Київ» вважалася б «нічого не змінилося», комірка
    /// лишалася б зі старим значенням, а рядок аудиту стверджував би перехід,
    /// якого не сталося. Рівно той клас дефекту, проти якого писався
    /// <c>ClaimRowsAsync</c>, тільки зайшов би з іншого боку.
    ///
    /// ⚠ <c>DATALENGTH</c> поруч із колацією — не перестраховка: кінцеві
    /// пробіли ігноруються при порівнянні <c>nvarchar</c> у <b>будь-якій</b>
    /// колації, зокрема двійковій (перевірено: <c>N'a' = N'a '</c> під
    /// <c>Latin1_General_BIN2</c> — істина). Довжина в байтах ловить саме цю
    /// різницю і більше нічого.
    ///
    /// ⛔ Чому не <c>CAST(… AS varbinary(2000))</c>, що виглядало б простіше:
    /// значення довше за стовпець тихо обрізалося б у самому порівнянні, воно
    /// збіглося б зі старим, <c>UPDATE</c> не виконався б — і помилка усічення
    /// <c>DAT-03</c> (другий рубіж, <c>CellStoreTests</c>) перестала б
    /// виникати. Оптимізація, що знімає захист, коштує дорожче за те, що
    /// економить.
    /// </remarks>
    private const string ExactCollation = "Latin1_General_BIN2";

    /// <summary>
    /// Скільки рядків <c>doc.CellValue</c> змінив <c>MERGE</c> останнього
    /// <see cref="ApplyAsync"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Це ДІАГНОСТИКА, а не частина порту <c>ICellStore</c>: число потрібне
    /// рівно для того, щоб <c>WR-06</c> можна було довести прямо — повторний
    /// запис тих самих значень мусить дати <b>0</b>, а не «тест не впав».
    /// Значення — те саме <c>@@ROWCOUNT</c>, яке повертає
    /// <c>ExecuteNonQuery</c> бойового запиту, а не окремий підрахунок збоку:
    /// лічильник, що рахує НЕ ТЕ, що виконується, доказом не є.
    ///
    /// ⚠ Стан на екземплярі, тому число дійсне лише доти, доки цей самий
    /// екземпляр не викликали вдруге. <c>ApplyAsync</c> не реентерабельний і
    /// без цього.
    /// </remarks>
    public int LastUpsertRowsAffected { get; private set; }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ O3b (<c>WR-05</c>). Період викликачеві невідомий, тож екземпляр
    /// шукається через <see cref="RowStore.TableInstancesByIdQuery"/> — seek на
    /// кожну партицію замість скану <c>UQ_TableInstance</c> по всіх
    /// (<c>EcrPerfI2</c>: 61 читання <c>doc.TableInstance</c> замість 1 984,
    /// ЦП 7 мс замість 101). Той запит не бачить екземпляра, чийого періоду
    /// немає в <c>doc.Period</c>; щоб зріз від цього не спорожнів, порожній
    /// результат перевіряється ще одним seek'ом, і лише коли екземпляра там
    /// немає — колишнім запитом без ключа. Непорожній зріз, як і раніше, — ОДИН
    /// запит.
    /// </remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, CancellationToken ct)
    {
        IReadOnlyCollection<long> ids = [tableInstanceId];

        var rows = await SliceRowsAsync(RowStore.TableInstancesByIdQuery(db, ids, TablesByKey()), byInstance: false, ct)
            .ConfigureAwait(false);

        if (rows.Cells.Count == 0
            && !await RowStore.TableInstancesByIdQuery(db, ids).AnyAsync(ct).ConfigureAwait(false))
        {
            // Екземпляра немає серед періодів `doc.Period` — або його немає
            // взагалі (архів, неіснуючий Id), або його період без рядка
            // періоду. Колишній запит без ключа розрізняє ці випадки так само,
            // як до O3b.
            rows = await SliceRowsAsync(
                    db.TableInstances.AsNoTracking().Where(t => t.Id == tableInstanceId), byInstance: false, ct)
                .ConfigureAwait(false);
        }

        return FormulaOverlay.Apply(tableInstanceId, await SliceOrArchiveAsync(tableInstanceId, rows, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ O3b: рівність за обома стовпцями ключа партиції
    /// (<see cref="RowStore.TableInstancesInPeriodQuery"/>) — один seek в одній
    /// партиції (<c>EcrPerfI2</c>: 2 читання замість 1 984, ЦП 6 мс замість 101).
    /// </remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadSliceAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
    {
        var rows = await SliceRowsAsync(
                RowStore.TableInstancesInPeriodQuery(db, [tableInstanceId], periodKey, TablesByKey()), byInstance: false, ct)
            .ConfigureAwait(false);

        return FormulaOverlay.Apply(tableInstanceId, await SliceOrArchiveAsync(tableInstanceId, rows, ct).ConfigureAwait(false), periodKey: periodKey.Value);
    }

    /// <inheritdoc />
    /// <remarks>✎ perf-doc93: той самий запит, що й увесь зріз, з фільтром рядків у SQL (OPENJSON-параметр).</remarks>
    public async Task<IReadOnlyList<CellRecord>> ReadSliceOfRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        if (rowIds.Count == 0)
        {
            return [];
        }

        long[] ids = [.. rowIds];
        var rows = await SliceRowsAsync(
                SliceQuery(RowStore.TableInstancesInPeriodQuery(db, [tableInstanceId], periodKey), db.TableRows)
                    .Where(r => ids.Contains(r.TableRowId)),
                byInstance: false,
                ct)
            .ConfigureAwait(false);

        // Архів (гаряча вибірка порожня чи частина року) — той самий вибір джерела, що й для всього зрізу, лише цих рядків.
        var cells = FormulaOverlay.Apply(tableInstanceId, await SliceOrArchiveAsync(tableInstanceId, rows, ct, ids).ConfigureAwait(false), rowIds, periodKey.Value);
        return [.. cells.Where(c => rowIds.Contains(c.Address.TableRowId))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ O3b: цей пакет лишився БЕЗ ключа партиції навмисно. Заміряно на
    /// <c>EcrPerfI2</c> (90 екземплярів документо-періоду):
    /// <see cref="RowStore.TableInstancesByIdQuery"/> дає 24 × 90 seek'ів —
    /// 4 321 читання <c>doc.TableInstance</c> і ~700 мс ЦП проти 1 984 і ~440 мс
    /// скану. Викликач, що знає період, бере перевантаження з
    /// <see cref="PeriodKey"/> (181 читання, ~220 мс).
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        if (tableInstanceIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<CellRecord>>();
        }

        // The join hint also keeps the order as it is written: the asked tables, then their rows, then the cells (TablesByKey says why).
        var rows = await SliceRowsAsync(
                SliceQuery(
                    db.TableInstances.FromSqlRaw(
                        "SELECT y.* FROM (SELECT DISTINCT CAST(j.[value] AS bigint) AS Id FROM OPENJSON({0}) AS j) AS a INNER HASH JOIN doc.TableInstance AS y ON y.Id = a.Id",
                        System.Text.Json.JsonSerializer.Serialize(tableInstanceIds)),
                    RowsOfTheTables()),
                byInstance: true, ct)
            .ConfigureAwait(false);

        return FormulaOverlay.Apply(tableInstanceIds, await SlicesOrArchiveAsync(tableInstanceIds, rows, ct).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        if (tableInstanceIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<CellRecord>>();
        }

        var rows = await SliceRowsAsync(
                RowStore.TableInstancesInPeriodQuery(db, tableInstanceIds, periodKey, TablesByKey()), byInstance: true, ct)
            .ConfigureAwait(false);

        return FormulaOverlay.Apply(tableInstanceIds, await SlicesOrArchiveAsync(tableInstanceIds, rows, ct).ConfigureAwait(false), periodKey.Value);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> ReadSlicesOfRowsAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, IReadOnlySet<long> rowIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        ArgumentNullException.ThrowIfNull(rowIds);
        if (tableInstanceIds.Count == 0 || rowIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<CellRecord>>();
        }

        long[] ids = [.. rowIds];
        var rows = await SliceRowsAsync(
                SliceQuery(RowStore.TableInstancesInPeriodQuery(db, tableInstanceIds, periodKey), db.TableRows).Where(r => ids.Contains(r.TableRowId)),
                byInstance: true,
                ct)
            .ConfigureAwait(false);

        // The layer and the archive know no filter of rows here; it is applied to what they give.
        var slices = FormulaOverlay.Apply(tableInstanceIds, await SlicesOrArchiveAsync(tableInstanceIds, rows, ct).ConfigureAwait(false), periodKey.Value);
        return slices.ToDictionary(t => t.Key, t => (IReadOnlyList<CellRecord>)[.. t.Value.Where(c => rowIds.Contains(c.Address.TableRowId))]);
    }

    /// <summary>
    /// Непорожні комірки невидалених рядків заданих екземплярів — ОДИН запит.
    /// </summary>
    /// <remarks>
    /// TableInstance приєднаний не заради своїх полів, а заради PeriodKey: він
    /// дає оптимізатору кореляцію, за якою відсікаються партиції
    /// <c>doc.TableRow</c>/<c>doc.CellValue</c>. Партицію самого
    /// <c>doc.TableInstance</c> відсікає лише предикат у
    /// <paramref name="instances"/> — тому його вибирає викликач.
    ///
    /// ⚡ Перф зрізу (HSE401 на копії Land: 6 428 рядків, 292 тис. комірок). Матеріалізація EF
    /// (<c>ToListAsync</c> у проміжний <see cref="SliceRow"/>, потім <c>ToRecord</c> у другий список) коштувала
    /// ~0,25–0,3 с поверх самого читання і 169 МБ виділень на запит. Тепер:
    /// <list type="bullet">
    /// <item>SQL — ТОЙ САМИЙ: текст і параметри бере сам EF із того самого LINQ
    /// (<see cref="RelationalQueryableExtensions.CreateDbCommand"/>), тож план, кеш планів і порядок рядків незмінні;</item>
    /// <item>виконання — тим самим конвеєром EF (<see cref="IRelationalCommand"/>): перехоплювачі, журнал
    /// <c>CommandExecuted</c>, лічильники звернень і стратегія повторів бачать команду, як і раніше;</item>
    /// <item>рядки читаються з <see cref="DbDataReader"/> одразу в <see cref="CellRecord"/> — без проміжного об'єкта
    /// на комірку і без упаковки значень.</item>
    /// </list>
    /// </remarks>
    private Task<SliceRead> SliceRowsAsync(
        IQueryable<Domain.Entities.Documents.TableInstance> instances, bool byInstance, CancellationToken ct)
        => SliceRowsAsync(SliceQuery(instances, RowsOfTheTables(), CellsOfTheRows()), byInstance, ct);

    private Task<SliceRead> SliceRowsAsync(IQueryable<SliceRow> query, bool byInstance, CancellationToken ct)
    {
        string text;
        DbParameter[] parameters;

        // ⚠ Команда-зразок лише віддає текст і параметри; виконує її конвеєр EF нижче. Параметри від'єднуються, бо
        // один DbParameter не може належати двом колекціям команд.
        using (var probe = query.CreateDbCommand())
        {
            text = probe.CommandText;
            parameters = [.. probe.Parameters.Cast<DbParameter>()];
            probe.Parameters.Clear();
        }

        return ReadSliceCommandAsync(db, text, parameters, CommandSource.LinqQuery, byInstance, ct);
    }

    /// <summary>
    /// Runs one cell query through the EF pipeline and maps its rows as they come: the hot slice and the archived one
    /// (<see cref="ArchiveAwareCellReader"/>) share the mapping, so their contents cannot drift apart.
    /// </summary>
    /// <param name="db">Context whose connection, interceptors and retry strategy are used.</param>
    /// <param name="text">Query with the columns of <see cref="SliceColumns"/>, in that order.</param>
    /// <param name="parameters">Parameters of the query, not attached to another command.</param>
    /// <param name="source">Where the command comes from, for the EF log.</param>
    /// <param name="byInstance">Group the cells by table instance.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<SliceRead> ReadSliceCommandAsync(
        EcrDbContext db, string text, IReadOnlyList<DbParameter> parameters, CommandSource source, bool byInstance,
        CancellationToken ct)
    {
        var command = SliceCommand(db, text, parameters, out var parameterValues);
        var connection = db.GetService<IRelationalConnection>();
        var logger = db.GetService<IRelationalCommandDiagnosticsLogger>();

        // ⚠ Стратегія повторів — та сама, що в запиту EF: виконання (не читання рядків) обгорнуте нею.
        var reader = await db.Database.CreateExecutionStrategy().ExecuteAsync(
                (command, parameterValues, connection, logger, db, source),
                static (_, s, token) => s.command.ExecuteReaderAsync(
                    new RelationalCommandParameterObject(
                        s.connection, s.parameterValues, null, s.db, s.logger, s.source),
                    token),
                null,
                ct)
            .ConfigureAwait(false);

        await using (reader.ConfigureAwait(false))
        {
            return await ReadSliceRowsAsync(reader, byInstance, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The slice command: the text and the parameters as given.</summary>
    private static IRelationalCommand SliceCommand(
        EcrDbContext db, string text, IReadOnlyList<DbParameter> parameters,
        out IReadOnlyDictionary<string, object?> parameterValues)
    {
        var builder = db.GetService<IRelationalCommandBuilderFactory>().Create().Append(text);
        var values = new Dictionary<string, object?>(parameters.Count, StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            builder.AddRawParameter(parameter.ParameterName, parameter);
            values[parameter.ParameterName] = parameter;
        }

        parameterValues = values;
        return builder.Build();
    }

    /// <summary>Рядки зрізу з читача — одразу в <see cref="CellRecord"/>, порядок читача.</summary>
    /// <remarks>
    /// ⛔ Значення — ті самі, що давала матеріалізація EF: <c>decimal(34,16)</c> читається <c>GetDecimal</c> (масштаб
    /// 16 зберігається), <c>datetime2(3)</c> — <c>GetDateTime</c> (<see cref="DateTimeKind.Unspecified"/>, конвертера
    /// немає), <c>ValueRegistryEntryId</c> — <c>int</c> у сховищі, <c>long</c> у CLR (<c>HasConversion&lt;int?&gt;</c>);
    /// <c>NULL</c> — <c>null</c>, явна порожнеча — <c>IsEmpty</c>. Тримає <c>CellSliceReadFidelityTests</c>.
    /// </remarks>
    private static async Task<SliceRead> ReadSliceRowsAsync(
        RelationalDataReader relational, bool byInstance, CancellationToken ct)
    {
        var reader = relational.DbDataReader;
        EnsureSliceShape(reader);
        const int instanceOrdinal = 0;
        const int periodOrdinal = 1;
        const int rowOrdinal = 2;
        const int columnOrdinal = 3;
        const int tableOrdinal = 4;
        const int stringOrdinal = 5;
        const int numericOrdinal = 6;
        const int dateOrdinal = 7;
        const int boolOrdinal = 8;
        const int registryOrdinal = 9;
        const int unitOrdinal = 10;
        const int calculatedOrdinal = 11;
        const int emptyOrdinal = 12;

        var read = new SliceRead(byInstance);
        var lastPeriod = int.MinValue;
        long lastInstance = long.MinValue;
        List<CellRecord>? instanceCells = null;

        while (await relational.ReadAsync(ct).ConfigureAwait(false))
        {
            var period = reader.GetInt32(periodOrdinal);
            if (period != lastPeriod)
            {
                // Порядок першої появи — як у колишньому `Select(...).Distinct()`.
                lastPeriod = period;
                if (!read.Periods.Contains(period))
                {
                    read.Periods.Add(period);
                }
            }

            var cell = new CellRecord(
                new CellAddress(new PeriodKey(period), reader.GetInt64(rowOrdinal), reader.GetInt32(columnOrdinal)),
                reader.GetInt32(tableOrdinal),
                new CellValueData
                {
                    ValueString = reader.IsDBNull(stringOrdinal) ? null : reader.GetString(stringOrdinal),
                    ValueNumeric = reader.IsDBNull(numericOrdinal) ? null : reader.GetDecimal(numericOrdinal),
                    ValueDate = reader.IsDBNull(dateOrdinal) ? null : reader.GetDateTime(dateOrdinal),
                    ValueBool = reader.IsDBNull(boolOrdinal) ? null : reader.GetBoolean(boolOrdinal),
                    ValueRegistryEntryId = reader.IsDBNull(registryOrdinal) ? null : reader.GetInt32(registryOrdinal),
                    ValueUnitId = reader.IsDBNull(unitOrdinal) ? null : reader.GetInt32(unitOrdinal),
                    IsCalculated = reader.GetBoolean(calculatedOrdinal),
                    IsEmpty = reader.GetBoolean(emptyOrdinal),
                });

            if (read.ByInstance is not { } groups)
            {
                read.Cells.Add(cell);
                continue;
            }

            // Пакет: групи в порядку першої появи екземпляра, комірки групи — у порядку читача (як `GroupBy`).
            var instance = reader.GetInt64(instanceOrdinal);
            if (instance != lastInstance || instanceCells is null)
            {
                lastInstance = instance;
                if (!groups.TryGetValue(instance, out instanceCells))
                {
                    instanceCells = [];
                    groups[instance] = instanceCells;
                }
            }

            instanceCells.Add(cell);
            read.Count++;
        }

        return read;
    }

    /// <summary>
    /// Стовпці результату — у порядку членів <see cref="SliceRow"/>; ім'я — стовпця або члена (EF ставить псевдонім
    /// члена, коли запит екземплярів має підзапит, напр. <see cref="RowStore.TableInstancesByIdQuery"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Читання позиційне; якщо EF колись змінить порядок чи склад стовпців, тут гучна відмова, а не тихо
    /// переплутані слоти значень.
    /// </remarks>
    private static void EnsureSliceShape(DbDataReader reader)
    {
        if (reader.FieldCount != SliceColumns.Length)
        {
            throw new InvalidOperationException(
                $"Cell slice: expected {SliceColumns.Length} columns, got {reader.FieldCount}.");
        }

        for (var i = 0; i < SliceColumns.Length; i++)
        {
            var name = reader.GetName(i);
            if (!string.Equals(name, SliceColumns[i].Column, StringComparison.Ordinal)
                && !string.Equals(name, SliceColumns[i].Member, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Cell slice: column {i} is '{name}', expected '{SliceColumns[i].Column}'.");
            }
        }
    }

    /// <summary>Стовпці зрізу: ім'я в таблиці й ім'я члена <see cref="SliceRow"/> — у порядку проєкції.</summary>
    private static readonly (string Column, string Member)[] SliceColumns =
    [
        ("Id", nameof(SliceRow.TableInstanceId)),
        ("PeriodKey", nameof(SliceRow.PeriodKeyValue)),
        ("TableRowId", nameof(SliceRow.TableRowId)),
        ("ColumnDefId", nameof(SliceRow.ColumnDefId)),
        ("TableDefId", nameof(SliceRow.TableDefId)),
        ("ValueString", nameof(SliceRow.ValueString)),
        ("ValueNumeric", nameof(SliceRow.ValueNumeric)),
        ("ValueDate", nameof(SliceRow.ValueDate)),
        ("ValueBool", nameof(SliceRow.ValueBool)),
        ("ValueRegistryEntryId", nameof(SliceRow.ValueRegistryEntryId)),
        ("ValueUnitId", nameof(SliceRow.ValueUnitId)),
        ("IsCalculated", nameof(SliceRow.IsCalculated)),
        ("IsEmpty", nameof(SliceRow.IsEmpty)),
    ];

    /// <summary>The table instances, found by the asked ids first and never by the month alone.</summary>
    /// <remarks>
    /// ⛔ F260: the seek on <see cref="RowsOfTheTables"/> alone does not say WHICH tables come first. With a plan for small tables the server took every
    /// table of the month, looked up the rows of each and compared the ids last: 916 pages of <c>doc.TableRow</c> instead of 2 beside 400 tables. The seek
    /// on both columns needs the ids before it. With true statistics the cells and the rows cost the same as without the hint.
    /// </remarks>
    private IQueryable<Domain.Entities.Documents.TableInstance> TablesByKey()
        => db.TableInstances.FromSqlRaw("SELECT y.* FROM doc.TableInstance AS y WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))");

    /// <summary>The rows, found by their table and never by the month alone.</summary>
    /// <remarks>
    /// ⛔ F260: while the statistics take the table for small, or do not know a new month yet, the server read the rows of ALL documents of the month for
    /// each table, and kept that plan: 306 pages instead of 6 beside a few hundred documents, 655 beside 20,000 rows. With true statistics the plan is
    /// the same as without the hint, also for a table of 20,000 rows (365 pages both).
    /// </remarks>
    private IQueryable<Domain.Entities.Documents.TableRow> RowsOfTheTables()
        => db.TableRows.FromSqlRaw(
            "SELECT x.* FROM doc.TableRow AS x WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId))) WHERE x.IsDeleted = 0");

    /// <summary>The cells, found by their row and never by the month alone.</summary>
    /// <remarks>
    /// ⛔ F260: with a plan made for small tables the server began with the cells of ALL documents of the month and looked up the row of each: 60 pages
    /// instead of 13 beside a few dozen cells, and it keeps that plan while the month fills. With true statistics the plan is the same as without the hint,
    /// but for a very large table: 20,000 rows with 200,000 of the 600,000 cells of a month are 60,800 pages in 0.6 s instead of 2,100 in 0.9 s.
    /// </remarks>
    private IQueryable<Domain.Entities.Documents.CellValue> CellsOfTheRows()
        => db.CellValues.FromSqlRaw("SELECT z.* FROM doc.CellValue AS z WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))");

    /// <summary>Запит зрізу — форма, з якої EF будує SQL (<see cref="SliceCommand"/>).</summary>
    /// <param name="instances">The table instances.</param>
    /// <param name="rows">Where their rows are read: <see cref="RowsOfTheTables"/>, or all rows when the caller filters them by their ids.</param>
    /// <param name="cells">Where their cells are read: <see cref="CellsOfTheRows"/>; <c>null</c> - as the server chooses.</param>
    private IQueryable<SliceRow> SliceQuery(
        IQueryable<Domain.Entities.Documents.TableInstance> instances, IQueryable<Domain.Entities.Documents.TableRow> rows,
        IQueryable<Domain.Entities.Documents.CellValue>? cells = null)
        => from instance in instances
            join row in rows.AsNoTracking()
                on new { P = instance.PeriodKeyValue, I = instance.Id }
                equals new { P = row.PeriodKeyValue, I = row.TableInstanceId }
            join cell in (cells ?? db.CellValues).AsNoTracking()
                on new { P = row.PeriodKeyValue, R = row.Id }
                equals new { P = cell.PeriodKeyValue, R = cell.TableRowId }
            where !row.IsDeleted
            select new SliceRow
            {
                TableInstanceId = instance.Id,
                PeriodKeyValue = cell.PeriodKeyValue,
                TableRowId = cell.TableRowId,
                ColumnDefId = cell.ColumnDefId,
                TableDefId = cell.TableDefId,
                ValueString = cell.ValueString,
                ValueNumeric = cell.ValueNumeric,
                ValueDate = cell.ValueDate,
                ValueBool = cell.ValueBool,
                ValueRegistryEntryId = cell.ValueRegistryEntryId,
                ValueUnitId = cell.ValueUnitId,
                IsCalculated = cell.IsCalculated,
                IsEmpty = cell.IsEmpty,
            };

    private async Task<IReadOnlyList<CellRecord>> SliceOrArchiveAsync(
        long tableInstanceId, SliceRead rows, CancellationToken ct, IReadOnlyCollection<long>? rowIds = null)
    {
        if (rows.Count == 0 && archive is not null)
        {
            // ⚠ F-13. Гарячий джойн повернув нуль рядків — це і «зрізу
            // немає взагалі», і «період заархівований» (`arc.usp_ArchiveYear`
            // truncate'ить `doc.TableInstance`/`doc.TableRow`/`doc.CellValue`
            // разом, тож сам `TableInstance` теж зникає з гарячої схеми, і
            // подальший join у нього вже не потрапляє). Різницю видає лише
            // запит до `arc.*`.
            return await archive.ReadArchivedSliceAsync(tableInstanceId, ct, rowIds).ConfigureAwait(false);
        }

        // ⛔ V8-02 (Z6-01). Непорожня гаряча вибірка теж може бути лише частиною року: перерваний
        // КРОК 1 `arc.usp_RestoreYear` комітить пакети окремо, журнал лишає `Failed`, `arc.*` — цілим.
        // Тоді джерело — архів, як і обіцяє журнал прогонів (`ArchiveAwareCellReader.IsArchivedAsync`).
        // ⚠ Порожній архів (екземпляра там немає) — не привід сховати гарячі дані: тоді гаряча вибірка.
        if (rows.Count > 0 && archive is not null
            && (await archive.ArchivedOfHotInstancesAsync(
                    [tableInstanceId], rows.Periods, ct).ConfigureAwait(false))
                .Contains(tableInstanceId))
        {
            // The whole table, also for a page: "nothing there" has to mean that the archive does not hold the instance.
            var archived = await archive.ReadArchivedSliceAsync(tableInstanceId, ct).ConfigureAwait(false);
            if (archived.Count > 0)
            {
                return archived;
            }
        }

        // Порожніх комірок у базі не існує взагалі — клієнт бере
        // ColumnDef.DefaultValue (ФВ-3.8). Явна порожнеча — це рядок із
        // IsEmpty = 1, і він повертається (R-B4).
        return rows.Cells;
    }

    private async Task<IReadOnlyDictionary<long, IReadOnlyList<CellRecord>>> SlicesOrArchiveAsync(
        IReadOnlyList<long> tableInstanceIds, SliceRead rows, CancellationToken ct)
    {
        if (rows.Count == 0 && archive is not null)
        {
            // ⚠ F-13. Той самий слід архівації, що й у ReadSliceAsync поруч
            // — і той самий фолбек: перевіряємо ВСІ запитані екземпляри
            // разом, а не кожен окремо, бо порожній гарячий результат тут
            // типово означає «весь батч з одного документа/періоду».
            return await archive.ReadArchivedSlicesAsync(tableInstanceIds, ct).ConfigureAwait(false);
        }

        var hot = new Dictionary<long, IReadOnlyList<CellRecord>>(rows.ByInstance!.Count);
        foreach (var (id, cells) in rows.ByInstance)
        {
            hot[id] = cells;
        }

        if (archive is null)
        {
            return hot;
        }

        // ⛔ V8-02 (Z6-01). Той самий критерій, що в SliceOrArchiveAsync, — ОДНИМ запитом на пакет
        // (храповики звернень: кількість не росте з кількістю таблиць). Якщо за журналом рік в архіві,
        // з архіву читаються і ці екземпляри, і запитані без жодної гарячої комірки (перерваний КРОК 1
        // встиг повернути комірки лише частини таблиць). Порожня архівна відповідь гарячих даних не ховає.
        var archivedIds = await archive
            .ArchivedOfHotInstancesAsync(hot.Keys, rows.Periods, ct)
            .ConfigureAwait(false);
        if (archivedIds.Count == 0)
        {
            return hot;
        }

        var fromArchive = await archive
            .ReadArchivedSlicesAsync(
                [.. tableInstanceIds.Distinct().Where(id => archivedIds.Contains(id) || !hot.ContainsKey(id))], ct)
            .ConfigureAwait(false);

        var result = new Dictionary<long, IReadOnlyList<CellRecord>>(hot);
        foreach (var (id, cells) in fromArchive)
        {
            if (cells.Count > 0)
            {
                result[id] = cells;
            }
        }

        return result;
    }

    /// <summary>Результат <c>SliceRowsAsync</c>: комірки (або групи за екземпляром) і періоди.</summary>
    internal sealed class SliceRead(bool byInstance)
    {
        /// <summary>Комірки одного зрізу в порядку читача; у пакетному читанні порожній.</summary>
        public List<CellRecord> Cells { get; } = [];

        /// <summary>Пакет: екземпляр → комірки, у порядку першої появи; <c>null</c> для одного зрізу.</summary>
        public Dictionary<long, List<CellRecord>>? ByInstance { get; } = byInstance ? [] : null;

        /// <summary>Різні періоди прочитаних комірок у порядку першої появи.</summary>
        public List<int> Periods { get; } = [];

        /// <summary>Скільки комірок прочитано.</summary>
        public int Count
        {
            get => ByInstance is null ? Cells.Count : _count;
            set => _count = value;
        }

        private int _count;
    }

    /// <summary>Форма запиту зрізу — з неї EF будує SQL; рядки читаються не в неї (<see cref="ReadSliceRowsAsync"/>).</summary>
    private sealed class SliceRow
    {
        public long TableInstanceId { get; init; }

        public int PeriodKeyValue { get; init; }

        public long TableRowId { get; init; }

        public int ColumnDefId { get; init; }

        public int TableDefId { get; init; }

        public string? ValueString { get; init; }

        public decimal? ValueNumeric { get; init; }

        public DateTime? ValueDate { get; init; }

        public bool? ValueBool { get; init; }

        public long? ValueRegistryEntryId { get; init; }

        public int? ValueUnitId { get; init; }

        public bool IsCalculated { get; init; }

        public bool IsEmpty { get; init; }
    }

    /// <summary>The statement of <see cref="ReadCellsAsync"/>.</summary>
    /// <remarks>
    /// <para>
    /// perf-cells-by-address-scan: three IN lists (periods, rows, columns) left the access to the server, and with 20 x 30 x 140 values it
    /// scanned the whole of <c>doc.CellValue</c> (973 ms CPU for 50 cells). Here the asked rows come first and
    /// <c>INNER LOOP JOIN</c> goes to the cells of each one by (<c>PeriodKey</c>, <c>TableRowId</c>), the leading key columns: the cost
    /// follows the rows asked for, not the documents of the database. The hint names no index: without this index the statement gets slower, it does not fail.
    /// </para>
    /// <para>
    /// The seek is per row, not per address: a row is on one or two pages, and a wide request (recalculation, a sheet) asks for many
    /// columns of the same row. The columns are filtered by the hash join, the exact addresses in memory.
    /// </para>
    /// <para>
    /// <c>CAST</c>: the entry id is <c>int</c> in the table and <c>long</c> in the code; the model's conversion does not apply to a SQL text.
    /// </para>
    /// </remarks>
    internal const string CellsOfRowsSql = """
        SELECT c.PeriodKey AS PeriodKeyValue, c.TableRowId, c.ColumnDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
               CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId, c.ValueUnitId, c.IsCalculated, c.IsEmpty
          FROM OPENJSON(@columns) WITH (c int '$') AS k
         INNER HASH JOIN (OPENJSON(@rows) WITH (p int '$[0]', r bigint '$[1]') AS w
                          INNER LOOP JOIN [doc].[CellValue] AS c ON c.PeriodKey = w.p AND c.TableRowId = w.r)
            ON c.ColumnDefId = k.c
        """;

    /// <summary>One cell of <see cref="CellsOfRowsSql"/>.</summary>
    private sealed class CellOfRow
    {
        public int PeriodKeyValue { get; init; }

        public long TableRowId { get; init; }

        public int ColumnDefId { get; init; }

        public string? ValueString { get; init; }

        public decimal? ValueNumeric { get; init; }

        public DateTime? ValueDate { get; init; }

        public bool? ValueBool { get; init; }

        public long? ValueRegistryEntryId { get; init; }

        public int? ValueUnitId { get; init; }

        public bool IsCalculated { get; init; }

        public bool IsEmpty { get; init; }
    }

    /// <inheritdoc />
    /// <remarks>One command for all addresses, also of several periods; the partition key is in the join of every row.</remarks>
    public async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var result = new Dictionary<CellAddress, CellValueData>();
        if (addresses.Count == 0)
        {
            return result;
        }

        var wanted = addresses.ToHashSet();
        var rows = System.Text.Json.JsonSerializer.Serialize(
            wanted.Select(a => (Period: a.PeriodKey.Value, a.TableRowId)).Distinct().Select(r => new[] { r.Period, r.TableRowId }));
        var columns = System.Text.Json.JsonSerializer.Serialize(wanted.Select(a => a.ColumnDefId).Distinct());
        var cells = await db.Database
            .SqlQueryRaw<CellOfRow>(
                CellsOfRowsSql,
                new SqlParameter("@rows", SqlDbType.NVarChar, -1) { Value = rows },
                new SqlParameter("@columns", SqlDbType.NVarChar, -1) { Value = columns })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var cell in cells)
        {
            // The rows and the columns are read as a product, so a cell that was not asked for is dropped here.
            var address = new CellAddress(new PeriodKey(cell.PeriodKeyValue), cell.TableRowId, cell.ColumnDefId);
            if (!wanted.Contains(address))
            {
                continue;
            }

            result[address] = new CellValueData
            {
                ValueString = cell.ValueString,
                ValueNumeric = cell.ValueNumeric,
                ValueDate = cell.ValueDate,
                ValueBool = cell.ValueBool,
                ValueRegistryEntryId = cell.ValueRegistryEntryId,
                ValueUnitId = cell.ValueUnitId,
                IsCalculated = cell.IsCalculated,
                IsEmpty = cell.IsEmpty,
            };
        }

        // An address without a stored cell is not in the dictionary: "no cell" and "an empty cell" are different states (R-B4).
        return result;
    }

    /// <inheritdoc />
    /// <remarks>The same read: <see cref="ReadCellsAsync"/> takes addresses of several periods in one command.</remarks>
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsOfPeriodsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
        => ReadCellsAsync(addresses, ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Q-243. Раніше цей метод ЗАВЖДИ відкривав і комітив ВЛАСНУ
    /// транзакцію — навіть коли викликач (<c>PatchCellsHandler.PersistChangesAsync</c>)
    /// уже тримав ширшу транзакцію через <c>IUnitOfWork.BeginTransactionAsync</c>.
    /// Комірки комітились одразу, до того як «дотик» рядків, «дотик»
    /// документа й запис аудиту навіть почали виконуватись — збій між ними
    /// лишав змінені дані БЕЗ відповідного рядка аудиту. Тепер: якщо на
    /// <c>db</c> уже відкрита транзакція (ambient, <c>CurrentTransaction</c>),
    /// приєднуємось до НЕЇ і не комітимо — коміт/відкат належить тому, хто
    /// відкрив; якщо ні (виклик поза Q-243, наприклад
    /// <c>RecalculationService</c>, який власної транзакції не відкриває) —
    /// поведінка та сама, що й раніше: коротка власна транзакція, свій коміт.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, string>> ApplyAsync(CellChangeSet changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);

        return (await ApplyBatchAsync([changes], ct).ConfigureAwait(false))[changes.TableInstanceId];
    }

    /// <summary>Rows named for the transaction and not held yet (<see cref="PlanRows"/>).</summary>
    private PlannedRows? _planned;

    private sealed record PlannedRows(object Transaction, IReadOnlyCollection<(int Period, long RowId)> Rows, bool ForEdit);

    /// <inheritdoc />
    public void PlanRows(IEnumerable<(int Period, long RowId)> rows, bool forEdit)
    {
        ArgumentNullException.ThrowIfNull(rows);
        _planned = db.Database.CurrentTransaction is { } transaction ? new PlannedRows(transaction, [.. rows.Distinct()], forEdit) : null;
    }

    /// <summary>Транзакція, на якій уже виставлено <c>SET LOCK_TIMEOUT</c> (<see cref="LimitLockWaitAsync"/>).</summary>
    private SqlTransaction? _lockWaitLimitedFor;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ AN-106 (P1-01). Охоронець у <see cref="ApplyBatchAsync"/> виставляв ліміт лише перед
    /// захопленням рядків, а нові рядки (<c>doc.TableRow</c>) вставляються РАНІШЕ — під ескальованим
    /// блокуванням переносу версії така вставка чекала весь <c>CommandTimeout</c> і падала 500.
    /// Той самий єдиний <c>SET</c>, лише раніше: <see cref="ApplyBatchAsync"/> у тій самій транзакції
    /// його вже не повторює. Поза транзакцією — нічого (своя коротка транзакція сховища сама собі).
    /// </remarks>
    public async Task LimitLockWaitAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction() is not SqlTransaction transaction
            || ReferenceEquals(_lockWaitLimitedFor, transaction))
        {
            return;
        }

        var connection = (SqlConnection)db.Database.GetDbConnection();
        await LockWaitGuard.LimitAsync(connection, transaction, ct).ConfigureAwait(false);
        _lockWaitLimitedFor = transaction;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ P8: єдина реалізація і для одного екземпляра (<see cref="ApplyAsync"/>),
    /// і для книги імпорту. Ті самі чотири кроки в тому самому порядку —
    /// захоплення, видалення, <c>MERGE</c>, «дотик», — але кожен ОДИН на весь
    /// пакет: захоплення і «дотик» групуються за періодом (ключ партиції), а
    /// видалення й <c>MERGE</c> адресують комірку повністю
    /// (<c>PeriodKey, TableRowId, ColumnDefId</c>) і групування не потребують.
    ///
    /// ⚠ Транзакція — та сама, що й у поштучного (Q-243): ambient — приєднатися
    /// й не комітити; немає — коротка власна на ВЕСЬ пакет.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> ApplyBatchAsync(
        IReadOnlyCollection<CellChangeSet> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var sets = changes.ToList();
        if (sets.Select(s => s.TableInstanceId).Distinct().Count() != sets.Count)
        {
            // ⚠ Два набори одного екземпляра поштучно дали б інше: другий
            // звіряв би версії, які перший уже змінив. Злиття — справа викликача.
            throw new ArgumentException("A table instance is repeated in the change batch.", nameof(changes));
        }

        LastUpsertRowsAffected = 0;

        // ⚠ `WR-04` п. 4: нові версії рядків збирають самі «дотики» —
        // захоплення і `TouchRowsAsync` — через `OUTPUT inserted.RowVersion`.
        var versions = sets.ToDictionary(s => s.TableInstanceId, _ => new Dictionary<long, string>());
        if (sets.Count == 0)
        {
            return Result(versions);
        }

        var connection = (SqlConnection)db.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        // ⛔ AN-139: адреси комірок — у ЗРОСТАЮЧОМУ порядку ключа (період, рядок, колонка), а не в
        // порядку входу. Два паралельні батчі з перетином по рядках інакше беруть замки у зворотному
        // порядку й складаються у взаємне блокування (deadlock ~1/640 на MERGE doc.CellValue / PK_TableRow).
        IReadOnlyList<CellAddress> deletes = LockOrder.Deletes(sets);
        IReadOnlyList<CellRecord> upserts = LockOrder.Upserts(sets);

        // The rows before the first cell, in one order for every writer: in front of the first command, not a command of its own.
        var ambient = db.Database.CurrentTransaction;
        var planned = _planned is { } plan && ReferenceEquals(plan.Transaction, ambient) ? plan : null;
        var hold = RowHold.For(sets, planned?.Rows ?? [], planned is { ForEdit: true });
        if (ambient is not null)
        {
            var joined = (SqlTransaction)ambient.GetDbTransaction();
            // ⚠ Лише ambient-гілка (запис користувача: PATCH, імпорт): коротке очікування блокувань і
            // 409 ECR-DOC-4091 замість 500 (TIER2 N-3, `LockWaitGuard`). Власна транзакція нижче —
            // фонові перерахунки, їм чекати довше нормально.
            // ⚠ AN-106: перерахунок (`RecalculationService`) теж пише в ambient-транзакції, тож і він
            // отримує 15 с замість `CommandTimeout` — задача падає раніше, а не зависає.
            // ⚠ AN-106: ліміт, уже виставлений на початку цієї транзакції (`LimitLockWaitAsync`),
            // вдруге не виставляється — бюджет звернень запису той самий (+1 SET на транзакцію).
            var upsertRows = 0;
            await LockWaitGuard.RunAsync(
                connection,
                joined,
                limitAlreadySet: ReferenceEquals(_lockWaitLimitedFor, joined),
                async () =>
                {
                    // ⛔ AN-139: ВСІ замки doc.TableRow (захоплення, потім «дотик» рядків власника) — ДО
                    // замків doc.CellValue. «Дотик» після MERGE брав X на TableRow, коли чужий батч уже
                    // тримав його (захоплення) і чекав на комірку, яку тримає цей, — цикл.
                    await ClaimRowsAsync(connection, joined, sets, versions, hold, ct).ConfigureAwait(false);
                    await TouchRowsAsync(connection, joined, sets, versions, hold, ct).ConfigureAwait(false);
                    await DeleteAsync(connection, joined, deletes, hold, ct).ConfigureAwait(false);
                    upsertRows = await UpsertAsync(connection, joined, upserts, hold, ct).ConfigureAwait(false);
                    await TouchInstancesAsync(connection, joined, sets, ct).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
            LastUpsertRowsAffected = upsertRows;
            if (hold is { Attached: true })
            {
                _planned = null;
            }

            return Result(versions);
        }

        // ⚠ Транзакція коротка навмисно. Під RCSI кожна відкрита транзакція
        // тримає версії рядків у tempdb, і довга транзакція роздуває version
        // store так, що страждає вся база, а не лише цей запит (D-29).
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

        await ClaimRowsAsync(connection, tx, sets, versions, hold, ct).ConfigureAwait(false);
        await TouchRowsAsync(connection, tx, sets, versions, hold, ct).ConfigureAwait(false);
        await DeleteAsync(connection, tx, deletes, hold, ct).ConfigureAwait(false);
        LastUpsertRowsAffected = await UpsertAsync(connection, tx, upserts, hold, ct).ConfigureAwait(false);
        await TouchInstancesAsync(connection, tx, sets, ct).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        return Result(versions);

        static IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>> Result(
            Dictionary<long, Dictionary<long, string>> byInstance)
            => byInstance.ToDictionary(p => p.Key, IReadOnlyDictionary<long, string> (p) => p.Value);
    }

    /// <summary>
    /// Захоплює рядки батчу під заявлену <c>RowVersion</c> — ОДНИМ запитом на
    /// чанк, ПЕРШОЮ дією транзакції.
    /// </summary>
    /// <remarks>
    /// ⛔ Тихе загублене оновлення (lost update) на сітці документа. До цього
    /// методу оптимістичне блокування трималося на порівнянні <b>в пам'яті
    /// C#</b> (<c>PatchCellsHandler.EnsureNoVersionConflicts</c>), яке
    /// виконувалось ПОЗА транзакцією запису, а самі записи не несли предиката
    /// на <c>RowVersion</c> взагалі: <c>MERGE doc.CellValue WITH (HOLDLOCK)</c>
    /// звіряв лише адресу комірки, <c>TouchRowsAsync</c> нижче — лише <c>Id</c>.
    /// Тобто між «прочитали версію» і «записали» лишалося вікно, у яке
    /// вміщався ВЕСЬ чужий батч: двоє аналітиків правлять ту саму комірку,
    /// обидва отримують <c>200</c>, другий мовчки затирає першого, а рядок
    /// аудиту стверджує перехід (<c>OldValue</c> → <c>NewValue</c>), якого
    /// ніколи не було. <c>HOLDLOCK</c> цього не закривав і закрити не міг: він
    /// стереже ДІАПАЗОН КЛЮЧІВ <c>doc.CellValue</c>, а змінюваний стан, за яким
    /// звіряються, лежить у <c>doc.TableRow.RowVersion</c>.
    ///
    /// ⚠ Звірка й запис — ОДИН <c>UPDATE</c>, а не «прочитати й порівняти»:
    /// повторне читання версії всередині транзакції дало б рівно те саме вікно,
    /// лише вужче. <c>UPDATE</c> бере блокування оновлення, читає ОСТАННЮ
    /// закомічену версію навіть під RCSI і в тій самій операції або захоплює
    /// рядок, або не знаходить його — третього стану немає.
    ///
    /// ⚠ Захоплення йде ПЕРШИМ, до <c>DELETE</c>/<c>MERGE</c>: на конфлікті
    /// транзакція відкочується, не написавши жодної комірки, і ексклюзивне
    /// блокування захоплених рядків тримається до кінця батчу — тож паралельний
    /// письменник у ті самі рядки чекає, а не проскакує повз.
    ///
    /// ⚠ Заразом це і є «дотик» рядка (<c>ModifiedAt</c>), тому
    /// <see cref="TouchRowsAsync"/> нижче захоплені рядки вже не чіпає: другий
    /// <c>UPDATE</c> по тих самих рядках коштував би зайвого проходу на шляху,
    /// чий бюджет — p95 150 мс на 100 комірок.
    ///
    /// ⚠ <c>OUTPUT … INTO</c>, а не голий <c>OUTPUT</c>: голий недоступний, щойно
    /// на таблиці з'явиться тригер або каскадний зовнішній ключ, і зламався б
    /// не тут, а в проді на першій такій зміні схеми.
    /// </remarks>
    /// <exception cref="ConcurrencyConflictException">
    /// Версія хоч одного рядка змінилася між читанням і записом —
    /// <c>ECR-CELL-0409</c>; <c>Details</c> несе
    /// <see cref="CellChangeSet.StaleRowIdsDetail"/> з переліком
    /// <c>TableRow.Id</c>.
    /// </exception>
    private static async Task ClaimRowsAsync(
        SqlConnection connection,
        SqlTransaction tx,
        List<CellChangeSet> sets,
        Dictionary<long, Dictionary<long, string>> newVersions,
        RowHold? hold,
        CancellationToken ct)
    {
        // ⚠ P8: заявлені версії УСІХ наборів пакета, згруповані за періодом
        // набору (ключ партиції) — один захоплювальний UPDATE на чанк групи, а
        // не на екземпляр. Власник рядка — екземпляр його набору.
        var owner = new Dictionary<long, long>();
        var groups = new Dictionary<int, List<KeyValuePair<long, string>>>();
        var unfiltered = new List<KeyValuePair<long, string>>();

        foreach (var set in sets)
        {
            if (set.ExpectedRowVersions is not { Count: > 0 } expected)
            {
                continue;
            }

            var periodKey = PeriodKeyOf(set);
            var target = unfiltered;
            if (periodKey is not null && !groups.TryGetValue(periodKey.Value, out target))
            {
                target = [];
                groups[periodKey.Value] = target;
            }

            foreach (var pair in expected)
            {
                owner[pair.Key] = set.TableInstanceId;
                target!.Add(pair);
            }
        }

        var stale = new List<long>();
        // ⛔ AN-139: періоди — за зростанням (спільний порядок Q-17: період ↑, рядок ↑); без періоду — останні.
        foreach (var (periodKey, claims) in LockOrder.Periods(groups, unfiltered))
        {
            if (claims.Count > 0)
            {
                await ClaimGroupAsync(connection, tx, periodKey, claims, owner, newVersions, stale, hold, ct)
                    .ConfigureAwait(false);
            }
        }

        if (stale.Count == 0)
        {
            return;
        }

        // ⚠ Винний — ПЕРШИЙ у порядку входу набір із застарілими рядками: саме
        // на ньому впав би поштучний виклик у циклі. Перелік — лише його рядки.
        var staleSet = stale.ToHashSet();
        var culprit = sets.First(s => s.ExpectedRowVersions is { Count: > 0 } e && e.Keys.Any(staleSet.Contains));
        var culpritStale = stale.Where(id => owner[id] == culprit.TableInstanceId).ToList();

        var details = new Dictionary<string, object?>
        {
            [CellChangeSet.StaleRowIdsDetail] = culpritStale,
            ["messageKey"] = "err.ECR-CELL-0409.batchStale",
            ["rowCount"] = culpritStale.Count.ToString(CultureInfo.InvariantCulture),
        };

        if (sets.Count > 1)
        {
            // Той самий ключ і формат, що додає ExcelImporter.Blame.
            details["tableInstanceId"] = culprit.TableInstanceId.ToString(CultureInfo.InvariantCulture);
        }

        throw new ConcurrencyConflictException(
            ErrorCodes.CellConflict,
            $"Версія рядка змінилася між читанням і записом: рядків — {culpritStale.Count}.",
            details);
    }

    /// <summary>Захоплення рядків однієї групи періоду — по чанку на запит.</summary>
    private static async Task ClaimGroupAsync(
        SqlConnection connection,
        SqlTransaction tx,
        int? periodKey,
        List<KeyValuePair<long, string>> group,
        Dictionary<long, long> owner,
        Dictionary<long, Dictionary<long, string>> newVersions,
        List<long> stale,
        RowHold? hold,
        CancellationToken ct)
    {
        // ⚠ Порядок за Id — сталий порядок захоплення блокувань. Два батчі, що
        // перетинаються рядками, інакше беруть їх у порядку словника (тобто в
        // порядку ключів рядків клієнта) і складаються у взаємне блокування.
        var claims = group.OrderBy(pair => pair.Key).ToArray();
        LockOrder.Trace(() => $"claim p={periodKey?.ToString(CultureInfo.InvariantCulture) ?? "-"} ids={string.Join(',', claims.Select(c => c.Key))}");

        foreach (var chunk in claims.Chunk(ParameterChunkSize))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;

            var values = new StringBuilder();
            for (var i = 0; i < chunk.Length; i++)
            {
                if (i > 0)
                {
                    values.Append(',');
                }

                values.Append(CultureInfo.InvariantCulture, $"(@i{i},@v{i})");
                AddInt64(command, $"@i{i}", chunk[i].Key);

                // ⚠ Саме binary(8): `rowversion` має рівно цю ширину, і без
                // явного типу провайдер вивів би `varbinary` іншої довжини —
                // порівняння тихо не збіглося б НІКОЛИ, тобто кожен запис
                // ставав би конфліктом.
                var version = command.Parameters.Add($"@v{i}", SqlDbType.Binary, 8);
                version.Value = Convert.FromBase64String(chunk[i].Value);
            }

            var periodFilter = periodKey is null ? string.Empty : "WHERE r.PeriodKey = @pk";
            if (periodKey is not null)
            {
                AddInt32(command, "@pk", periodKey.Value);
            }

            // ⚠ `WR-04` п. 4: `inserted.RowVersion` — НОВА версія рядка, яку
            // клієнт отримає у відповіді; доти її перечитували окремим запитом
            // після коміту.
            command.CommandText = $"""
                DECLARE @claimed TABLE (Id bigint PRIMARY KEY, RowVersion binary(8) NOT NULL);
                UPDATE r SET ModifiedAt = SYSUTCDATETIME()
                OUTPUT inserted.Id, inserted.RowVersion INTO @claimed (Id, RowVersion)
                FROM doc.TableRow AS r
                INNER JOIN (VALUES {values}) AS source (Id, RowVersion)
                    ON r.Id = source.Id AND r.RowVersion = source.RowVersion
                {periodFilter};
                SELECT Id, RowVersion FROM @claimed;
                """;

            hold?.Attach(command);
            var claimed = new HashSet<long>();
            await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var id = reader.GetInt64(0);
                    claimed.Add(id);
                    newVersions[owner[id]][id] = Convert.ToBase64String(reader.GetFieldValue<byte[]>(1));
                }
            }

            // Не захопили — отже, версія вже інша (або рядка не стало). Обидва
            // випадки для автора батчу означають одне: те, від чого він
            // відштовхувався, більше не є правдою.
            stale.AddRange(chunk.Where(pair => !claimed.Contains(pair.Key)).Select(pair => pair.Key));
        }
    }

    /// <summary>
    /// Період батчу — ключ партиції; <c>null</c>, якщо батч не несе ні
    /// адреси, ні явного <see cref="CellChangeSet.PeriodKey"/>.
    /// </summary>
    /// <remarks>
    /// Усі комірки одного <c>TableInstance</c> лежать в одній партиції, і без
    /// <c>PeriodKey</c> у <c>WHERE</c> запит по <c>doc.TableRow</c> сканував би
    /// всі 25.
    ///
    /// The cells decide; the explicit period is for a set without cells (row versions only). The two never differ: a set is
    /// one table instance, and an instance lives in one period. A set that says otherwise is refused before anything is
    /// written, because its claim would look for the rows in the wrong partition.
    /// </remarks>
    private static int? PeriodKeyOf(CellChangeSet changes)
    {
        int? ofCells = changes.Upserts.Count > 0
            ? changes.Upserts[0].Address.PeriodKey.Value
            : changes.Deletes.Count > 0
                ? changes.Deletes[0].PeriodKey.Value
                : null;
        if (ofCells is { } cells && changes.PeriodKey is { } named && named.Value != cells)
        {
            throw new ArgumentException(
                $"The change set of table instance {changes.TableInstanceId} names period {named.Value}, its cells are in {cells}.",
                nameof(changes));
        }

        return ofCells ?? changes.PeriodKey?.Value;
    }

    private static async Task DeleteAsync(
        SqlConnection connection, SqlTransaction tx, IReadOnlyList<CellAddress> deletes, RowHold? hold, CancellationToken ct)
    {
        if (deletes.Count == 0)
        {
            return;
        }

        // Видалення сутностей не завантажуємо: читати рядок, щоб його стерти,
        // означало б подвоїти кількість звернень на кожну комірку.
        LockOrder.Trace(() => $"delete {string.Join(';', deletes.Select(d => $"{d.PeriodKey.Value}/{d.TableRowId}/{d.ColumnDefId}"))}");
        foreach (var chunk in deletes.Chunk(ParameterChunkSize))
        {
            var sql = new StringBuilder("DELETE FROM doc.CellValue WHERE ");
            await using var command = connection.CreateCommand();
            command.Transaction = tx;

            for (var i = 0; i < chunk.Length; i++)
            {
                if (i > 0)
                {
                    sql.Append(" OR ");
                }

                sql.Append(CultureInfo.InvariantCulture,
                    $"(PeriodKey = @p{i} AND TableRowId = @r{i} AND ColumnDefId = @c{i})");

                AddInt32(command, $"@p{i}", chunk[i].PeriodKey.Value);
                AddInt64(command, $"@r{i}", chunk[i].TableRowId);
                AddInt32(command, $"@c{i}", chunk[i].ColumnDefId);
            }

            command.CommandText = sql.ToString();
            hold?.Attach(command);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Raises the version of the table instances whose calculated numbers the batch changed (<see cref="CellChangeSet.TouchesInstance"/>).
    /// Last write of the batch: the instance rows are held to the commit, and adding a row to the same table waits for them.
    /// The lock also means that no other write of this table can commit an older version later. Order: period, then id.
    /// </summary>
    private static async Task TouchInstancesAsync(
        SqlConnection connection, SqlTransaction tx, IReadOnlyList<CellChangeSet> sets, CancellationToken ct)
    {
        var byPeriod = sets
            .Where(s => s.TouchesInstance)
            .SelectMany(s => s.Upserts.Select(u => u.Address).Concat(s.Deletes).Select(a => (Period: a.PeriodKey.Value, s.TableInstanceId)))
            .Distinct()
            .GroupBy(x => x.Period, x => x.TableInstanceId)
            .OrderBy(g => g.Key);
        foreach (var group in byPeriod)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            AddInt32(command, "@pk", group.Key);
            command.CommandText = $"""
                UPDATE doc.TableInstance SET ModifiedAt = SYSUTCDATETIME()
                WHERE PeriodKey = @pk AND Id IN ({string.Join(',', group.Order())});
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Вставляє нові комірки і оновлює наявні ОДНИМ <c>MERGE</c>.</summary>
    /// <returns>Скільки рядків <c>doc.CellValue</c> запис реально змінив.</returns>
    /// <remarks>
    /// ⛔ <c>WR-02</c>. Джерело — табличний параметр
    /// (<c>doc.CellValueTvp</c>), а не список <c>VALUES</c> із дванадцяти
    /// параметрів на комірку. Два наслідки, і обидва вимірювані:
    ///
    /// 1. <b>Одна команда на батч будь-якого розміру.</b> Було: чанк 100, тобто
    ///    вставка 500×60 = 30 000 комірок давала <b>300 послідовних</b>
    ///    <c>MERGE</c> в одній транзакції — 300 походів до сервера, і всі під
    ///    тими самими замками. Стало: один.
    /// 2. <b>Один план назавжди.</b> Текст запиту більше не містить списку
    ///    <c>VALUES</c>, тобто не залежить від КІЛЬКОСТІ рядків. Лінійка
    ///    <c>MS-01</c> §3.2 після <c>WR-01</c> бачила <b>сім</b> планів
    ///    <c>MERGE doc.CellValue</c> у кеші — рівно по одному на розмір батчу;
    ///    <c>WR-01</c> прибрав залежність від ЗНАЧЕНЬ, цей рядок — від
    ///    РОЗМІРУ.
    ///
    /// ⚠ Заразом зникає межа 2100 параметрів на запит: параметр тут рівно
    /// один, скільки б комірок у ньому не їхало. Саме вона й змушувала різати
    /// батч на чанки (<see cref="ParameterChunkSize"/>), а не бажання
    /// економити.
    ///
    /// ⚠ <c>HOLDLOCK</c> лишається НЕЗМІННИМ. Зняти його — окремий рядок плану
    /// (<c>WR-07</c>), і директива прямо вимагає спершу зняти фактичний план і
    /// поміряти очікування на замках, а потім написати тест гонки. Тиха зміна
    /// семантики конкурентного upsert «заразом, поки правимо файл» — рівно те,
    /// чого там заборонено робити.
    ///
    /// <c>MERGE</c>, а не «прочитати — порівняти — записати»: другий варіант
    /// дає гонку між читанням і записом, яку під RCSI не видно на тестах і
    /// добре видно в останній день періоду.
    ///
    /// ⛔ <c>WR-06</c>. <c>WHEN MATCHED</c> був БЕЗУМОВНИЙ, тобто рядок, у
    /// якому нічого не змінилося, однаково перезаписувався — разом із
    /// <c>TableDefId</c>, <c>ValueRegistryEntryId</c> і <c>ValueUnitId</c>, а
    /// на кожен із трьох висить зовнішній ключ. Ціна не в самому <c>UPDATE</c>,
    /// а в тому, що тягнеться за ним: три перевірки FK, запис у журнал
    /// транзакцій і оновлення сторінки на НАЙГАРЯЧІШІЙ таблиці системи — і все
    /// це заради того, щоб записати те саме, що вже лежить.
    ///
    /// ⚠ Це не рідкісний випадок: автозбереження сітки шле весь зріз, а не
    /// лише змінені комірки, тож більшість рядків батчу — саме такі.
    ///
    /// ⚠ Порівняння через <c>EXISTS (… EXCEPT …)</c>, а не через ланцюг
    /// <c>OR</c> із <c>IS NULL</c>: <c>EXCEPT</c> трактує <c>NULL = NULL</c> як
    /// збіг, і саме це тут потрібно (порожня комірка, яку переписують такою ж
    /// порожньою, не є зміною). Ланцюг на дев'ять стовпців із подвійною
    /// перевіркою на <c>NULL</c> був би втричі довшим і помилявся б у першій же
    /// правці.
    ///
    /// ⚠ Умова стоїть на <c>WHEN MATCHED</c>, а не на <c>USING</c>: рядок, що
    /// не збігся, має бути ВСТАВЛЕНИЙ, і відсікати його до <c>ON</c> означало б
    /// втратити вставки.
    ///
    /// ⛔ Аудит 31.10 (F3, D-461): ОБЧИСЛЕНЕ значення (<c>IsCalculated = 1</c>) НІКОЛИ не лягає на комірку з позначкою
    /// ручного значення (<c>doc.CellFormulaOverride</c>) — незалежно від того, що прогін знав про позначки на старті.
    /// Перерахунок іншого процесу міг читати знімок із прапорцем «вимкнено» (вікно ревізії, прогін, що почався до
    /// перемикача) і не блокувати позначок; правка, що поставила позначку після, тоді перезаписувалась. Перевірка —
    /// у ТІЙ САМІЙ команді (нуль нових звернень, храповики кількості звернень незмінні). ⚠ <c>READUNCOMMITTED</c>:
    /// правка пише позначку ПЕРЕД коміркою (<c>PatchCellsHandler</c>, порядок «позначки → комірки»), тож незакомічена
    /// позначка вже видна, а очікування на її замок під утримуваним замком комірки дало б цикл із правкою, яка чекає
    /// на цю комірку. Відкочена правка лишає комірку необчисленою до наступного прогону — у безпечний бік.
    ///
    /// <c>LOOP JOIN, MAXDOP 1</c>: every cell and every row of a foreign key is looked up by its key, in the order of the table parameter.
    /// Without the hint a large batch got a plan that scanned the rows and the cells of the whole month (Merge Join): under HOLDLOCK and for
    /// the foreign key check that locks rows of other tables and documents, in no fixed order, and a single edit reuses the same plan.
    /// </remarks>
    private static async Task<int> UpsertAsync(
        SqlConnection connection, SqlTransaction tx, IReadOnlyList<CellRecord> upserts, RowHold? hold, CancellationToken ct)
    {
        if (upserts.Count == 0)
        {
            return 0;
        }

        LockOrder.Trace(() => $"upsert {string.Join(';', upserts.Select(u => $"{u.Address.PeriodKey.Value}/{u.Address.TableRowId}/{u.Address.ColumnDefId}"))}");
        // ⛔ PSS-05: чанки ≤ CellWriteChunkSize в тій самій транзакції — див. константу.
        var affected = 0;
        foreach (var chunk in upserts.Chunk(CellWriteChunkSize))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;

            var cells = command.Parameters.Add("@cells", SqlDbType.Structured);
            cells.TypeName = CellTvpTypeName;
            cells.Value = ToCellRecords(chunk);

            command.CommandText = $"""
                    MERGE doc.CellValue WITH (HOLDLOCK) AS target
                    USING @cells AS source
                    ON  target.PeriodKey   = source.PeriodKey
                    AND target.TableRowId  = source.TableRowId
                    AND target.ColumnDefId = source.ColumnDefId
                    WHEN MATCHED AND EXISTS (
                            SELECT target.TableDefId,
                                   target.ValueString COLLATE {ExactCollation}, DATALENGTH(target.ValueString),
                                   target.ValueNumeric, target.ValueDate, target.ValueBool,
                                   target.ValueRegistryEntryId, target.ValueUnitId,
                                   target.IsCalculated, target.IsEmpty
                            EXCEPT
                            SELECT source.TableDefId,
                                   source.ValueString COLLATE {ExactCollation}, DATALENGTH(source.ValueString),
                                   source.ValueNumeric, source.ValueDate, source.ValueBool,
                                   source.ValueRegistryEntryId, source.ValueUnitId,
                                   source.IsCalculated, source.IsEmpty)
                        AND (source.IsCalculated = 0 OR NOT EXISTS (
                            SELECT 1 FROM doc.CellFormulaOverride AS o WITH (READUNCOMMITTED)
                             WHERE o.PeriodKey = target.PeriodKey
                               AND o.TableRowId = target.TableRowId
                               AND o.ColumnDefId = target.ColumnDefId))
                    THEN UPDATE SET
                        TableDefId = source.TableDefId,
                        ValueString = source.ValueString,
                        ValueNumeric = source.ValueNumeric,
                        ValueDate = source.ValueDate,
                        ValueBool = source.ValueBool,
                        ValueRegistryEntryId = source.ValueRegistryEntryId,
                        ValueUnitId = source.ValueUnitId,
                        IsCalculated = source.IsCalculated,
                        IsEmpty = source.IsEmpty
                    WHEN NOT MATCHED THEN INSERT
                        (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
                         ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
                        VALUES (source.PeriodKey, source.TableRowId, source.ColumnDefId, source.TableDefId,
                                source.ValueString, source.ValueNumeric, source.ValueDate, source.ValueBool,
                                source.ValueRegistryEntryId, source.ValueUnitId, source.IsCalculated, source.IsEmpty)
                    OPTION (LOOP JOIN, MAXDOP 1);
                    """;

            hold?.Attach(command);
            affected += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return affected;
    }

    /// <summary>
    /// AN-194: проганяє табличний параметр <c>doc.CellValueTvp</c> (той самий <see cref="ToCellRecords"/>) у
    /// <c>SELECT COUNT(*) FROM @cells</c> — без жодної таблиці: перший <c>PATCH</c> після старту не платить за код
    /// табличних параметрів SqlClient. Одна комірка з неіснуючою адресою; нічого не читається й не пишеться.
    /// </summary>
    /// <param name="db">Контекст scope (у транзакції — команда йде в ній).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Число рядків параметра (1).</returns>
    internal static async Task<int> WarmTableParameterAsync(EcrDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);

        var connection = (SqlConnection)db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as SqlTransaction;
            var cells = command.Parameters.Add("@cells", SqlDbType.Structured);
            cells.TypeName = CellTvpTypeName;
            cells.Value = ToCellRecords(
                [new CellRecord(new CellAddress(new PeriodKey(209912), -1, -1), -1, CellValueData.Empty)]);
            command.CommandText = "SELECT COUNT(*) FROM @cells;";
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(ct).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Перекладає батч у рядки табличного параметра.
    /// </summary>
    /// <param name="upserts">Комірки батчу; порожнім не буває.</param>
    /// <returns>Лінива послідовність рядків <c>doc.CellValueTvp</c>.</returns>
    /// <remarks>
    /// ⚠ Один <see cref="SqlDataRecord"/> на всю послідовність — це
    /// документована форма, а не економія на сірниках: провайдер читає рядок
    /// ПОВНІСТЮ, перш ніж попросити наступний, тож переповнювати той самий
    /// буфер безпечно, а нових об'єктів на 30 000 комірок не виникає взагалі.
    ///
    /// ⛔ Саме тому КОЖНА колонка присвоюється на КОЖНОМУ рядку, навіть коли
    /// значення <c>null</c>. Пропустити <c>SetDBNull</c> означало б лишити в
    /// буфері значення ПОПЕРЕДНЬОЇ комірки — тобто мовчки записати в порожню
    /// комірку чуже число. Найгірший різновид дефекту: тихий, залежний від
    /// порядку і невидимий у тесті на одну комірку.
    ///
    /// ⚠ Послідовність лінива, і <c>SqlClient</c> перебирає її вже під час
    /// відправки, всередині транзакції. Тому тут не можна ні читати з бази, ні
    /// кидати в середині: виняток застане команду напіввідправленою.
    /// Обчислень тут і немає — лише перекладання полів.
    /// </remarks>
    private static IEnumerable<SqlDataRecord> ToCellRecords(IReadOnlyList<CellRecord> upserts)
    {
        var row = new SqlDataRecord(CellTvpShape);

        foreach (var record in upserts)
        {
            // ✎ fx-issues-counters-1215: текст із самих пробілів пишеться як явна порожнеча (`CellValueData.Normalized`).
            var value = record.Value.Normalized();

            row.SetInt32(0, record.Address.PeriodKey.Value);
            row.SetInt64(1, record.Address.TableRowId);
            row.SetInt32(2, record.Address.ColumnDefId);
            row.SetInt32(3, record.TableDefId);
            SetNullableString(row, 4, value.ValueString);
            SetNullable(row, 5, value.ValueNumeric, static (r, i, v) => r.SetDecimal(i, v));
            SetNullable(row, 6, value.ValueDate, static (r, i, v) => r.SetDateTime(i, v));
            SetNullable(row, 7, value.ValueBool, static (r, i, v) => r.SetBoolean(i, v));

            // ⛔ Звужено до int навмисно: фізична колонка лишається `int`
            // (RegistryEntry.Id — long у CLR, конвертований у int лише для
            // зберігання, RegistryEntryConfiguration.cs:41). Сирий шлях повз
            // конвеєр EF `HasConversion<int?>()` потребує того самого
            // звуження, що й BulkCellLoader.
            SetNullable(row, 8, (int?)value.ValueRegistryEntryId, static (r, i, v) => r.SetInt32(i, v));
            SetNullable(row, 9, value.ValueUnitId, static (r, i, v) => r.SetInt32(i, v));
            row.SetBoolean(10, value.IsCalculated);
            row.SetBoolean(11, value.IsEmpty);

            yield return row;
        }
    }

    /// <summary>Значеннєве поле або <c>NULL</c> — без забутого <c>SetDBNull</c>.</summary>
    /// <typeparam name="T">Тип значення.</typeparam>
    /// <param name="row">Рядок табличного параметра.</param>
    /// <param name="ordinal">Номер колонки.</param>
    /// <param name="value">Значення або <c>null</c>.</param>
    /// <param name="set">Як покласти НЕпорожнє значення.</param>
    private static void SetNullable<T>(SqlDataRecord row, int ordinal, T? value, Action<SqlDataRecord, int, T> set)
        where T : struct
    {
        if (value.HasValue)
        {
            set(row, ordinal, value.Value);
        }
        else
        {
            row.SetDBNull(ordinal);
        }
    }

    /// <summary>Рядкове поле або <c>NULL</c>.</summary>
    /// <param name="row">Рядок табличного параметра.</param>
    /// <param name="ordinal">Номер колонки.</param>
    /// <param name="value">Значення або <c>null</c>.</param>
    /// <remarks>
    /// ⚠ Довжина НЕ перевіряється і не обрізається: колонка типу оголошена
    /// <c>nvarchar(max)</c> (<see cref="CellTvpShape"/>), тож задовге значення
    /// доїжджає до СУБД цілим і впирається у <c>nvarchar(1000)</c> самого
    /// стовпця — помилкою, а не огризком. Це другий рубіж <c>DAT-03</c>;
    /// перший — <c>ColumnDef.ValidateValue</c>.
    /// </remarks>
    private static void SetNullableString(SqlDataRecord row, int ordinal, string? value)
    {
        if (value is null)
        {
            row.SetDBNull(ordinal);
        }
        else
        {
            row.SetString(ordinal, value);
        }
    }

    /// <summary>Піднімає <c>ModifiedAt</c> у зачеплених рядках.</summary>
    /// <remarks>
    /// ⚠ ОБОВ'ЯЗКОВО. <c>RowVersion</c> у <c>doc.TableRow</c> росте від
    /// <c>UPDATE</c> самого рядка, а не від запису в <c>doc.CellValue</c>.
    /// Без цього «дотику» оптимістичне блокування тихо не працює: два
    /// користувачі правлять одні й ті самі комірки, обидва бачать незмінений
    /// <c>RowVersion</c>, і другий перезаписує першого (B04 §2.4).
    ///
    /// ⚠ Рядки, вже захоплені <see cref="ClaimRowsAsync"/>, сюди не
    /// потрапляють: той <c>UPDATE</c> підняв їм <c>ModifiedAt</c> ЗАРАЗОМ зі
    /// звіркою версії, і повторити його означало б зайвий прохід по тих самих
    /// рядках на шляху з бюджетом p95 150 мс на 100 комірок. Лишаються ті, чиєї
    /// версії ніхто не заявляв — насамперед ЩОЙНО СТВОРЕНІ рядки батчу: у них
    /// версії від чого відштовхуватись не було, а «дотик» потрібен так само.
    /// </remarks>
    private static async Task TouchRowsAsync(
        SqlConnection connection,
        SqlTransaction tx,
        List<CellChangeSet> sets,
        Dictionary<long, Dictionary<long, string>> newVersions,
        RowHold? hold,
        CancellationToken ct)
    {
        // ⚠ P8: як і захоплення — рядки всіх наборів, згруповані за періодом.
        var owner = new Dictionary<long, long>();
        var groups = new Dictionary<int, List<long>>();
        var unfiltered = new List<long>();
        var expected = new Dictionary<CellAddress, ExpectedCell>();
        var stale = new Dictionary<CellAddress, CellValueData?>();

        foreach (var set in sets)
        {
            var claimed = set.ExpectedRowVersions;
            var periodKey = PeriodKeyOf(set);
            var target = unfiltered;
            if (periodKey is not null && !groups.TryGetValue(periodKey.Value, out target))
            {
                target = [];
                groups[periodKey.Value] = target;
            }

            if (set.ExpectedCells is { Count: > 0 } cells)
            {
                var written = set.Upserts.ToDictionary(u => u.Address, u => u.Value);
                foreach (var (address, value) in cells)
                {
                    expected[address] = new ExpectedCell(value, written.GetValueOrDefault(address), set.AlreadyHeld);
                }
            }

            foreach (var id in set.TouchedRowIds)
            {
                if (claimed is { Count: > 0 } && claimed.ContainsKey(id))
                {
                    continue;
                }

                owner[id] = set.TableInstanceId;
                target!.Add(id);
            }
        }

        var expectedByRow = expected.ToLookup(e => (e.Key.PeriodKey.Value, e.Key.TableRowId));
        foreach (var (periodKey, pending) in LockOrder.Periods(groups, unfiltered))
        {
            if (pending.Count > 0)
            {
                await TouchGroupAsync(connection, tx, periodKey, pending, owner, newVersions, expectedByRow, stale, hold, ct)
                    .ConfigureAwait(false);
            }
        }

        if (stale.Count > 0)
        {
            throw StaleCells(sets, stale);
        }
    }

    /// <summary>A cell checked under the lock of its row.</summary>
    /// <param name="Value">The value the caller read.</param>
    /// <param name="Written">The value being written; <c>null</c> - the cell is being cleared.</param>
    /// <param name="AlreadyHeld">Where to note that the cell holds the written value already.</param>
    private sealed record ExpectedCell(CellValueData? Value, CellValueData? Written, ISet<CellAddress>? AlreadyHeld);

    /// <summary>Somebody has changed a cell since the user saw it; the first set in the order of the input is named.</summary>
    private static ConcurrencyConflictException StaleCells(
        List<CellChangeSet> sets, Dictionary<CellAddress, CellValueData?> stale)
    {
        var culprit = sets.First(s => s.ExpectedCells is { } cells && cells.Keys.Any(stale.ContainsKey));
        var rows = stale.Keys.Select(a => (a.PeriodKey.Value, a.TableRowId)).Distinct().Count()
            .ToString(CultureInfo.InvariantCulture);

        return new ConcurrencyConflictException(
            ErrorCodes.CellConflict,
            $"Cells changed since they were read: {stale.Count}, rows: {rows}.",
            new Dictionary<string, object?>
            {
                [CellChangeSet.StaleCellsDetail] = stale,
                ["messageKey"] = "err.ECR-CELL-0409.batchStale",
                ["rowCount"] = rows,
                ["tableInstanceId"] = culprit.TableInstanceId.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>«Дотик» рядків однієї групи періоду — по чанку на запит.</summary>
    private static async Task TouchGroupAsync(
        SqlConnection connection,
        SqlTransaction tx,
        int? periodKey,
        List<long> pending,
        Dictionary<long, long> owner,
        Dictionary<long, Dictionary<long, string>> newVersions,
        ILookup<(int PeriodKey, long TableRowId), KeyValuePair<CellAddress, ExpectedCell>> expected,
        Dictionary<CellAddress, CellValueData?> stale,
        RowHold? hold,
        CancellationToken ct)
    {
        // ⛔ AN-139: рядки — за зростанням Id (як і в захопленні); порядок входу тут був довільним.
        pending = [.. pending.Distinct().Order()];
        LockOrder.Trace(() => $"touch p={periodKey?.ToString(CultureInfo.InvariantCulture) ?? "-"} ids={string.Join(',', pending)}");

        foreach (var chunk in pending.Chunk(ParameterChunkSize))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;

            var ids = new StringBuilder();
            for (var i = 0; i < chunk.Length; i++)
            {
                if (i > 0)
                {
                    ids.Append(',');
                }

                ids.Append(CultureInfo.InvariantCulture, $"@i{i}");
                AddInt64(command, $"@i{i}", chunk[i]);
            }

            var periodFilter = periodKey is null ? string.Empty : "PeriodKey = @pk AND ";
            if (periodKey is not null)
            {
                AddInt32(command, "@pk", periodKey.Value);
            }

            // ⚠ `WR-04` п. 4: `OUTPUT … INTO` (як у захопленні вище, з тієї ж
            // причини — голий OUTPUT ламається від першого тригера) — нові версії
            // нових рядків і рядків без заявленої версії приходять тим самим
            // зверненням, без читання після коміту.
            command.CommandText = $"""
                DECLARE @touched TABLE (Id bigint PRIMARY KEY, RowVersion binary(8) NOT NULL);
                UPDATE doc.TableRow SET ModifiedAt = SYSUTCDATETIME()
                OUTPUT inserted.Id, inserted.RowVersion INTO @touched (Id, RowVersion)
                WHERE {periodFilter}Id IN ({ids});
                SELECT Id, RowVersion FROM @touched;
                """;

            // The expected cells of these rows are read in the same command, AFTER the UPDATE: it holds the rows until the
            // commit, and everyone who writes an entered cell locks its row first. So this read (a statement of its own,
            // with a fresh snapshot) sees the last committed value, and nobody can change it before ours is written.
            // A read before the lock would let two writers both find the old value.
            // It starts from the rows just touched, not from lists of rows and columns (see CellsOfRowsSql).
            var wanted = periodKey is { } period ? chunk.SelectMany(id => expected[(period, id)]).ToList() : [];
            if (wanted.Count > 0)
            {
                var columnIds = wanted.Select(e => e.Key.ColumnDefId).Distinct().Order().ToArray();
                var columns = string.Join(',', columnIds.Select((_, i) => $"@c{i.ToString(CultureInfo.InvariantCulture)}"));
                for (var i = 0; i < columnIds.Length; i++)
                {
                    AddInt32(command, $"@c{i.ToString(CultureInfo.InvariantCulture)}", columnIds[i]);
                }

                command.CommandText += $"""

                    SELECT c.TableRowId, c.ColumnDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                           CAST(c.ValueRegistryEntryId AS bigint), c.ValueUnitId, c.IsCalculated, c.IsEmpty
                      FROM @touched AS t
                     INNER LOOP JOIN doc.CellValue AS c ON c.PeriodKey = @pk AND c.TableRowId = t.Id
                     WHERE c.ColumnDefId IN ({columns});
                    """;
            }

            hold?.Attach(command);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.GetInt64(0);
                newVersions[owner[id]][id] = Convert.ToBase64String(reader.GetFieldValue<byte[]>(1));
            }

            if (wanted.Count == 0)
            {
                continue;
            }

            await reader.NextResultAsync(ct).ConfigureAwait(false);
            var stored = await ReadStoredAsync(reader, new PeriodKey(periodKey!.Value), ct).ConfigureAwait(false);
            foreach (var (address, cell) in wanted)
            {
                var now = stored.GetValueOrDefault(address);
                if (now is { IsCalculated: true } || SeenCellValue.Same(cell.Value, now))
                {
                    continue;
                }

                // Changed, but to the very value being written (a repeat while the first save is still committing).
                if (SeenCellValue.Same(cell.Written, now))
                {
                    cell.AlreadyHeld?.Add(address);
                }
                else
                {
                    stale[address] = now;
                }
            }
        }
    }

    /// <summary>Cell values of the second result of the touch command.</summary>
    private static async Task<Dictionary<CellAddress, CellValueData>> ReadStoredAsync(
        SqlDataReader reader, PeriodKey periodKey, CancellationToken ct)
    {
        var stored = new Dictionary<CellAddress, CellValueData>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            stored[new CellAddress(periodKey, reader.GetInt64(0), reader.GetInt32(1))] = new CellValueData
            {
                ValueString = reader.IsDBNull(2) ? null : reader.GetString(2),
                ValueNumeric = reader.IsDBNull(3) ? null : reader.GetDecimal(3),
                ValueDate = reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                ValueBool = reader.IsDBNull(5) ? null : reader.GetBoolean(5),
                ValueRegistryEntryId = reader.IsDBNull(6) ? null : reader.GetInt64(6),
                ValueUnitId = reader.IsDBNull(7) ? null : reader.GetInt32(7),
                IsCalculated = reader.GetBoolean(8),
                IsEmpty = reader.GetBoolean(9),
            };
        }

        return stored;
    }

    /// <summary><c>int</c> зі сталою сигнатурою.</summary>
    /// <param name="command">Команда.</param>
    /// <param name="name">Ім'я параметра.</param>
    /// <param name="value">Значення.</param>
    /// <remarks>
    /// ⚠ <c>AddWithValue</c> для <c>int</c> дає <b>ту саму</b> сигнатуру, тож
    /// заміна тут нічого не прискорює. Вона потрібна для іншого: у цьому файлі
    /// не лишається жодного <c>AddWithValue</c>, і «додав параметр по-старому»
    /// стає видно очима, а не через замір кешу планів через півроку.
    /// </remarks>
    private static void AddInt32(SqlCommand command, string name, int value)
        => command.Parameters.Add(name, SqlDbType.Int).Value = value;

    /// <summary><c>bigint</c> зі сталою сигнатурою.</summary>
    /// <param name="command">Команда.</param>
    /// <param name="name">Ім'я параметра.</param>
    /// <param name="value">Значення.</param>
    private static void AddInt64(SqlCommand command, string name, long value)
        => command.Parameters.Add(name, SqlDbType.BigInt).Value = value;

}
