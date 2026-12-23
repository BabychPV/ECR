using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// integ-permit-field-roles (human 21.12, no hard-coding): <c>cfg.RegistryFieldDef.SystemRole</c> - what a field means for the
    /// application, whatever its code is. One field per role in a registry. The roles of existing data are filled in once.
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

            migrationBuilder.Sql(FieldRolesMigrationSql.FillPermitRoles);
            migrationBuilder.Sql(FieldRolesMigrationSql.ReportMissingPermitRoles);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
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
