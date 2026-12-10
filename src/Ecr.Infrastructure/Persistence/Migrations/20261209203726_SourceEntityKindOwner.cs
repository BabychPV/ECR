using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SourceEntityKindOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UQ_SourceEntity",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.AddColumn<byte>(
                name: "Kind",
                schema: "ext",
                table: "SourceEntity",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0);

            migrationBuilder.AddColumn<int>(
                name: "OwnerEntityId",
                schema: "ext",
                table: "SourceEntity",
                type: "int",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UQ_SourceEntity",
                schema: "ext",
                table: "SourceEntity",
                columns: new[] { "DataSourceId", "Kind", "Code" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceEntity_OwnerEntityId",
                schema: "ext",
                table: "SourceEntity",
                column: "OwnerEntityId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SE_Kind",
                schema: "ext",
                table: "SourceEntity",
                sql: "[Kind] BETWEEN 0 AND 7");

            migrationBuilder.AddForeignKey(
                name: "FK_SE_Owner",
                schema: "ext",
                table: "SourceEntity",
                column: "OwnerEntityId",
                principalSchema: "ext",
                principalTable: "SourceEntity",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Огляд #1092: старий ключ унікальності — (DataSourceId, Code). Якщо після Up той самий код завели під
            // різними видами (шаблон і вʼюха `Constant_El_V`), відкат не може його відновити. Зупиняємось ДО змін
            // зрозумілою помилкою, а не падінням CREATE UNIQUE INDEX посеред відкату; дублікати прибирає адміністратор.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM [ext].[SourceEntity] GROUP BY [DataSourceId], [Code] HAVING COUNT(*) > 1) "
                + "THROW 50597, N'SourceEntityKindOwner Down: the same Code exists under several Kind values in one DataSource; "
                + "delete or rename the extra rows first (ext.SourceEntity GROUP BY DataSourceId, Code HAVING COUNT(*) > 1).', 1;");

            migrationBuilder.DropForeignKey(
                name: "FK_SE_Owner",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropIndex(
                name: "UQ_SourceEntity",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropIndex(
                name: "IX_SourceEntity_OwnerEntityId",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SE_Kind",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "Kind",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "OwnerEntityId",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.CreateIndex(
                name: "UQ_SourceEntity",
                schema: "ext",
                table: "SourceEntity",
                columns: new[] { "DataSourceId", "Code" },
                unique: true);
        }
    }
}
