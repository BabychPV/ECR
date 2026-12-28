// tests/Ecr.Infrastructure.Tests/Jobs/ArchiveSourcePurgeExclusionTests.cs
using System.Globalization;
using Ecr.Application.Sources.Deletion;
using Ecr.Domain.Entities.External;
using Ecr.Infrastructure.Persistence.Deletion;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ fx-source-delete-followups AC-3 (огляд L #1300): архів не вимагає погодження (проєкт архівують і з чернетками), тож
/// архівація не мусить обходити блокування стирання з кошика джерел. Дві сторони одного інваріанту «архів не бере
/// напівстертого»: (1) <c>arc.usp_ArchiveYear</c> відмовляє 50021, поки стирання почалося, нічого не копіюючи; (2) порція
/// стирання тримає <c>UPDLOCK, HOLDLOCK</c> на <c>Running</c>-рядках <c>itg.ArchiveRun</c> — новий прогін архівації не
/// стартує посеред порції, а після старту порція бачить його й стає під блок «архів».
/// Мутації: прибрати ЗАПОБІЖНИК 4 → червоний перший тест; прибрати <c>HOLDLOCK</c> у збирачі → червоний другий.
/// </summary>
[Collection("SqlServer")]
public sealed class ArchiveSourcePurgeExclusionTests(SqlServerFixture sql)
{
    private const int Period = 202706;
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-3")]
    public async Task Архівація_відмовляє_поки_йде_стирання_з_кошика_і_нічого_не_переносить()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1, ct: CancellationToken.None);
        await ExecuteAsync($"""
            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueNumeric, IsCalculated, IsEmpty)
            VALUES ({Period}, {doc.RowIds[0]}, {doc.ColumnDefIds[1]}, {doc.TableDefId}, {2.5m.ToString(CultureInfo.InvariantCulture)}, 0, 0);
            UPDATE doc.Project SET Status = 4, ClosedAt = '2020-01-01'
             WHERE Id IN (SELECT DISTINCT ProjectId FROM doc.Period WHERE PeriodKey = {Period});
            """);
        var hotBefore = await ScalarAsync($"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {Period}");
        var deletionId = await PurgingDeletionAsync();
        try
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(
                $"EXEC arc.usp_ArchiveYear @ProjectId = {doc.ProjectId}, @PartOfYear = 1, @FromPeriodKey = {Period}, @ToPeriodKey = {Period};"));

            Assert.Equal(50021, error.Number);
            Assert.Contains($"#{deletionId}", error.Message, StringComparison.Ordinal);
            Assert.Equal(hotBefore, await ScalarAsync($"SELECT COUNT(*) FROM doc.CellValue WHERE PeriodKey = {Period}"));
            Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM arc.CellValue WHERE PeriodKey = {Period} AND TableRowId = {doc.RowIds[0]}"));
            Assert.Equal(0, await ScalarAsync($"SELECT COUNT(*) FROM doc.Project WHERE Id = {doc.ProjectId} AND IsArchiving = 1"));
            Assert.Equal(1, await ScalarAsync(
                $"SELECT COUNT(*) FROM itg.ArchiveRun WHERE ProjectId = {doc.ProjectId} AND Status = N'Failed' AND ErrorMessage LIKE N'%#{deletionId}%'"));
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM ext.SourceDeletion WHERE Id = {deletionId};");
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "SRC-DEL-AC-3")]
    public async Task Порція_стирання_тримає_старт_архівації_а_після_старту_стає_під_блок()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Period, rowCount: 1, ct: CancellationToken.None);
        var from = 209_901 + Random.Shared.Next(0, 50) * 100;
        var insert = $"""
            SET LOCK_TIMEOUT 2000;
            INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
            VALUES ({doc.ProjectId}, N'ToArchive', {from}, {from + 11}, SYSUTCDATETIME(), N'Running');
            """;
        var clock = new FixedClock(DateTime.UtcNow);
        var scope = new SourceDeletionScope(SourceDeletionKind.CalcSubject, 1, "X", "X", "v", null, [], [1], null);
        try
        {
            // Порція: транзакція зі збирачем блоків — поки вона жива, прогін архівації не вставить свій рядок Running.
            await using (var db = sql.CreateContext())
            {
                await using var tx = await db.Database.BeginTransactionAsync();
                await new ArchiveTransferRunningProvider(db, clock).ContributeAsync(new SourceDeleteImpactBuilder(scope), default);

                var blocked = await Assert.ThrowsAsync<SqlException>(() => ExecuteAsync(insert));
                Assert.Equal(1222, blocked.Number); // lock request time out

                await tx.CommitAsync();
            }

            // Порція закомітилась — прогін стартує; наступна порція бачить його і стає під блок «архів».
            await ExecuteAsync(insert);
            await using (var db = sql.CreateContext())
            {
                var impact = new SourceDeleteImpactBuilder(scope);
                await new ArchiveTransferRunningProvider(db, clock).ContributeAsync(impact, default);
                var blocker = Assert.Single(impact.Blockers);
                Assert.Equal(SourceDeleteKeys.Archived, blocker.Key);
                Assert.Contains(blocker.Items, i => i.Code == $"{from}..{from + 11}" && i.Status == "Running");
            }

            // Обірваний прогін (Running понад добу) — не блок.
            await using (var db = sql.CreateContext())
            {
                var impact = new SourceDeleteImpactBuilder(scope);
                await new ArchiveTransferRunningProvider(db, new FixedClock(DateTime.UtcNow.AddHours(25))).ContributeAsync(impact, default);
                Assert.DoesNotContain(impact.Blockers.SelectMany(b => b.Items), i => i.Code == $"{from}..{from + 11}");
            }
        }
        finally
        {
            await ExecuteAsync($"DELETE FROM itg.ArchiveRun WHERE FromPeriodKey = {from} AND ToPeriodKey = {from + 11};");
        }
    }

    private async Task<int> PurgingDeletionAsync()
    {
        await using var db = sql.CreateContext();
        var row = new SourceDeletion(
            SourceDeletionKind.DataSource, 800_000_000 + Random.Shared.Next(1_000_000), "AC3-PURGING", "AC3-PURGING", Now.AddDays(-31), 1,
            "AC-3 test", new string('a', 64), "{}", "{}", Now.AddDays(-1));
        db.SourceDeletions.Add(row);
        await db.SaveChangesAsync();
        await db.SourceDeletions.Where(d => d.Id == row.Id).ExecuteUpdateAsync(u => u
            .SetProperty(d => d.State, SourceDeletionState.Purging)
            .SetProperty(d => d.PurgeStartedAt, Now));
        return row.Id;
    }

    private async Task<int> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        return (int)(await command.ExecuteScalarAsync(CancellationToken.None))!;
    }

    private async Task ExecuteAsync(string text)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = text;
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    private sealed class FixedClock(DateTime now) : Domain.Abstractions.IClock
    {
        public DateTime UtcNow => now;
    }
}
