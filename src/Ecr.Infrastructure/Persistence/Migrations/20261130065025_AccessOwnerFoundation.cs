using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AccessOwnerFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxDocumentsPerProject",
                schema: "cfg",
                table: "Template",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SheetCode",
                schema: "doc",
                table: "TableDiscussionMessage",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "DocumentAccessMode",
                schema: "doc",
                table: "Project",
                type: "tinyint",
                nullable: false,
                defaultValueSql: "0")
                .Annotation("Relational:DefaultConstraintName", "DF_Project_DocAccessMode");

            // ✎ P-1129-ACCESS-QZ (AC-7): ліміт = 1 там, де шаблон уже «один документ на проєкт» (B151); решта — без ліміту.
            // Булеве SingleDocumentPerProject лишається один реліз (правило створення переходить на ліміт у порції 3b).
            // EXEC — нова колонка не відома компілятору пакета ідемпотентного скрипта.
            migrationBuilder.Sql("""
                EXEC(N'
                UPDATE cfg.Template SET MaxDocumentsPerProject = 1
                 WHERE SingleDocumentPerProject = 1 AND MaxDocumentsPerProject IS NULL;');
                """);

            // ✎ P-1129-ACCESS (AC-2): код аркуша повідомлень чату — за ПОТОЧНОЮ версією шаблону документа (пара проєкт ×
            // шаблон, інакше версія проєкту) і лише для однозначного коду таблиці (один аркуш з таким кодом таблиці у
            // версії). Неоднозначні лишаються NULL (чат і далі закритий fail-closed P0). Live 30.11: 1 повідомлення (T3_00).
            migrationBuilder.Sql("""
                EXEC(N'
                UPDATE m SET SheetCode = x.SheetCode
                  FROM doc.TableDiscussionMessage AS m
                 CROSS APPLY (
                       SELECT MIN(sd.Code) AS SheetCode, COUNT(DISTINCT sd.Code) AS Sheets
                         FROM doc.Document AS d
                         JOIN doc.Project AS p ON p.Id = d.ProjectId
                        OUTER APPLY (SELECT TOP (1) pt.CurrentTemplateVersionId
                                       FROM doc.ProjectTemplate AS pt
                                      WHERE pt.ProjectId = d.ProjectId AND pt.TemplateId = d.TemplateId) AS v
                         JOIN cfg.SheetDef AS sd ON sd.TemplateVersionId = COALESCE(v.CurrentTemplateVersionId, p.TemplateVersionId)
                         JOIN cfg.TableDef AS td ON td.SheetDefId = sd.Id AND td.Code = m.TableDefCode
                        WHERE d.Id = m.DocumentId) AS x
                 WHERE m.SheetCode IS NULL AND x.Sheets = 1;');
                """);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Template_MaxDocumentsPerProject",
                schema: "cfg",
                table: "Template",
                sql: "MaxDocumentsPerProject IS NULL OR MaxDocumentsPerProject >= 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Template_MaxDocumentsPerProject",
                schema: "cfg",
                table: "Template");

            migrationBuilder.DropColumn(
                name: "MaxDocumentsPerProject",
                schema: "cfg",
                table: "Template");

            migrationBuilder.DropColumn(
                name: "SheetCode",
                schema: "doc",
                table: "TableDiscussionMessage");

            migrationBuilder.DropColumn(
                name: "DocumentAccessMode",
                schema: "doc",
                table: "Project")
                .Annotation("Relational:DefaultConstraintName", "DF_Project_DocAccessMode");
        }
    }
}
