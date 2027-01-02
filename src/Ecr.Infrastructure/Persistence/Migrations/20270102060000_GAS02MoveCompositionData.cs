using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>E05: the gas composition moves from the registries into its own tables (data only, see <see cref="GasCompositionMigrationSql"/>).</summary>
    public partial class GAS02MoveCompositionData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(GasCompositionMigrationSql.Move);

        /// <summary>Nothing: the registries were not changed, <c>GAS01</c> takes the tables away.</summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
