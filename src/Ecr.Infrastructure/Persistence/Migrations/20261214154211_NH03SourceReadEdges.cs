using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ no-hardcode-templates PR3 (людина 14.12: «надалі ми не маємо мати хардкоду»; DESIGN §3, §6 ряд 3): ребро
    /// <c>DOCVALUE</c> (<c>cfg.FormulaDependency</c>, вид 6) несе таблицю джерела (<c>SourceTableDefId</c>) або довідник R і
    /// поле F (<c>SourceRegistryDefId</c>/<c>SourceRegistryField</c>), вид опису — <c>SourceTableKind</c>; джерело 2 — версія
    /// методології (<c>MethodologyVersionId</c>).
    /// </summary>
    /// <remarks>
    /// Лише схема: дозапис наявних ребер — розбір виразів, тож його робить застосунок на старті
    /// (<see cref="Persistence.SourceReadEdgesBackfill"/>, ідемпотентно). Колонки nullable — старий код їх не читає.
    /// </remarks>
    public partial class NH03SourceReadEdges : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropCheckConstraint(
                name: "CK_FDep_Source",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.AddColumn<int>(
                name: "MethodologyVersionId",
                schema: "cfg",
                table: "FormulaDependency",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourceRegistryDefId",
                schema: "cfg",
                table: "FormulaDependency",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceRegistryField",
                schema: "cfg",
                table: "FormulaDependency",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SourceTableDefId",
                schema: "cfg",
                table: "FormulaDependency",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "SourceTableKind",
                schema: "cfg",
                table: "FormulaDependency",
                type: "tinyint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency",
                columns: new[] { "FormulaDefId", "SortOrder" })
                .Annotation("SqlServer:Include", new[] { "SourceKind", "BindingId", "DependsOnKind", "TableDefId", "RowKey", "ColumnDefId", "FilterJson", "PeriodOffset", "SourceTemplateId", "MethodologyVersionId", "SourceTableKind", "SourceTableDefId", "SourceRegistryDefId", "SourceRegistryField" });

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDependency_MethodologyVersion",
                schema: "cfg",
                table: "FormulaDependency",
                column: "MethodologyVersionId",
                filter: "[MethodologyVersionId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_FDep_Source",
                schema: "cfg",
                table: "FormulaDependency",
                sql: "(SourceKind = 0 AND FormulaDefId IS NOT NULL) OR (SourceKind = 1 AND BindingId IS NOT NULL) OR (SourceKind = 2 AND MethodologyVersionId IS NOT NULL AND DependsOnKind = 6 AND SourceTableKind IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_FDep_SourceRead",
                schema: "cfg",
                table: "FormulaDependency",
                sql: "(SourceTableKind IS NULL AND SourceTableDefId IS NULL AND SourceRegistryDefId IS NULL AND SourceRegistryField IS NULL) OR (DependsOnKind = 6 AND ((SourceTableKind = 0 AND SourceTableDefId IS NULL AND SourceRegistryDefId IS NULL AND SourceRegistryField IS NULL) OR (SourceTableKind = 1 AND SourceTableDefId IS NOT NULL AND SourceRegistryDefId IS NULL AND SourceRegistryField IS NULL) OR (SourceTableKind = 2 AND SourceTableDefId IS NULL AND SourceRegistryDefId IS NOT NULL AND SourceRegistryField IS NOT NULL)))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Ребра методологій (джерело 2) старий CK_FDep_Source не пропускає — похідні дані, публікація відновить.
            migrationBuilder.Sql("DELETE FROM cfg.FormulaDependency WHERE SourceKind = 2;");

            migrationBuilder.DropIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropIndex(
                name: "IX_FormulaDependency_MethodologyVersion",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropCheckConstraint(
                name: "CK_FDep_Source",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropCheckConstraint(
                name: "CK_FDep_SourceRead",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropColumn(
                name: "MethodologyVersionId",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropColumn(
                name: "SourceRegistryDefId",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropColumn(
                name: "SourceRegistryField",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropColumn(
                name: "SourceTableDefId",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.DropColumn(
                name: "SourceTableKind",
                schema: "cfg",
                table: "FormulaDependency");

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDependency_Formula",
                schema: "cfg",
                table: "FormulaDependency",
                columns: new[] { "FormulaDefId", "SortOrder" })
                .Annotation("SqlServer:Include", new[] { "SourceKind", "BindingId", "DependsOnKind", "TableDefId", "RowKey", "ColumnDefId", "FilterJson", "PeriodOffset", "SourceTemplateId" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_FDep_Source",
                schema: "cfg",
                table: "FormulaDependency",
                sql: "(SourceKind = 0 AND FormulaDefId IS NOT NULL) OR (SourceKind = 1 AND BindingId IS NOT NULL)");
        }
    }
}
