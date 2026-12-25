using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// No commands: the triggers are created by <c>10-triggers.sql</c>. The model only has to know that <c>cfg.TableDef</c>,
    /// <c>cfg.SheetDef</c> and <c>cfg.FormulaDependency</c> have one, otherwise a save asks for <c>OUTPUT</c> and the server refuses it.
    /// </summary>
    public partial class TS01PublishedStructureTriggers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
