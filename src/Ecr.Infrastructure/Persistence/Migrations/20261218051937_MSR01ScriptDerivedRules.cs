using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MSR01ScriptDerivedRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "UnrecognizedCondition",
                schema: "calc",
                table: "MethodologyVersion",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConditionText",
                schema: "calc",
                table: "MethodologyRule",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDerived",
                schema: "calc",
                table: "MethodologyRule",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsConditional",
                schema: "calc",
                table: "MethodologyReadField",
                type: "bit",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "UnrecognizedCondition",
                schema: "calc",
                table: "MethodologyVersion");

            migrationBuilder.DropColumn(
                name: "ConditionText",
                schema: "calc",
                table: "MethodologyRule");

            migrationBuilder.DropColumn(
                name: "IsDerived",
                schema: "calc",
                table: "MethodologyRule");

            migrationBuilder.DropColumn(
                name: "IsConditional",
                schema: "calc",
                table: "MethodologyReadField");
        }
    }
}
