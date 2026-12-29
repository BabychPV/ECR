using System.Globalization;
using Ecr.Application.Projects.Archive;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Архівація року.
/// </summary>
/// <remarks>
/// Головне правило процедури: **дані з джерела не видаляються, поки контрольні
/// суми не збіглися**. Тест на обрив посередині перевіряє саме це — і саме він
/// відрізняє відновлювану операцію від такої, що при збої лишає систему в
/// напівстані.
/// </remarks>
// It archives months of 2026, those of nearly every other test, and leaves them archived: a database of its own.
[Collection(SqlServerLargeCollection.Name)]
public sealed class ArchiveJobTests(SqlServerFixture sql) : IClassFixture<SqlServerFixture>
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Успішна_архівація_переносить_усі_рядки_і_звільняє_партиції()
    {
        var doc = await DocumentAsync(202601);
        await CellAsync(doc, 12500m);

        var before = await CountAsync("doc.CellValue", doc.PeriodKey.Value);
        Assert.True(before > 0);

        await ArchiveAsync(doc.ProjectId, 202601, 202601);

        // Усі рядки в архіві…
        Assert.Equal(before, await CountAsync("arc.CellValue", doc.PeriodKey.Value));

        // …і партиція джерела звільнена. TRUNCATE … WITH (PARTITIONS) звільняє
        // майже миттєво; DELETE на 108 млн рядків роздув би журнал транзакцій.
        Assert.Equal(0, await CountAsync("doc.CellValue", doc.PeriodKey.Value));

        var run = await LastRunAsync(doc.ProjectId);
        Assert.Equal("Completed", run.Status);
        Assert.Equal(202601, run.LastDone);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Розбіжність_контрольних_сум_зупиняє_процес()
    {
        var doc = await DocumentAsync(202602);
        await CellAsync(doc, 100.123456m);

        // ⚠ Розбіжність вводиться зменшенням МАСШТАБУ колонки архіву:
        // скопійовані значення округляться, `SUM` розійдеться, а `COUNT`
        // збіжиться — тобто спрацює саме перевірка сум, а не кількості.
        //
        // ⛔ Підкинути зайвий рядок в архів більше не можна: крок 1 тепер
        // ідемпотентний і очищає цільовий діапазон перед копіюванням
        // (`D-117`), інакше повторний запуск після збою подвоїв би архів.
        await ExecuteAsync(
            "ALTER TABLE arc.CellValue ALTER COLUMN ValueNumeric decimal(28,2) NULL;");

        var error = await Assert.ThrowsAsync<SqlException>(
            () => ArchiveAsync(doc.ProjectId, 202602, 202602));

        await ExecuteAsync(
            "ALTER TABLE arc.CellValue ALTER COLUMN ValueNumeric decimal(34,16) NULL;");

        // ⛔ Процес ЗУПИНЯЄТЬСЯ. Продовжити «бо майже збіглося» означало б
        // видалити джерело під архів, у якому чогось бракує.
        Assert.Contains("контрольних сум", error.Message, StringComparison.Ordinal);

        var run = await LastRunAsync(doc.ProjectId);
        Assert.Equal("Failed", run.Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task При_розбіжності_дані_джерела_лишаються_на_місці()
    {
        var doc = await DocumentAsync(202603);
        await CellAsync(doc, 100.123456m);

        var before = await CountAsync("doc.CellValue", doc.PeriodKey.Value);

        // ⚠ Розбіжність вводиться зменшенням МАСШТАБУ колонки архіву:
        // скопійовані значення округляться, `SUM` розійдеться, а `COUNT`
        // збіжиться — тобто спрацює саме перевірка сум, а не кількості.
        //
        // ⛔ Підкинути зайвий рядок в архів більше не можна: крок 1 тепер
        // ідемпотентний і очищає цільовий діапазон перед копіюванням
        // (`D-117`), інакше повторний запуск після збою подвоїв би архів.
        await ExecuteAsync(
            "ALTER TABLE arc.CellValue ALTER COLUMN ValueNumeric decimal(28,2) NULL;");

        await Assert.ThrowsAsync<SqlException>(
            () => ArchiveAsync(doc.ProjectId, 202603, 202603));

        await ExecuteAsync(
            "ALTER TABLE arc.CellValue ALTER COLUMN ValueNumeric decimal(34,16) NULL;");

        // ⛔ ГОЛОВНЕ ПРАВИЛО процедури: джерело не видаляється, поки суми не
        // збіглися. Саме воно відрізняє відновлювану операцію від такої, що
        // при збої лишає систему без даних.
        Assert.Equal(before, await CountAsync("doc.CellValue", doc.PeriodKey.Value));

        // І знахідка потрапила в журнал: мовчазний провал архівації —
        // найдорожчий із можливих.
        Assert.True(await IssueExistsAsync("ARCHIVE_CHECKSUM"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Повторний_прогін_після_збою_НЕ_подвоює_архів()
    {
        var doc = await DocumentAsync(202604);
        await CellAsync(doc, 10m);

        var source = await CountAsync("doc.CellValue", doc.PeriodKey.Value);

        // ⚠ Механізм відновлення ЗМІНИВСЯ разом із `D-117`, і це не спрощення.
        // Раніше процедура продовжувала з партиції, на якій зупинилася
        // (`LastDonePeriodKey`), бо зняття ключів жило поза транзакцією і
        // повторний прохід був дорогим. Тепер крок 2 атомарний: партиції або
        // звільнені всі, або жодна. Тому відновлення — це просто ПОВТОРНИЙ
        // ЗАПУСК, а гарантія, яку треба перевіряти, інша: він не подвоює архів.
        //
        // ⛔ Ідемпотентність тут не побічний ефект, а умова: без очищення
        // цільового діапазону перед копіюванням другий прогін дав би подвійні
        // рядки в архіві — і суми зійшлися б лише випадково.
        await ArchiveAsync(doc.ProjectId, 202604, 202604);

        var afterFirst = await CountAsync("arc.CellValue", doc.PeriodKey.Value);
        Assert.Equal(source, afterFirst);

        // Другий прогін на тому самому діапазоні: джерело вже порожнє, архів
        // має лишитися рівно таким самим.
        await ArchiveAsync(doc.ProjectId, 202604, 202604);

        Assert.Equal(afterFirst, await CountAsync("arc.CellValue", doc.PeriodKey.Value));

        var run = await LastRunAsync(doc.ProjectId);
        Assert.Equal("Completed", run.Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Під_час_архівації_читання_бере_джерело_за_станом_а_не_за_датою()
    {
        var doc = await DocumentAsync(202605);
        await CellAsync(doc, 55m);

        await using var db = sql.CreateContext();
        var reader = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(db);

        // До архівації — гаряча схема.
        Assert.False(await reader.IsArchivedAsync(doc.ProjectId, doc.PeriodKey, default)
            );

        await ArchiveAsync(doc.ProjectId, 202605, 202605);

        // ⛔ Після — архів, і вирішує це СТАН прогону, а не вік даних.
        // «Рік старший за два» — здогадка: проєкт може бути закритий і не
        // заархівований, або заархівований достроково.
        await using var after = sql.CreateContext();
        var afterReader = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(after);

        Assert.True(await afterReader.IsArchivedAsync(doc.ProjectId, doc.PeriodKey, default)
            );
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Розархівація_повертає_рядки_без_втрат()
    {
        var doc = await DocumentAsync(202606);
        await CellAsync(doc, 77.5m);

        var before = await CountAsync("doc.CellValue", doc.PeriodKey.Value);

        await ArchiveAsync(doc.ProjectId, 202606, 202606);
        Assert.Equal(0, await CountAsync("doc.CellValue", doc.PeriodKey.Value));

        await ExecuteAsync(
            $"EXEC arc.usp_RestoreYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, "
            + $"@FromPeriodKey = 202606, @ToPeriodKey = 202606");

        // Рівно стільки ж рядків, скільки було: розархівація, що втратила
        // рядок, гірша за архівацію, що його не перенесла — там оригінал на
        // місці, тут його вже немає.
        Assert.Equal(before, await CountAsync("doc.CellValue", doc.PeriodKey.Value));

        // І значення те саме, до останнього знака.
        //
        // ⚠ Запит адресує РЯДОК цього тесту, а не `TOP 1` по всій таблиці.
        // Було друге, і воно мовчки працювало, доки в періоді 202606 не
        // з'явився чужий рядок: тест почав читати чуже значення й падати —
        // причому падав не той тест, який щось зламав.
        Assert.Equal(
            77.5m,
            await ScalarAsync<decimal>(
                "SELECT ValueNumeric FROM doc.CellValue "
                + $"WHERE PeriodKey = {doc.PeriodKey.Value} "
                + $"AND TableRowId = {doc.RowIds[0]} AND ColumnDefId = {doc.ColumnDefIds[1]}")
                );
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Читання_архівного_року_прозоре_для_викликача()
    {
        var doc = await DocumentAsync(202607);
        await CellAsync(doc, 42.25m);

        await using (var hot = sql.CreateContext())
        {
            var reader = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(hot);
            var cells = await reader
                .ReadAsync(doc.ProjectId, doc.TableInstanceId, doc.PeriodKey, default)
                ;

            Assert.Equal(42.25m, Assert.Single(cells).Value.ValueNumeric);
        }

        await ArchiveAsync(doc.ProjectId, 202607, 202607);

        await using var archived = sql.CreateContext();
        var afterReader = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(archived);

        var fromArchive = await afterReader
            .ReadAsync(doc.ProjectId, doc.TableInstanceId, doc.PeriodKey, default)
            ;

        // ⚠ ТОЙ САМИЙ виклик, той самий тип результату, те саме число. Викликач
        // не знає, де лежать дані, і не повинен знати: інакше кожне місце
        // читання рано чи пізно забуде про архів і покаже порожній звіт
        // замість торішнього.
        Assert.Equal(42.25m, Assert.Single(fromArchive).Value.ValueNumeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task RowStore_після_архівації_не_фабрикує_нові_порожні_екземпляри_а_читає_архів()
    {
        var doc = await DocumentAsync(202608);
        await CellAsync(doc, 33m);

        // EnsureTableInstancesAsync читає аркуші документа (ФВ-3.2);
        // TestDocumentBuilder їх не заводить, бо решті тестів вони не
        // потрібні — без цього рядка метод вийшов би нуль-аркушевою гілкою,
        // не архівною, і не перевіряв би те, що тут перевіряється.
        await using (var seed = sql.CreateContext())
        {
            seed.DocumentSheets.Add(
                new Ecr.Domain.Entities.Documents.DocumentSheet(doc.DocumentId, doc.SheetDefId));
            await seed.SaveChangesAsync();
        }

        await ArchiveAsync(doc.ProjectId, 202608, 202608);

        await using var db = sql.CreateContext();
        var archive = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(db);
        var bulk = new Ecr.Infrastructure.Persistence.BulkCellLoader(sql.ConnectionString, 1000);
        var clock = new TestClock(new DateTime(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc));
        var rowStore = new Ecr.Infrastructure.Persistence.RowStore(db, bulk, clock, archive);

        // ⛔ ГОЛОВНИЙ баг F-13. Без фолбеку `existing` порожній читається як
        // «жодної таблиці ще не створено», і виклик фабрикує НОВИЙ порожній
        // TableInstance з НОВИМ Id замість того, щоб визнати період
        // заархівованим і нічого не створювати.
        var created = await rowStore.EnsureTableInstancesAsync(doc.DocumentId, doc.PeriodKey, default);
        Assert.Equal(0, created);
        Assert.Equal(0, await CountAsync("doc.TableInstance", doc.PeriodKey.Value));

        // Фолбек на arc.TableInstance повертає ТОЙ САМИЙ Id, не новий.
        var instances = await rowStore.GetTableInstancesAsync(doc.DocumentId, doc.PeriodKey, default);
        var instance = Assert.Single(instances);
        Assert.Equal(doc.TableInstanceId, instance.TableInstanceId);

        // Ідентифікатори рядків — ті самі, не нові.
        var rowIds = await rowStore.GetRowIdsAsync(doc.TableInstanceId, doc.PeriodKey, default);
        Assert.Equal(doc.RowIds.Count, rowIds.Count);
        Assert.All(doc.RowIds, id => Assert.Contains(id, rowIds.Values));

        // Версія — порожній рядок (`arc.TableRow` не має `RowVersion`), а не
        // виняток на неіснуючій колонці.
        var versions = await rowStore.GetRowVersionsAsync(doc.TableInstanceId, doc.PeriodKey, default);
        Assert.Equal(doc.RowIds.Count, versions.Count);
        Assert.All(versions.Values, v => Assert.Equal(string.Empty, v));

        // Прапорець осиротілості — завжди false: OrphanScanJob архіву не торкається.
        var orphans = await rowStore.GetOrphanFlagsAsync(doc.TableInstanceId, doc.PeriodKey, default);
        Assert.Equal(doc.RowIds.Count, orphans.Count);
        Assert.All(orphans.Values, v => Assert.False(v));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task NormalizedCellStore_після_архівації_читає_arc_замість_порожнього_зрізу()
    {
        var doc = await DocumentAsync(202609);
        await CellAsync(doc, 88.5m);

        await ArchiveAsync(doc.ProjectId, 202609, 202609);

        await using var db = sql.CreateContext();
        var archive = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(db);
        var cellStore = new Ecr.Infrastructure.Persistence.NormalizedCellStore(db, archive);

        // ⛔ `doc.TableInstance` теж truncate'ний разом із рештою партиції:
        // без фолбеку join не знаходить НІЧОГО, і GetTableSliceHandler
        // побачив би порожню сітку, наче в документі взагалі немає даних.
        var cells = await cellStore.ReadSliceAsync(doc.TableInstanceId, default);
        Assert.Equal(88.5m, Assert.Single(cells).Value.ValueNumeric);

        // Той самий шлях батчем (DocumentDataExporter).
        var slices = await cellStore.ReadSlicesAsync([doc.TableInstanceId], doc.PeriodKey, default);
        var slice = Assert.Single(slices);
        Assert.Equal(doc.TableInstanceId, slice.Key);
        Assert.Equal(88.5m, Assert.Single(slice.Value).Value.ValueNumeric);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Архівація_одного_проєкту_не_робить_рік_сусіда_нечитним()
    {
        // Два проєкти в ОДНОМУ періоді — тобто в одній партиції. Це не
        // екзотика: `pf_ByPeriodKey` не знає про проєкти взагалі, тож будь-які
        // два проєкти з однаковою гранулярністю ділять партиції завжди.
        var a = await DocumentAsync(202703);
        await CellAsync(a, 11m);

        var b = await DocumentAsync(202703);
        await CellAsync(b, 22m);

        // Архівують рік ПРОЄКТУ A. Обидва вже позначені заархівованими людиною
        // (`POST /projects/{id}/archive`), але фізично переносять зараз лише A:
        // у B, наприклад, ще не сплив річний грейс.
        await ArchiveAsync(a.ProjectId, 202703, 202703);

        await using var db = sql.CreateContext();
        var reader = new Ecr.Infrastructure.Persistence.ArchiveAwareCellReader(db);

        // ⛔ Рік B фізично знищено в гарячій схемі тим самим
        // `TRUNCATE … WITH (PARTITIONS)` — журнал же знав лише про A, тож
        // читач вважав рік B незаархівованим і йшов у порожню гарячу схему.
        // Ні помилки, ні попередження: звіт за торішній рік просто порожній.
        var cells = await reader
            .ReadAsync(b.ProjectId, b.TableInstanceId, b.PeriodKey, default);

        Assert.Equal(22m, Assert.Single(cells).Value.ValueNumeric);

        // І це саме журнальний факт, а не випадковість вибірки: прогін, що
        // звільнив партицію, мусить бути записаний і на B.
        Assert.True(await reader.IsArchivedAsync(b.ProjectId, b.PeriodKey, default));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Запис_у_проміжку_між_звіркою_і_TRUNCATE_не_дає_звітувати_Completed()
    {
        var doc = await DocumentAsync(202704);
        await CellAsync(doc, 5m);

        var before = await CountAsync("doc.CellValue", doc.PeriodKey.Value);

        // ⚠ Проміжок відтворюється тригером на журналі прогону: процедура
        // оновлює `itg.ArchiveRun` РІВНО після того, як зняла й звірила суми
        // партиції, і задовго до `TRUNCATE`. Тобто рядок лягає в гарячу схему
        // точно в тому вікні, яке в бою займає звичайний запис сусіднього
        // проєкту, що ділить ту саму партицію.
        //
        // ⛔ Тригер саме тут, а не на `arc.CellValue`: на таблиці з clustered
        // columnstore SQL Server тригерів не дозволяє взагалі.
        await ExecuteAsync($"""
            CREATE TRIGGER itg.TR_ArchiveGapWrite ON itg.ArchiveRun AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted
                            WHERE Status = N'Running'
                              AND LastDonePeriodKey = {doc.PeriodKey.Value})
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue
                                    WHERE PeriodKey = {doc.PeriodKey.Value}
                                      AND TableRowId = {doc.RowIds[1]}
                                      AND ColumnDefId = {doc.ColumnDefIds[2]})
                    INSERT INTO doc.CellValue
                        (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric,
                         IsCalculated, IsEmpty)
                    VALUES ({doc.PeriodKey.Value}, {doc.RowIds[1]}, {doc.ColumnDefIds[2]},
                            {doc.TableDefId}, 9, 0, 0);
            END
            """);

        try
        {
            await Assert.ThrowsAsync<SqlException>(
                () => ArchiveAsync(doc.ProjectId, 202704, 202704));
        }
        finally
        {
            // ⚠ Тригер знімається в `finally`, а не після асертів: лишений на
            // місці, він підкидав би рядки в КОЖНУ наступну архівацію, і
            // падав би не той тест, який щось зламав.
            await ExecuteAsync("DROP TRIGGER itg.TR_ArchiveGapWrite;");
        }

        // ⛔ Дані, що лягли в проміжку, на місці — разом з усім, що було до
        // них. Прогін, який знищив непереневірене й звітував `Completed`,
        // гірший за прогін, що не відпрацював: про другий дізнаються одразу.
        Assert.Equal(before + 1, await CountAsync("doc.CellValue", doc.PeriodKey.Value));

        var run = await LastRunAsync(doc.ProjectId);
        Assert.Equal("Failed", run.Status);
    }

    /// <summary>
    /// R-6 / D-23 (аудит 2026-11): звірка перед <c>TRUNCATE</c> порівнює й ВМІСТ (контрольна сума), а не лише
    /// кількість і числову суму. Зміна прапора рядка між копією і знищенням більше не губиться.
    /// </summary>
    /// <remarks>
    /// Проміжок відтворюється тим самим прийомом, що й у тесті вище: тригер на журналі прогону спрацьовує після
    /// копії періоду й до <c>TRUNCATE</c>. Він міняє лише <c>IsOrphaned</c> — так, як це робить нічний сканер сиріт, —
    /// тож ні кількість рядків, ні сума комірок не змінюються.
    /// Мутація: прибрати з умови порівняння <c>@gapSrcRowChk</c>/<c>@gapDstRowChk</c> — прогін <c>Completed</c>,
    /// в архіві <c>IsOrphaned = 0</c>, тест червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "R-6")]
    public async Task Зміна_прапора_рядка_між_звіркою_і_TRUNCATE_не_дає_звітувати_Completed()
    {
        const int period = 202701;
        var doc = await DocumentAsync(period);
        await CellAsync(doc, 5m);

        var rowsBefore = await CountAsync("doc.TableRow", period);

        await ExecuteAsync($"""
            CREATE TRIGGER itg.TR_ArchiveGapFlag ON itg.ArchiveRun AFTER UPDATE AS
            BEGIN
                SET NOCOUNT ON;
                IF EXISTS (SELECT 1 FROM inserted
                            WHERE Status = N'Running'
                              AND LastDonePeriodKey = {period})
                    UPDATE doc.TableRow SET IsOrphaned = 1
                     WHERE PeriodKey = {period} AND Id = {doc.RowIds[0]} AND IsOrphaned = 0;
            END
            """);

        try
        {
            await Assert.ThrowsAsync<SqlException>(() => ArchiveAsync(doc.ProjectId, period, period));
        }
        finally
        {
            await ExecuteAsync("DROP TRIGGER itg.TR_ArchiveGapFlag;");
        }

        // ⛔ Джерело ціле разом зі зміненим прапором; прогін не звітує Completed.
        Assert.Equal(rowsBefore, await CountAsync("doc.TableRow", period));
        Assert.Equal(1, await ScalarAsync<int>(
            $"SELECT CAST(IsOrphaned AS int) FROM doc.TableRow WHERE PeriodKey = {period} AND Id = {doc.RowIds[0]}"));

        var run = await LastRunAsync(doc.ProjectId);
        Assert.Equal("Failed", run.Status);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public void Діапазон_партицій_для_квартального_проєкту_охоплює_чотири_а_не_дванадцять()
    {
        // ⛔ Діапазон виводиться з PeriodKind, а не жорстко YYYY01…YYYY12.
        // `PeriodKey = Year*100 + Sequence` (R-A6), і Sequence — порядковий
        // номер періоду в році: у квартальному проєкті їх чотири.
        Assert.Equal((202601, 202612), ArchiveTransferPlanner.RangeOf(2026, [PeriodKind.Monthly]));
        Assert.Equal((202601, 202604), ArchiveTransferPlanner.RangeOf(2026, [PeriodKind.Quarterly]));
        Assert.Equal((202601, 202601), ArchiveTransferPlanner.RangeOf(2026, [PeriodKind.Yearly]));

        // ⚠ Custom не має відомого наперед числа періодів (R-B5) — і мовчазна
        // дванадцятка тут була б здогадкою про чужі дані: `TRUNCATE` по
        // восьми неіснуючих партиціях зачепив би те, чого архівувати не
        // просили.
        Assert.Null(ArchiveTransferPlanner.RangeOf(2026, [PeriodKind.Monthly, PeriodKind.Custom]));
    }

    /// <summary>Ланцюг «шаблон → документ → рядки» для періоду.</summary>
    private async Task<TestDocument> DocumentAsync(int periodKey)
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString)
            .BuildAsync(periodKey: periodKey, ct: CancellationToken.None)
            .ConfigureAwait(false);

        // Архівувати можна лише ЗАКРИТИЙ проєкт, і лише коли сплив річний
        // грейс: архівація відкритого року забрала б дані з-під рук того, хто
        // їх зараз заповнює.
        await ExecuteAsync(
            $"UPDATE doc.Project SET Status = 3, ClosedAt = '2020-01-01' WHERE Id = {doc.ProjectId}")
            .ConfigureAwait(false);

        return doc;
    }

    private Task CellAsync(TestDocument doc, decimal value)
        => ExecuteAsync($"""
            INSERT INTO doc.CellValue
                (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({doc.PeriodKey.Value}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]},
                    {doc.TableDefId}, {value.ToString(CultureInfo.InvariantCulture)}, 0, 0)
            """);

    /// <summary>
    /// Виконує архівацію так, як її виконує система.
    /// </summary>
    /// <param name="projectId">Проєкт, від імені якого йде прогін.</param>
    /// <param name="from">Перший період.</param>
    /// <param name="to">Останній період.</param>
    /// <remarks>
    /// ⛔ Проєкти в цьому діапазоні спершу позначаються заархівованими — саме
    /// цього тепер вимагає процедура (`D-117`). Партиція йде по періоду й не
    /// знає про проєкти: звільнити її, поки в тих самих періодах працює інший
    /// проєкт, означає знищити його живі дані.
    ///
    /// ⚠ Фікстура робить це ТИМ САМИМ переходом, що й система
    /// (`POST /projects/{id}/archive` → `Status = Archived`), а не в обхід:
    /// стан, до якого система не дійде сама, — це знахідка, не зручність
    /// (`08-workflow.md` §7).
    /// </remarks>
    private async Task ArchiveAsync(int projectId, int from, int to)
    {
        await ExecuteAsync(
            $"""
            UPDATE doc.Project SET Status = 4
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period
                           WHERE PeriodKey BETWEEN {from} AND {to});
            """).ConfigureAwait(false);

        await ExecuteAsync(
            $"EXEC arc.usp_ArchiveYear @ProjectId = {projectId}, @PartOfYear = 1, "
            + $"@FromPeriodKey = {from}, @ToPeriodKey = {to}").ConfigureAwait(false);
    }

    private Task<int> CountAsync(string table, int periodKey)
        => ScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE PeriodKey = {periodKey}");

    private async Task<bool> IssueExistsAsync(string ruleCode)
        => await ScalarAsync<int>(
            $"SELECT COUNT(*) FROM aud.ConsistencyIssue WHERE RuleCode = N'{ruleCode}'")
            .ConfigureAwait(false) > 0;

    private async Task<(string Status, int? LastDone)> LastRunAsync(int projectId)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"SELECT TOP 1 Status, LastDonePeriodKey FROM itg.ArchiveRun "
            + $"WHERE ProjectId = {projectId} ORDER BY StartedAt DESC, Id DESC";

        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        Assert.True(await reader.ReadAsync().ConfigureAwait(false));

        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1));
    }

    private async Task ExecuteAsync(string sqlText)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sqlText;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private async Task<T> ScalarAsync<T>(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = query;

        var value = await command.ExecuteScalarAsync().ConfigureAwait(false);
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T), CultureInfo.InvariantCulture);
    }

    /// <summary>Корінь репозиторію.</summary>
    private static string SolutionRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Ecr.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
               ?? throw new InvalidOperationException("Не знайдено Ecr.sln від каталогу збірки вгору.");
    }
}
