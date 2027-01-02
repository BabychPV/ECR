using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F384: who works for some days in the documents of an owner in their place (<c>doc.OwnerStandIn</c>, the chosen documents in
    /// <c>doc.OwnerStandInDocument</c>), and in whose place an action of the approval log was done (<c>wf.ApprovalEvent.StoodInForUserId</c>).
    /// </summary>
    /// <remarks>
    /// The column is nullable without a default: only the description of the log changes, its rows are not written. No data is moved. The way back
    /// removes both tables and the column: the log keeps its rows and who acted, but not in whose place.
    /// </remarks>
    public partial class OS01OwnerStandIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "StoodInForUserId",
                schema: "wf",
                table: "ApprovalEvent",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OwnerStandIn",
                schema: "doc",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ProjectId = table.Column<int>(type: "int", nullable: false),
                    OwnerUserId = table.Column<int>(type: "int", nullable: false),
                    StandInUserId = table.Column<int>(type: "int", nullable: false),
                    FirstDay = table.Column<DateOnly>(type: "date", nullable: false),
                    LastDay = table.Column<DateOnly>(type: "date", nullable: false),
                    AllDocuments = table.Column<bool>(type: "bit", nullable: false),
                    MayApprove = table.Column<bool>(type: "bit", nullable: false),
                    CreatedByUserId = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: false),
                    EndedByUserId = table.Column<int>(type: "int", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OwnerStandIn", x => x.Id);
                    table.CheckConstraint("CK_OwnerStandIn_Days", "LastDay >= FirstDay");
                    table.CheckConstraint("CK_OwnerStandIn_End", "(EndedAt IS NULL AND EndedByUserId IS NULL) OR (EndedAt IS NOT NULL AND EndedByUserId IS NOT NULL)");
                    table.CheckConstraint("CK_OwnerStandIn_People", "StandInUserId <> OwnerUserId");
                    table.ForeignKey(
                        name: "FK_OwnerStandIn_CreatedBy",
                        column: x => x.CreatedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OwnerStandIn_EndedBy",
                        column: x => x.EndedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OwnerStandIn_Owner",
                        column: x => x.OwnerUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OwnerStandIn_Project",
                        column: x => x.ProjectId,
                        principalSchema: "doc",
                        principalTable: "Project",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OwnerStandIn_StandIn",
                        column: x => x.StandInUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "OwnerStandInDocument",
                schema: "doc",
                columns: table => new
                {
                    StandInId = table.Column<int>(type: "int", nullable: false),
                    DocumentId = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OwnerStandInDocument", x => new { x.StandInId, x.DocumentId });
                    table.ForeignKey(
                        name: "FK_OwnerStandInDocument_Document",
                        column: x => x.DocumentId,
                        principalSchema: "doc",
                        principalTable: "Document",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_OwnerStandInDocument_StandIn",
                        column: x => x.StandInId,
                        principalSchema: "doc",
                        principalTable: "OwnerStandIn",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerStandIn_Owner",
                schema: "doc",
                table: "OwnerStandIn",
                columns: new[] { "ProjectId", "OwnerUserId", "LastDay" })
                .Annotation("SqlServer:Include", new[] { "StandInUserId", "EndedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerStandIn_Person",
                schema: "doc",
                table: "OwnerStandIn",
                columns: new[] { "StandInUserId", "LastDay" },
                filter: "[EndedAt] IS NULL")
                .Annotation("SqlServer:Include", new[] { "FirstDay", "EndedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerStandInDocument_Document",
                schema: "doc",
                table: "OwnerStandInDocument",
                column: "DocumentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OwnerStandInDocument",
                schema: "doc");

            migrationBuilder.DropTable(
                name: "OwnerStandIn",
                schema: "doc");

            migrationBuilder.Sql(ColumnStatisticsSql.Drop("wf.ApprovalEvent", "StoodInForUserId"));
            migrationBuilder.DropColumn(
                name: "StoodInForUserId",
                schema: "wf",
                table: "ApprovalEvent");
        }
    }
}
