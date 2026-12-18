// tests/Ecr.Infrastructure.Tests/Jobs/RecalcScopeConnectionTests.cs
using System.Data;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ CALC-ENGINE-PERF 18.12 (крок 7): область задачі чи гілки перерахунку (<see cref="RecalcCommandTimeout.Apply"/>) тримає
/// ОДНЕ відкрите з'єднання на всі свої команди, а не відкриває й повертає його в пул на кожну (sp_reset_connection на кожне
/// повернення); кінець області (Dispose контексту) з'єднання закриває.
/// </summary>
/// <remarks>МУТАЦІЯ: прибрати OpenConnection з <c>HoldConnection</c> — червоний (5 відкриттів замість 1).</remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "CALC-ENGINE-PERF-7")]
public sealed class RecalcScopeConnectionTests(SqlServerFixture sql)
{
    [Fact]
    public async Task Без_Apply_кожна_команда_відкриває_зєднання_з_Apply_одне_на_область()
    {
        Assert.Equal(5, await OpensAsync(apply: false));
        Assert.Equal(1, await OpensAsync(apply: true));
    }

    [Fact]
    public async Task Кінець_області_закриває_зєднання()
    {
        var db = sql.CreateContext();
        var connection = db.Database.GetDbConnection();
        var timeout = new RecalcCommandTimeout(db, RecalcCommandTimeoutPolicy.From(180));
        timeout.Apply();
        Assert.Equal(ConnectionState.Closed, connection.State);
        timeout.HoldConnection();
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(180, db.Database.GetCommandTimeout());

        await db.DisposeAsync();
        Assert.Equal(ConnectionState.Closed, connection.State);
    }

    private async Task<int> OpensAsync(bool apply)
    {
        await using var db = sql.CreateContext();
        var opens = 0;
        db.Database.GetDbConnection().StateChange += (_, e) =>
        {
            if (e.CurrentState == ConnectionState.Open)
            {
                opens++;
            }
        };

        if (apply)
        {
            var timeout = new RecalcCommandTimeout(db, RecalcCommandTimeoutPolicy.From(180));
            timeout.Apply();
            timeout.HoldConnection();
        }

        for (var i = 0; i < 5; i++)
        {
            _ = await db.Database.SqlQuery<int>($"SELECT 1 AS Value").ToListAsync();
        }

        return opens;
    }
}
