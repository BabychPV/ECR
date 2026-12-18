using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SourceEntityElementId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "ElementIdState",
                schema: "ext",
                table: "SourceEntity",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0);

            migrationBuilder.AddColumn<string>(
                name: "ExternalElementId",
                schema: "ext",
                table: "SourceEntity",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_SE_ElementIdState",
                schema: "ext",
                table: "SourceEntity",
                sql: "[ElementIdState] BETWEEN 0 AND 3");

            // ✎ all1217-pi-data-flow: перенесення без PI — рядки елемента / атрибута елемента, обрані в каталозі за ID
            // (шлях `?element=<ID>`), отримують ID одразу (Resolved = 1). Решта лишається «не визначено» (0) і читається за
            // іменем, як раніше, доки звірка (POST /data-sources/{id}/entities/element-ids?apply=true) не визначить ID
            // або не позначить ім'я неоднозначним. EXEC — колонки додано в цій же міграції (ідемпотентний скрипт).
            migrationBuilder.Sql("""
                EXEC(N'UPDATE [ext].[SourceEntity]
                SET [ExternalElementId] = LTRIM(RTRIM(SUBSTRING([EntityPath], 10, 400))), [ElementIdState] = 1
                WHERE [Kind] IN (0, 1)
                  AND [ExternalElementId] IS NULL
                  AND [EntityPath] LIKE N''?element=_%''
                  AND LEN(LTRIM(RTRIM(SUBSTRING([EntityPath], 10, 400)))) BETWEEN 1 AND 64;');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_SE_ElementIdState",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "ElementIdState",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "ExternalElementId",
                schema: "ext",
                table: "SourceEntity");
        }
    }
}
