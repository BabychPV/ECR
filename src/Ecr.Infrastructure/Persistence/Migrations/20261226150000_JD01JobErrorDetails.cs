using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// H13: the whole reason of a failed job, when the 2000 characters of <c>Error</c> had to leave entries of a list out. NULL - <c>Error</c> is
    /// whole, as in every row there is now.
    /// </summary>
    /// <remarks>
    /// A nullable column without a default: only the description of the table changes, no row is written. The way back loses the long reasons;
    /// the short ones with the number of what they left out stay in <c>Error</c>.
    /// </remarks>
    public partial class JD01JobErrorDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ErrorDetails",
                schema: "itg",
                table: "JobProgress",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(ColumnStatisticsSql.Drop("itg.JobProgress", "ErrorDetails"));

            migrationBuilder.DropColumn(
                name: "ErrorDetails",
                schema: "itg",
                table: "JobProgress");
        }
    }
}
