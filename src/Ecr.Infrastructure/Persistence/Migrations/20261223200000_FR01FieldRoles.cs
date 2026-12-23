using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// integ-permit-field-roles (human 21.12, no hard-coding): <c>cfg.RegistryFieldDef.SystemRole</c> - what a field means for the
    /// application, whatever its code is. The same for a field of the document header (<c>cfg.HeaderFieldDef</c>). One field per role. The roles of existing data are filled in once.
    /// </summary>
    public partial class FR01FieldRoles : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SystemRole",
                schema: "cfg",
                table: "RegistryFieldDef",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_RegistryFieldDef_SystemRole",
                schema: "cfg",
                table: "RegistryFieldDef",
                columns: new[] { "RegistryDefId", "SystemRole" },
                unique: true,
                filter: "[SystemRole] IS NOT NULL");

            migrationBuilder.AddColumn<string>(
                name: "SystemRole",
                schema: "cfg",
                table: "HeaderFieldDef",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_HeaderFieldDef_SystemRole",
                schema: "cfg",
                table: "HeaderFieldDef",
                columns: new[] { "TemplateVersionId", "SystemRole" },
                unique: true,
                filter: "[SystemRole] IS NOT NULL AND [IsDeleted] = 0");

            migrationBuilder.AddColumn<string>(
                name: "SystemRole",
                schema: "cfg",
                table: "PermitTypeTable",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_PermitTypeTable_SystemRole",
                schema: "cfg",
                table: "PermitTypeTable",
                columns: new[] { "PermitTypeDefId", "SystemRole" },
                unique: true,
                filter: "[SystemRole] IS NOT NULL");

            migrationBuilder.Sql(FieldRolesMigrationSql.FillPermitRoles);
            migrationBuilder.Sql(FieldRolesMigrationSql.FillAirRoles);
            migrationBuilder.Sql(FieldRolesMigrationSql.FillRegistryAndHeaderRoles);
            migrationBuilder.Sql(FieldRolesMigrationSql.ReportMissingPermitRoles);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_PermitTypeTable_SystemRole",
                schema: "cfg",
                table: "PermitTypeTable");

            migrationBuilder.DropColumn(
                name: "SystemRole",
                schema: "cfg",
                table: "PermitTypeTable");

            migrationBuilder.DropIndex(
                name: "UX_HeaderFieldDef_SystemRole",
                schema: "cfg",
                table: "HeaderFieldDef");

            migrationBuilder.DropColumn(
                name: "SystemRole",
                schema: "cfg",
                table: "HeaderFieldDef");

            migrationBuilder.DropIndex(
                name: "UX_RegistryFieldDef_SystemRole",
                schema: "cfg",
                table: "RegistryFieldDef");

            migrationBuilder.DropColumn(
                name: "SystemRole",
                schema: "cfg",
                table: "RegistryFieldDef");
        }
    }
}
