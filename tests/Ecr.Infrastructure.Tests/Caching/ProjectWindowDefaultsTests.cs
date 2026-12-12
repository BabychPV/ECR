// tests/Ecr.Infrastructure.Tests/Caching/ProjectWindowDefaultsTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Caching;

/// <summary>
/// ✎ project-window (план 12.12, етап 2): системне типове <c>Projects.WindowOffsetDays</c> читається з
/// <c>sys_ecr.SystemSetting</c> і зрушує вікно ЛИШЕ проєктів без власного числа.
/// </summary>
/// <remarks>
/// Рішення — справжній шлях правки річних даних (<see cref="YearEditWindowFacts.Decide"/>): той самий момент (20.01.2027)
/// проєкт, що успадковує типове, бачить «закрито» після зміни 45 → 10, а проєкт із власними 45 — далі «пізня правка».
/// Мутація (локально): у <c>ProjectWindowDefaults.ReadAsync</c> ігнорувати рядок — червоне.
/// </remarks>
[Collection("SqlServer")]
public sealed class ProjectWindowDefaultsTests(SqlServerFixture sql)
{
    private static readonly DateTime Jan20 = new(2027, 1, 20, 6, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "project-window")]
    public async Task Зміна_системного_типового_зрушує_вікно_лише_проєктів_без_власного_числа()
    {
        try
        {
            await ClearSettingAsync();
            var builtin = await ReadAsync();
            Assert.Equal(ProjectWindowSettings.DefaultOffsetDays, builtin);
            Assert.Equal(PeriodState.Grace, Decide(own: null, builtin));
            Assert.Equal(PeriodState.Grace, Decide(own: 45, builtin));

            await SetSettingAsync("10");
            var changed = await ReadAsync();
            Assert.Equal(10, changed);
            Assert.Equal(PeriodState.Closed, Decide(own: null, changed));
            Assert.Equal(PeriodState.Grace, Decide(own: 45, changed));

            // Рядок, зіпсований руками, не робить вікно від'ємним: діє 45.
            await SetSettingAsync("-3");
            Assert.Equal(ProjectWindowSettings.DefaultOffsetDays, await ReadAsync());
        }
        finally
        {
            await ClearSettingAsync();
        }
    }

    private static PeriodState? Decide(int? own, int systemDefault)
        => YearEditWindowFacts.Decide(
            ProjectTemplateRuleKind.WholeWindowYearData, ProjectStatus.Active, PeriodKind.Monthly, own, systemDefault, "Asia/Atyrau",
            2026, Jan20);

    private async Task<int> ReadAsync()
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
        return await ProjectWindowDefaults.ReadAsync(db, CancellationToken.None);
    }

    private async Task SetSettingAsync(string value)
    {
        await ClearSettingAsync();
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO sys_ecr.SystemSetting ([Key], Value, Description, ModifiedAt, ModifiedByUserId) "
            + "VALUES (@k, @v, N'test', SYSUTCDATETIME(), 0)";
        command.Parameters.AddWithValue("@k", ProjectWindowSettings.OffsetDaysKey);
        command.Parameters.AddWithValue("@v", value);
        await command.ExecuteNonQueryAsync();
    }

    private async Task ClearSettingAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sys_ecr.SystemSetting WHERE [Key] = @k";
        command.Parameters.AddWithValue("@k", ProjectWindowSettings.OffsetDaysKey);
        await command.ExecuteNonQueryAsync();
    }
}
