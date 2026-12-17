using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SourceDeleteCascade : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                schema: "ext",
                table: "SourceEntity",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                schema: "ext",
                table: "DataSource",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                schema: "calc",
                table: "CalcSubject",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SourceDeletion",
                schema: "ext",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ObjectKind = table.Column<byte>(type: "tinyint", nullable: false),
                    ObjectId = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(400)", maxLength: 400, nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    DeletedByUserId = table.Column<int>(type: "int", nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: false),
                    ImpactHash = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false),
                    ImpactJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    SnapshotJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    PurgeAfter = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    JobId = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    State = table.Column<byte>(type: "tinyint", nullable: false),
                    RowsPurged = table.Column<long>(type: "bigint", nullable: false),
                    RowsTotal = table.Column<long>(type: "bigint", nullable: false),
                    PurgeStartedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    PurgedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    RestoredAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    RestoredByUserId = table.Column<int>(type: "int", nullable: true),
                    BlockedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    BlockedJson = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceDeletion", x => x.Id);
                    table.CheckConstraint("CK_SourceDeletion_Kind", "[ObjectKind] IN (1, 2, 3)");
                    table.CheckConstraint("CK_SourceDeletion_State", "[State] IN (1, 2, 3, 4, 5)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_SourceDeletion_Due",
                schema: "ext",
                table: "SourceDeletion",
                columns: new[] { "State", "PurgeAfter" });

            migrationBuilder.CreateIndex(
                name: "UX_SourceDeletion_Live",
                schema: "ext",
                table: "SourceDeletion",
                columns: new[] { "ObjectKind", "ObjectId" },
                unique: true,
                filter: "[State] IN (1, 2, 5)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SourceDeletion",
                schema: "ext");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                schema: "ext",
                table: "SourceEntity");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                schema: "ext",
                table: "DataSource");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                schema: "calc",
                table: "CalcSubject");
        }
    }
}
