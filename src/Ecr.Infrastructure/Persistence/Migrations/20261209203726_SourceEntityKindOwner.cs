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
            migrationBuilder.DropForeignKey(
                name: "FK_SE_Owner",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropIndex(
                name: "UQ_SourceEntity",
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
