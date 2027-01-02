using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>E05: the gas composition moves from the registries into its own tables (see <see cref="GasCompositionMigrationSql"/>), and reports read them from there (<see cref="GasCompositionViewSql"/>).</summary>
    public partial class GAS02MoveCompositionData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(GasCompositionMigrationSql.Move);

            // A view is the only statement of its batch; a script that can run twice wraps the batch in an IF.
            foreach (var view in new[] { GasCompositionViewSql.Streams, GasCompositionViewSql.Cases, GasCompositionViewSql.Shares })
            {
                migrationBuilder.Sql($"EXEC(N'{view.Replace("'", "''", System.StringComparison.Ordinal)}');");
            }
        }

        /// <summary>The views only: the registries were not changed, <c>GAS01</c> takes the tables away.</summary>
        protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(GasCompositionViewSql.Drop);
    }
}
