using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class P4DropDocumentSourceBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // ⛔ Fail-closed: живі посилання на довідник складу — відмова з переліком, нічого не змінено.
            migrationBuilder.Sql(SourceBindingDropSql.Preflight);

            migrationBuilder.AddColumn<DateTime>(
                name: "SourceStateChangedAt",
                schema: "cfg",
                table: "Template",
                type: "datetime2(3)",
                nullable: true);

            // EXEC — нова колонка не відома компілятору пакета ідемпотентного скрипта; апострофів у тексті немає.
            migrationBuilder.Sql("EXEC(N'" + SourceBindingDropSql.CopySettings + "');");
            migrationBuilder.Sql(SourceBindingDropSql.RewriteRunStates);
            migrationBuilder.Sql(SourceBindingDropSql.ArchiveRows);

            // DROP TABLE з повтором перевірки в тому самому пакеті (рев'ю M3): накочений окремо чи без `sqlcmd -b`, пакет на живій
            // версії відмовляє, а не знімає таблицю.
            migrationBuilder.Sql(SourceBindingDropSql.DropGuarded);
        }

        /// <remarks>Відновлює лише порожню таблицю: рядки — в aud.SecurityEvent (DocumentSourceBindingRetired); повний відкат P4 — RESTORE.</remarks>
        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SourceStateChangedAt",
                schema: "cfg",
                table: "Template");

            migrationBuilder.CreateTable(
                name: "DocumentSourceBinding",
                schema: "cfg",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Code = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    MappingKind = table.Column<byte>(type: "tinyint", nullable: false),
                    Policy = table.Column<byte>(type: "tinyint", nullable: false),
                    ReadFromDocument = table.Column<bool>(type: "bit", nullable: false),
                    RecalculateDependents = table.Column<bool>(type: "bit", nullable: false),
                    RegistryDefId = table.Column<int>(type: "int", nullable: false),
                    SourceState = table.Column<byte>(type: "tinyint", nullable: false, defaultValue: (byte)0)
                        .Annotation("Relational:DefaultConstraintName", "DF_DocSrcBinding_State"),
                    SourceTableCodes = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    SourceTemplateId = table.Column<int>(type: "int", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2(3)", nullable: true),
                    UpdatedByUserId = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DocumentSourceBinding", x => x.Id);
                    table.CheckConstraint("CK_DocSrcBinding_Mapping", "[MappingKind] = 1");
                    table.CheckConstraint("CK_DocSrcBinding_Policy", "[Policy] BETWEEN 0 AND 3");
                    table.CheckConstraint("CK_DocSrcBinding_State", "[SourceState] IN (0, 1)");
                    table.ForeignKey(
                        name: "FK_DocSrcBinding_Registry",
                        column: x => x.RegistryDefId,
                        principalSchema: "cfg",
                        principalTable: "RegistryDef",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DocSrcBinding_Template",
                        column: x => x.SourceTemplateId,
                        principalSchema: "cfg",
                        principalTable: "Template",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DocSrcBinding_UpdatedBy",
                        column: x => x.UpdatedByUserId,
                        principalSchema: "sec",
                        principalTable: "User",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DocumentSourceBinding_Registry",
                schema: "cfg",
                table: "DocumentSourceBinding",
                column: "RegistryDefId");

            migrationBuilder.CreateIndex(
                name: "UQ_DocumentSourceBinding_Code",
                schema: "cfg",
                table: "DocumentSourceBinding",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UQ_DocumentSourceBinding_Source",
                schema: "cfg",
                table: "DocumentSourceBinding",
                columns: new[] { "SourceTemplateId", "RegistryDefId" },
                unique: true);
        }
    }
}
