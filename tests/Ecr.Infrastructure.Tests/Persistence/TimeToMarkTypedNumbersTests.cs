// tests/Ecr.Infrastructure.Tests/Persistence/TimeToMarkTypedNumbersTests.cs
using System.Data.Common;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Marking the typed numbers of a returned project takes about a minute for each hundred thousand of them. By the button it ran with the limit of
/// ordinary commands, so a large project ended in an error each time and could never be opened. The step has a limit of its own.
/// </summary>
/// <remarks>Mutations: leave the limit of the connection; do not put it back; take the longer limit of the night away.</remarks>
[Collection("SqlServer")]
public sealed class TimeToMarkTypedNumbersTests(SqlServerFixture sql)
{
    /// <param name="before">The limit the caller has, in seconds; 0 - none.</param>
    /// <param name="expected">The limit of the marking.</param>
    [Theory]
    [InlineData(60, DocumentVersionMigrationStore.ApplyCommandTimeoutSeconds)]
    [InlineData(ArchiveJob.CommandTimeoutSeconds, ArchiveJob.CommandTimeoutSeconds)]
    [InlineData(0, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "F190")]
    public async Task The_marking_has_a_time_limit_of_its_own(int before, int expected)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await builder.BuildAsync(columnCount: 2, rowCount: 1);
        await using (var arrange = builder.CreateContext())
        {
            _ = await CellSourceBindingTestKit.BindAsync(
                arrange, doc, doc.ColumnDefIds[1], await CellSourceBindingTestKit.RowKeyAsync(arrange, doc, 0));
        }

        var limits = new MarkingLimits();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(limits).Options);
        db.Database.SetCommandTimeout(before);

        await new FieldMapConversionStore(db).KeepHumanCellsOfReturnedMonthsAsync(
            doc.ProjectId, doc.PeriodKey.Value, doc.PeriodKey.Value, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        Assert.Equal((expected, (int?)before), (Assert.Single(limits.Seconds), db.Database.GetCommandTimeout()));
    }

    private sealed class MarkingLimits : DbCommandInterceptor
    {
        public List<int> Seconds { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO doc.CellFormulaOverride", StringComparison.Ordinal))
            {
                Seconds.Add(command.CommandTimeout);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
