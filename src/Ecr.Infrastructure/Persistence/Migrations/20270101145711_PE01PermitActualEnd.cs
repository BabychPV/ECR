using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>F432: the actual end of a permit ends its term (data only, see <see cref="PermitActualEndMigrationSql"/>).</summary>
    public partial class PE01PermitActualEnd : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(PermitActualEndMigrationSql.EndOnActualEnd);

        /// <summary>Nothing: an earlier build reads the narrowed term as it is, the old one stays in the history of the record.</summary>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
