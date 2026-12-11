using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PSW01SourceEntityColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "ReadMethod",
                schema: "ext",
                table: "SourceEntity",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceSql",
                schema: "ext",
                table: "SourceEntity",
                type: "nvarchar(max)",
                maxLength: 20000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SourceEntityColumn",
                schema: "ext",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ColumnName = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Role = table.Column<byte>(type: "tinyint", nullable: false),
                    EcrName = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    DataType = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: true),
                    Ordinal = table.Column<int>(type: "int", nullable: false),
                    SourceEntityId = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceEntityColumn", x => x.Id);
                    table.CheckConstraint("CK_SEC_Role", "[Role] BETWEEN 1 AND 7");
                    table.ForeignKey(
                        name: "FK_SEC_SourceEntity",
                        column: x => x.SourceEntityId,
                        principalSchema: "ext",
                        principalTable: "SourceEntity",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_SE_ReadMethod",
                schema: "ext",
                table: "SourceEntity",
                sql: "[ReadMethod] IS NULL OR [ReadMethod] BETWEEN 1 AND 3");

            migrationBuilder.CreateIndex(
                name: "UQ_SEC_Column",
                schema: "ext",
                table: "SourceEntityColumn",
                columns: new[] { "SourceEntityId", "ColumnName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_SEC_EcrName",
                schema: "ext",
                table: "SourceEntityColumn",
                columns: new[] { "SourceEntityId", "EcrName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SourceEntityColumn",
                schema: "ext");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SE_ReadMethod",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "ReadMethod",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "SourceSql",
                schema: "ext",
                table: "SourceEntity");
        }
    }
}
