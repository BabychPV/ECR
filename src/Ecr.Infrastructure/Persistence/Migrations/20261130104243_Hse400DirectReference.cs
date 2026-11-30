using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Hse400DirectReference : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.AddColumn<byte>(
                name: "SourcePolicy",
                schema: "cfg",
                table: "Template",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)2)
                .Annotation("Relational:DefaultConstraintName", "DF_Template_SourcePolicy");

            migrationBuilder.AddColumn<bool>(
                name: "SourceRecalculateDependents",
                schema: "cfg",
                table: "Template",
                type: "bit",
                nullable: false,
                defaultValue: true)
                .Annotation("Relational:DefaultConstraintName", "DF_Template_SourceRecalculateDependents");

            migrationBuilder.AddColumn<byte>(
                name: "SourceState",
                schema: "cfg",
                table: "Template",
                type: "tinyint",
                nullable: false,
                defaultValue: (byte)0)
                .Annotation("Relational:DefaultConstraintName", "DF_Template_SourceState");

            migrationBuilder.AddColumn<int>(
                name: "SourceTemplateId",
                schema: "cfg",
                table: "FormulaDependency",
                type: "int",
                nullable: true);

            // ✎ hse400-direct-ref P2 (AC-12): налаштування зв'язки B80 → cfg.Template шаблону-джерела.
            // EXEC — нові колонки не відомі компілятору пакета ідемпотентного скрипта; апострофів у тексті немає.
            migrationBuilder.Sql("EXEC(N'" + SourceSettingsMigrationSql.CopyBindingSettings + "');");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Template_SourcePolicy",
                schema: "cfg",
                table: "Template",
                sql: "[SourcePolicy] BETWEEN 0 AND 3");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Template_SourceState",
                schema: "cfg",
                table: "Template",
                sql: "[SourceState] IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency",
                columns: new[] { "FormulaDefId", "SortOrder" })
                .Annotation("SqlServer:Include", new[] { "SourceKind", "BindingId", "DependsOnKind", "TableDefId", "RowKey", "ColumnDefId", "FilterJson", "PeriodOffset", "SourceTemplateId" });

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDependency_SourceTemplate",
                schema: "cfg",
                table: "FormulaDependency",
                column: "SourceTemplateId",
                filter: "[SourceTemplateId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_FDep_SourceDocument",
                schema: "cfg",
                table: "FormulaDependency",
                sql: "(DependsOnKind = 6 AND SourceTemplateId IS NOT NULL) OR (DependsOnKind <> 6 AND SourceTemplateId IS NULL)");

            migrationBuilder.AddForeignKey(
                name: "FK_FDep_SourceTemplate",
                schema: "cfg",
                table: "FormulaDependency",
                column: "SourceTemplateId",
                principalSchema: "cfg",
                principalTable: "Template",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_FDep_SourceTemplate",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Template_SourcePolicy",
                schema: "cfg",
                table: "Template");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Template_SourceState",
                schema: "cfg",
                table: "Template");

            migrationBuilder.DropIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropIndex(
                name: "IX_FormulaDependency_SourceTemplate",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropCheckConstraint(
                name: "CK_FDep_SourceDocument",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropColumn(
                name: "SourcePolicy",
                schema: "cfg",
                table: "Template")
                .Annotation("Relational:DefaultConstraintName", "DF_Template_SourcePolicy");

            migrationBuilder.DropColumn(
                name: "SourceRecalculateDependents",
                schema: "cfg",
                table: "Template")
                .Annotation("Relational:DefaultConstraintName", "DF_Template_SourceRecalculateDependents");

            migrationBuilder.DropColumn(
                name: "SourceState",
                schema: "cfg",
                table: "Template")
                .Annotation("Relational:DefaultConstraintName", "DF_Template_SourceState");

            migrationBuilder.DropColumn(
                name: "SourceTemplateId",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency",
                columns: new[] { "FormulaDefId", "SortOrder" })
                .Annotation("SqlServer:Include", new[] { "SourceKind", "BindingId", "DependsOnKind", "TableDefId", "RowKey", "ColumnDefId", "FilterJson", "PeriodOffset" });
        }
    }
}
