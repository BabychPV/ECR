using Ecr.Application.Common;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// The screen of a source lists the columns of its table that nothing fills. A required input that a formula writes in one row only still
/// needs a source in the other rows, so it stays in the list.
/// </summary>
[Collection("SqlServer")]
public sealed class MappingPreviewRequiredInputsTests(SqlServerFixture sql)
{
    private static readonly DateTime ToUtc = new(2026, 1, 6, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The total is a formula of one cell; the other rows are typed in, or come from a source.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_required_input_with_a_formula_in_one_cell_stays_in_the_list()
        => Assert.True(await IsListedAsync(FormulaScope.Cell, everyRow: false), "The required input is not in the list of columns that nothing fills.");

    /// <summary>A formula of a row, as the template screen makes it, in one row or in all; a formula of each cell.</summary>
    [Theory]
    [InlineData(null, false, true)]
    [InlineData(FormulaScope.Row, false, true)]
    [InlineData(FormulaScope.Row, true, false)]
    [InlineData(FormulaScope.Cell, true, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_required_input_leaves_the_list_when_every_row_has_a_formula(FormulaScope? scope, bool everyRow, bool listed)
        => Assert.Equal(listed, await IsListedAsync(scope, everyRow));

    private async Task<bool> IsListedAsync(FormulaScope? scope, bool everyRow)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        var (mapped, input) = (chain.ColumnDefIds[1], chain.ColumnDefIds[2]);
        await using var db = builder.CreateContext();
        (await db.ColumnDefs.SingleAsync(c => c.Id == input)).SetRequired(true);
        foreach (var row in scope is null ? [] : everyRow ? chain.RowDefIds : chain.RowDefIds.Take(1))
        {
            var formula = new FormulaDef(chain.TableDefId, scope!.Value, "1", ExpressionDialect.Template);
            if (scope == FormulaScope.Cell)
            {
                formula.AssignCell(row, input);
            }
            else
            {
                formula.AssignRow(row);
            }

            db.FormulaDefs.Add(formula);
        }

        // Another column of the table is mapped: this brings the table into the preview.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var source = new DataSource(EcrCode.Create($"Src{tag}"), Name("Source"), ExternalTransport.PiWebApi, "https://example.test", "secret");
        db.DataSources.Add(source);
        await db.SaveChangesAsync();
        var entity = new SourceEntity(source.Id, $"Ent{tag}", RegistrySourceKind.External);
        db.SourceEntities.Add(entity);
        await db.SaveChangesAsync();
        db.EntityFieldMaps.Add(EntityFieldMap.ToColumn(entity.Id, $"Field_{tag}", mapped));
        await db.SaveChangesAsync();
        try
        {
            var preview = await Handler(db).HandleAsync(entity.Id, ToUtc.AddDays(-1), ToUtc, CancellationToken.None);
            var found = preview.UncoveredColumns.SingleOrDefault(c => c.ColumnDefId == input);
            Assert.True(found?.IsRequired ?? true);
            return found is not null;
        }
        finally
        {
            // The database is shared: an active source without a finished collection changes the health of the sources for other tests.
            entity.Deactivate();
            await db.SaveChangesAsync();
        }
    }

    private static PreviewMappingHandler Handler(EcrDbContext db)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(9);
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }.Permission(PreviewMappingHandler.Permission).Build());
        return new PreviewMappingHandler(new MappingPreviewStore(db), access, user, new TestClock(ToUtc));
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
