using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// ✎ project-window (план 12.12, етап 5, M3; §8.1): проєкт наступного року — попередник проєкту (один наступник),
    /// власні налаштування переходу року (NULL — «як у системі») і стан переходу <c>doc.ProjectRollover</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Жодної зміни поведінки: нові колонки порожні, таблиця порожня; наявні проєкти не змінюються. Down прибирає лише
    /// створене тут (дані переходу року при відкоті зникають разом із таблицею й колонками).
    /// </remarks>
    public partial class PW03ProjectRollover : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "PredecessorProjectId",
                schema: "doc",
                table: "Project",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RolloverEnabled",
                schema: "doc",
                table: "Project",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<short>(
                name: "RolloverLeadDays",
                schema: "doc",
                table: "Project",
                type: "smallint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProjectRollover",
                schema: "doc",
                columns: table => new
                {
                    PredecessorProjectId = table.Column<int>(type: "int", nullable: false),
                    TargetYear = table.Column<short>(type: "smallint", nullable: false),
                    SuccessorProjectId = table.Column<int>(type: "int", nullable: true),
                    Status = table.Column<byte>(type: "tinyint", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    CreatedByUserId = table.Column<int>(type: "int", nullable: true),
                    ActivatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    RemindedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    Message = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectRollover", x => x.PredecessorProjectId);
                    table.CheckConstraint("CK_ProjectRollover_Status", "Status IN (1, 2, 3, 4, 5)");
                    table.CheckConstraint("CK_ProjectRollover_Successor", "(Status = 1 AND SuccessorProjectId IS NOT NULL) OR (Status <> 1 AND SuccessorProjectId IS NULL)");
                    table.CheckConstraint("CK_ProjectRollover_Year", "TargetYear BETWEEN 1900 AND 9999");
                    table.ForeignKey(
                        name: "FK_ProjectRollover_CreatedBy",
                        column: x => x.CreatedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProjectRollover_Predecessor",
                        column: x => x.PredecessorProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProjectRollover_Successor",
                        column: x => x.SuccessorProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UQ_Project_Predecessor",
                schema: "doc",
                table: "Project",
                column: "PredecessorProjectId",
                unique: true,
                filter: "[PredecessorProjectId] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Project_RolloverLeadDays",
                schema: "doc",
                table: "Project",
                sql: "RolloverLeadDays IS NULL OR RolloverLeadDays BETWEEN 1 AND 366");

            migrationBuilder.CreateIndex(
                name: "UQ_ProjectRollover_Successor",
                schema: "doc",
                table: "ProjectRollover",
                column: "SuccessorProjectId",
                unique: true,
                filter: "[SuccessorProjectId] IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_Project_Predecessor",
                schema: "doc",
                table: "Project",
                column: "PredecessorProjectId",
                principalSchema: "doc",
                principalTable: "Project",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Project_Predecessor",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropTable(
                name: "ProjectRollover",
                schema: "doc");

            migrationBuilder.DropIndex(
                name: "UQ_Project_Predecessor",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Project_RolloverLeadDays",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropColumn(
                name: "PredecessorProjectId",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropColumn(
                name: "RolloverEnabled",
                schema: "doc",
                table: "Project");

            migrationBuilder.DropColumn(
                name: "RolloverLeadDays",
                schema: "doc",
                table: "Project");
        }
    }
}
