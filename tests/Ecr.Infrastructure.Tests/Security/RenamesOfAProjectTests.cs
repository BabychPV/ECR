using System.Data.Common;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Security;

/// <summary>What the moves of a project renamed is read once, and again when it is not the same any more.</summary>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Requirement", "ФВ-6.6")]
public sealed class RenamesOfAProjectTests(SqlServerFixture sql) : IDisposable
{
    private readonly MemoryCache _memory = new(new MemoryCacheOptions());
    private readonly Commands _commands = new();

    /// <inheritdoc />
    public void Dispose() => _memory.Dispose();

    /// <summary>
    /// The pairs are asked for by the first reader only; one small question tells the next one that they are the same. A pair replaced by another one, of the project
    /// or an obsolete global one, leaves their number as it was and is seen all the same.
    /// </summary>
    [Fact]
    public async Task They_are_read_once_and_again_after_each_change()
    {
        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(columnCount: 1);
        var from = doc.ColumnDefIds[0];
        var (x, y) = await OtherVersionAsync(doc);
        try
        {
            await PairAsync(from, x, doc.ProjectId);
            Assert.Equal([from, x], await LinkedAsync(doc));
            Assert.Equal(2, _commands.OfPairs);
            Assert.Equal([from, x], await LinkedAsync(doc));
            Assert.Equal((0, 1), (_commands.OfPairs, _commands.OfMark));

            await UnpairAsync(from);
            await PairAsync(from, y, doc.ProjectId);
            Assert.Equal([from, y], await LinkedAsync(doc));

            await UnpairAsync(from);
            await PairAsync(from, x, project: null);
            Assert.Equal([from, x], await LinkedAsync(doc));

            await UnpairAsync(from);
            await PairAsync(from, y, project: null);
            Assert.Equal([from, y], await LinkedAsync(doc));

            await UnpairAsync(from);
            Assert.Empty(await LinkedAsync(doc));
        }
        finally
        {
            await UnpairAsync(from);
        }
    }

    /// <summary>The columns the limits of the document take for the same one, or none.</summary>
    private async Task<IReadOnlyList<int>> LinkedAsync(TestDocument doc)
    {
        await using var db = new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(_commands).Options);
        var access = new AccessDecisionService(
            db, new MetadataCache(_memory, db), new AccessProfileCache(_memory), new TestClock(DateTime.UtcNow), Substitute.For<ICurrentUser>(),
            Substitute.For<IWorkflowStore>());
        var profile = new AccessBuilder().Grant(ResourceKind.Project, doc.ProjectId, GrantLevel.Read).Build();
        _commands.Reset();
        var scope = await access.ReadScopeAsync(profile, doc.DocumentId, CancellationToken.None);
        return [.. (scope.Snapshot.RenamedColumns.GetValueOrDefault(doc.ColumnDefIds[0]) ?? []).Order()];
    }

    /// <summary>A second version of the template with two columns of other names, on which the first months of the project stand.</summary>
    private async Task<(int X, int Y)> OtherVersionAsync(TestDocument doc)
    {
        await using var db = sql.CreateContext();
        var version = new TemplateVersion(doc.TemplateId, $"R{Guid.NewGuid():N}"[..12], 1, DateTime.UtcNow);
        db.TemplateVersions.Add(version);
        await db.SaveChangesAsync();
        var sheet = new SheetDef(version.Id, EcrCode.Create(doc.SheetCode), Name("Sheet"), 1);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync();
        var table = new TableDef(sheet.Id, EcrCode.Create("RENAMED_T"), Name("Table"), 1, TableLayoutKind.Static, TableRowMode.Dynamic);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync();
        var x = new ColumnDef(table.Id, EcrCode.Create("RENAMED_X"), Name("X"), 1, CellDataType.Decimal);
        var y = new ColumnDef(table.Id, EcrCode.Create("RENAMED_Y"), Name("Y"), 2, CellDataType.Decimal);
        db.ColumnDefs.AddRange(x, y);
        db.ProjectTemplateVersions.AddRange(
            new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, 202001, version.Id),
            new ProjectTemplateVersion(doc.ProjectId, doc.TemplateId, 202007, doc.TemplateVersionId));
        await db.SaveChangesAsync();
        return (x.Id, y.Id);
    }

    private async Task PairAsync(int from, int to, int? project)
    {
        await using var db = sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO cfg.ColumnRename (FromColumnDefId, ToColumnDefId, IsLegacyGlobal) VALUES ({from}, {to}, {project is null})");
        if (project is { } own)
        {
            db.ColumnRenameProjects.Add(new ColumnRenameProject(from, to, own));
            await db.SaveChangesAsync();
        }
    }

    private async Task UnpairAsync(int from)
    {
        await using var db = sql.CreateContext();
        await db.ColumnRenameProjects.Where(r => r.FromColumnDefId == from).ExecuteDeleteAsync();
        await db.ColumnRenames.Where(r => r.FromColumnDefId == from).ExecuteDeleteAsync();
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>Counts the questions for the pairs themselves and those whether they have changed.</summary>
    private sealed class Commands : DbCommandInterceptor
    {
        public int OfPairs { get; private set; }

        public int OfMark { get; private set; }

        public void Reset() => (OfPairs, OfMark) = (0, 0);

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(command);
            if (command.CommandText.Contains("GlobalSum", StringComparison.Ordinal))
            {
                OfMark++;
            }
            else if (command.CommandText.Contains("cfg.ColumnRename", StringComparison.Ordinal))
            {
                OfPairs++;
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
