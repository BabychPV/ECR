using System.Data.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// The condition for keeping the answer of <c>CrossReadRulesAsync</c> per version: nothing that writes to a PUBLISHED version changes it.
/// The server itself refuses a change of a formula or of a column's kind and table; the start-up repair of the source edges does write
/// to published versions, but its edges never enter the answer.
/// </summary>
public sealed partial class YearPressSkipsUnchangedMonthsTests
{
    [Fact]
    public async Task The_cross_read_answer_of_a_published_version_is_not_changed_by_a_direct_write_or_by_the_start_up_repair()
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var document = await builder.BuildAsync(monthColumns: 6);
        var monthColumn = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: 7);
        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: monthColumn, offset: null);
        await DependencyAsync(document.TableDefId, kind: 1, table: document.TableDefId, column: null, offset: null);

        int formulaId;
        int otherTable;
        await using (var db = Sql.CreateContext())
        {
            // An edge as it was written before the source table was recorded: the start-up repair describes it and adds the missing ones.
            var source = await db.Templates.AsNoTracking().OrderBy(t => t.Id).Select(t => new { t.Id, t.Code }).FirstAsync();
            var target = await ColumnAsync(document.TableDefId, CellDataType.Formula, month: null);
            var formula = new FormulaDef(
                document.TableDefId, FormulaScope.Column, $"DOCVALUE('{source.Code}', 'T', 'R1')", ExpressionDialect.Template);
            formula.AssignColumn(target);
            db.FormulaDefs.Add(formula);
            await db.SaveChangesAsync();
            formulaId = formula.Id;

            var edge = FormulaDependency.ForFormula(formulaId, FormulaDependency.SourceDocumentKind, null, source.Code, null, null, null, 0);
            edge.BindSourceTemplate(source.Id);
            db.FormulaDependencies.Add(edge);
            await db.SaveChangesAsync();

            var other = new TableDef(
                document.SheetDefId, EcrCode.Create($"PLAIN_{Guid.NewGuid().ToString("N")[..8]}"),
                new LocalizedText(new Dictionary<string, string> { ["en"] = "plain" }), 2, TableLayoutKind.Static, TableRowMode.Fixed);
            db.TableDefs.Add(other);
            await db.SaveChangesAsync();
            otherTable = other.Id;
            await db.Database.ExecuteSqlAsync($"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {document.TemplateVersionId}");
        }

        var before = await AnswerAsync(builder, document.TemplateVersionId);
        Assert.Contains(before, x => x.Contains("MonthColumn = True", StringComparison.Ordinal));

        string[] writes =
        [
            $"UPDATE cfg.FormulaDef SET Expression = N'2' WHERE Id = {formulaId}",
            $"UPDATE cfg.FormulaDef SET IsDeleted = 1 WHERE Id = {formulaId}",
            $"UPDATE cfg.ColumnDef SET DataType = 0 WHERE Id = {monthColumn}",
            $"UPDATE cfg.ColumnDef SET TableDefId = {otherTable} WHERE Id = {monthColumn}",
        ];
        foreach (var write in writes)
        {
            await using var db = Sql.CreateContext();
            var refused = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(write));
            Assert.InRange(refused.Number, 50001, 50005);
        }

        await using (var db = Sql.CreateContext())
        {
            var repaired = await new SourceReadEdgesBackfill(db) { OnlyFormulas = [formulaId], OnlyMethodologyVersions = [] }
                .RunAsync(CancellationToken.None);
            Assert.True(repaired > 0, "The start-up repair wrote nothing, so the test proves nothing.");
        }

        Assert.Equal(before, await AnswerAsync(builder, document.TemplateVersionId));
    }

    /// <summary>Metadata cache of the job; <c>null</c> - none, every job reads the rules itself.</summary>
    private Func<EcrDbContext, IMetadataCache>? _metadata;

    /// <summary>The second question about a published version, by another job, costs no command and gives the same rules.</summary>
    [Fact]
    public async Task The_rules_of_a_published_version_are_read_once_for_all_jobs()
    {
        var (builder, document) = await CrossReadVersionAsync();
        await PublishAsync(document.TemplateVersionId);
        var read = await AnswerAsync(builder, document.TemplateVersionId);

        using var memory = new MemoryCache(new MemoryCacheOptions());
        _metadata = db => new MetadataCache(memory, db);
        var first = await CountedAnswerAsync(document.TemplateVersionId);
        var second = await CountedAnswerAsync(document.TemplateVersionId);

        Assert.True(first.Commands > 0);
        Assert.Equal(0, second.Commands);
        Assert.NotEmpty(read);
        Assert.Equal(read, first.Answer);
        Assert.Equal(read, second.Answer);
    }

    /// <summary>
    /// A draft is read each time: its change is seen by the next job without any invalidation, also the last change before a
    /// publication made by another server.
    /// </summary>
    [Fact]
    public async Task A_changed_draft_and_a_version_published_after_it_are_seen_at_once()
    {
        var (builder, document) = await CrossReadVersionAsync();
        using var memory = new MemoryCache(new MemoryCacheOptions());
        _metadata = db => new MetadataCache(memory, db);
        var before = (await CountedAnswerAsync(document.TemplateVersionId)).Answer;

        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: null, offset: -1);
        var draft = (await CountedAnswerAsync(document.TemplateVersionId)).Answer;
        Assert.Equal(before.Count + 1, draft.Count);

        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: null, offset: -2);
        await PublishAsync(document.TemplateVersionId);
        var published = (await CountedAnswerAsync(document.TemplateVersionId)).Answer;
        Assert.Equal(before.Count + 2, published.Count);

        _metadata = null;
        Assert.Equal(await AnswerAsync(builder, document.TemplateVersionId), published);
    }

    /// <summary>A new version beside a kept one is read, and the two together give the same as one question for both.</summary>
    [Fact]
    public async Task A_new_version_beside_a_kept_one_is_read_and_adds_its_rules()
    {
        var (_, kept) = await CrossReadVersionAsync();
        await PublishAsync(kept.TemplateVersionId);
        using var memory = new MemoryCache(new MemoryCacheOptions());
        _metadata = db => new MetadataCache(memory, db);
        await CountedAnswerAsync(kept.TemplateVersionId);

        var (_, added) = await CrossReadVersionAsync();
        await PublishAsync(added.TemplateVersionId);
        var both = (await CountedAnswerAsync(kept.TemplateVersionId, added.TemplateVersionId)).Answer;

        _metadata = null;
        var read = (await CountedAnswerAsync(kept.TemplateVersionId, added.TemplateVersionId)).Answer;
        Assert.Equal(read, both);
        Assert.True(both.Count > (await CountedAnswerAsync(kept.TemplateVersionId)).Answer.Count);
    }

    /// <summary>A draft with a calculated month column that a formula reads.</summary>
    private async Task<(TestDocumentBuilder Builder, TestDocument Document)> CrossReadVersionAsync()
    {
        var builder = new TestDocumentBuilder(Sql.ConnectionString);
        var document = await builder.BuildAsync(monthColumns: 6);
        var column = await ColumnAsync(document.TableDefId, CellDataType.Calculated, month: 7);
        await DependencyAsync(document.TableDefId, kind: 0, table: document.TableDefId, column: column, offset: null);
        return (builder, document);
    }

    private async Task PublishAsync(int versionId)
    {
        await using var db = Sql.CreateContext();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.TemplateVersion SET Status = 1, PublishedAt = SYSUTCDATETIME(), PublishedByUserId = 1 WHERE Id = {versionId}");
    }

    /// <summary>The rules as a new job with a context of its own gets them, and the commands it sent for them.</summary>
    private async Task<(List<string> Answer, int Commands)> CountedAnswerAsync(params int[] versionIds)
    {
        var counter = new CommandCounter();
        await using var db = Sql.CreateContext(counter);
        var answer = await NewJob(new TestDocumentBuilder(Sql.ConnectionString), db, Press, null, null, null)
            .CrossReadRulesAsync(versionIds, CancellationToken.None);
        Assert.NotNull(answer);
        return ([.. answer!.Select(x => x.ToString()).Order(StringComparer.Ordinal)], counter.Count);
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private async Task<List<string>> AnswerAsync(TestDocumentBuilder builder, int versionId)
    {
        await using var db = builder.CreateContext();
        var answer = await NewJob(builder, db, Press, null, null, null).CrossReadRulesAsync([versionId], CancellationToken.None);
        Assert.NotNull(answer);
        return [.. answer!.Select(x => x.ToString()).Order(StringComparer.Ordinal)];
    }
}
