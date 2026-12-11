using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CalcSubjectReferenceStreams : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "LocalDate",
                schema: "calc",
                table: "CalcSubjectSourceRow",
                type: "date",
                nullable: true);

            migrationBuilder.AlterColumn<int>(
                name: "MethodologyId",
                schema: "calc",
                table: "CalcSubject",
                type: "int",
                nullable: true,
                oldClrType: typeof(int),
                oldType: "int");

            migrationBuilder.AddCheckConstraint(
                name: "CK_CalcSubject_Methodology",
                schema: "calc",
                table: "CalcSubject",
                sql: "[MethodologyId] IS NOT NULL OR [SourceEntityId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_CalcSubject_Methodology",
                schema: "calc",
                table: "CalcSubject");

            migrationBuilder.DropColumn(
                name: "LocalDate",
                schema: "calc",
                table: "CalcSubjectSourceRow");

            migrationBuilder.AlterColumn<int>(
                name: "MethodologyId",
                schema: "calc",
                table: "CalcSubject",
                type: "int",
                nullable: false,
                defaultValue: 0,
                oldClrType: typeof(int),
                oldType: "int",
                oldNullable: true);
        }
    }
}
