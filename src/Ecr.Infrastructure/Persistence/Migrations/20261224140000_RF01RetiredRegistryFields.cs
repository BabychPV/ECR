using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// registry-retire-field: <c>cfg.RegistryFieldDef.RetiredAt</c> and <c>RetiredByUserId</c> - a published field that is no
    /// longer used by new entries. No value is changed; every existing field stays in use (<c>NULL</c>).
    /// </summary>
    public partial class RF01RetiredRegistryFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "RetiredAt",
                schema: "cfg",
                table: "RegistryFieldDef",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RetiredByUserId",
                schema: "cfg",
                table: "RegistryFieldDef",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RetiredByUserId",
                schema: "cfg",
                table: "RegistryFieldDef");

            migrationBuilder.DropColumn(
                name: "RetiredAt",
                schema: "cfg",
                table: "RegistryFieldDef");
        }
    }
}
