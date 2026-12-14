using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ no-hardcode-templates PR1 (людина 14.12: «надалі ми не маємо мати хардкоду»; квіз 14.12): фундамент перенесення
    /// знань коду в дані. <c>cfg.RowDef.ExportName</c>/<c>ExportAliasesJson</c> (назва для розрахунків і запасні імена
    /// рядка-джерела), <c>doc.Project.ExcludeFromSources</c>, <c>cfg.RegistryDef.DeletionPolicy</c> і <c>SystemRole</c>
    /// (унікальна серед заданих) — і одноразове заповнення з колишніх правил коду (<see cref="NH01ExportNamesData"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки: код ще читає свої правила; нові поля почнуть читати наступні PR картки. Колонки nullable
    /// або з DEFAULT — відкат коду безпечний.
    /// </remarks>
    public partial class NH01NoHardcodeFoundation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExportAliasesJson",
                schema: "cfg",
                table: "RowDef",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExportName",
                schema: "cfg",
                table: "RowDef",
                type: "nvarchar(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<byte>(
                name: "DeletionPolicy",
                schema: "cfg",
                table: "RegistryDef",
                type: "tinyint",
                nullable: false,
                defaultValueSql: "0")
                .Annotation("Relational:DefaultConstraintName", "DF_RegDef_DeletionPolicy");

            migrationBuilder.AddColumn<string>(
                name: "SystemRole",
                schema: "cfg",
                table: "RegistryDef",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ExcludeFromSources",
                schema: "doc",
                table: "Project",
                type: "bit",
                nullable: false,
                defaultValue: false)
                .Annotation("Relational:DefaultConstraintName", "DF_Project_ExcludeFromSources");

            migrationBuilder.CreateIndex(
                name: "UX_RegistryDef_SystemRole",
                schema: "cfg",
                table: "RegistryDef",
                column: "SystemRole",
                unique: true,
                filter: "[SystemRole] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_RegistryDef_DeletionPolicy",
                schema: "cfg",
                table: "RegistryDef",
                sql: "DeletionPolicy IN (0, 1, 2)");

            migrationBuilder.Sql(NH01ExportNamesData.Deferred(NH01ExportNamesData.RowExportNames));
            migrationBuilder.Sql(NH01ExportNamesData.Deferred(NH01ExportNamesData.GoldProject));
            migrationBuilder.Sql(NH01ExportNamesData.Deferred(NH01ExportNamesData.Registries));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_RegistryDef_SystemRole",
                schema: "cfg",
                table: "RegistryDef");

            migrationBuilder.DropCheckConstraint(
                name: "CK_RegistryDef_DeletionPolicy",
                schema: "cfg",
                table: "RegistryDef");

            migrationBuilder.DropColumn(
                name: "ExportAliasesJson",
                schema: "cfg",
                table: "RowDef");

            migrationBuilder.DropColumn(
                name: "ExportName",
                schema: "cfg",
                table: "RowDef");

            migrationBuilder.DropColumn(
                name: "DeletionPolicy",
                schema: "cfg",
                table: "RegistryDef")
                .Annotation("Relational:DefaultConstraintName", "DF_RegDef_DeletionPolicy");

            migrationBuilder.DropColumn(
                name: "SystemRole",
                schema: "cfg",
                table: "RegistryDef");

            migrationBuilder.DropColumn(
                name: "ExcludeFromSources",
                schema: "doc",
                table: "Project")
                .Annotation("Relational:DefaultConstraintName", "DF_Project_ExcludeFromSources");
        }
    }
}
