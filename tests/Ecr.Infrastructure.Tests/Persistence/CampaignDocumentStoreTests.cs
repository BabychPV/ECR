using System.Collections.Concurrent;
using System.Data.Common;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>✎ campaign-attention (B1/B2): кампанія по документах на реальному SQL Server.</summary>
/// <remarks>
/// ⚠ Рядки шукаються за ВЛАСНИМ Id: база <c>EcrTest_*</c> переживає прогін, і документи сусідніх тестів у тому самому
/// періоді законно стоять поруч (як у <see cref="CampaignSummaryStoreTests"/>).
/// </remarks>
[Collection("SqlServer")]
public sealed class CampaignDocumentStoreTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 1, 20, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Лічильники_аркушів_кожного_документа_тим_самим_правилом_що_й_огляд_проєктів()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();

        // Базовий документ — чернетка без рядка стану; далі по одному документу в кожному стані + повернутий.
        await ArrangeAsync(db, chain, chain.DocumentId, status: null);
        var submitted = await AddAsync(db, chain, DocumentStatus.Submitted);
        var approved = await AddAsync(db, chain, DocumentStatus.Approved);
        var rejected = await AddAsync(db, chain, DocumentStatus.Rejected);
        var returned = await AddAsync(db, chain, DocumentStatus.Draft);

        var facts = await new CampaignDocumentStore(db, new TestClock(Now)).LoadAsync(chain.PeriodKey.Value, CancellationToken.None);

        var byId = facts.Documents.Where(d => d.ProjectId == chain.ProjectId).ToDictionary(d => d.DocumentId);
        Assert.Equal(5, byId.Count);

        // ⛔ МУТАЦІЙНИЙ ДОКАЗ: `a.Status = 1` → `= 2` у Submitted агрегату — червоніють перші два кортежі.
        Assert.Equal((1, 1, 0, 0, 0, 0), Counts(byId[chain.DocumentId]));
        Assert.Equal((1, 0, 1, 0, 0, 0), Counts(byId[submitted]));
        Assert.Equal((1, 0, 0, 1, 0, 0), Counts(byId[approved]));
        Assert.Equal((1, 0, 0, 0, 1, 0), Counts(byId[rejected]));

        // Повернутий після подання (Reopen) — чернетка й «повернуто».
        Assert.Equal((1, 1, 0, 0, 0, 1), Counts(byId[returned]));

        // Найдавніше подання — лише в поданого, у UTC.
        Assert.Equal(DateTimeKind.Utc, byId[submitted].OldestSubmittedAtUtc!.Value.Kind);
        Assert.Null(byId[approved].OldestSubmittedAtUtc);

        // Проєкт кампанії й шаблон документа (шаблон версії періоду, коли власного немає).
        var project = Assert.Single(facts.Projects, p => p.ProjectId == chain.ProjectId);
        Assert.Equal(chain.PeriodKey.Value / 100, project.PeriodStart.Year);
        Assert.Equal(chain.TemplateId, byId[chain.DocumentId].TemplateId);
        Assert.NotNull(byId[chain.DocumentId].TemplateNameL10n);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Хто_діє_введення_даних_автор_і_подавач_відхиленого_B2()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        var rejected = await AddAsync(db, chain, DocumentStatus.Rejected);
        var author = await db.Users.Where(u => u.Id == 1).Select(u => u.DisplayName).SingleAsync();

        var names = await new CampaignDocumentStore(db, new TestClock(Now))
            .ResponsibleAsync(chain.PeriodKey.Value, [rejected], CancellationToken.None);

        Assert.Contains(author, names[rejected].DataEntry);
        Assert.False(names[rejected].Truncated);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "campaign-attention")]
    public async Task Звернень_до_бази_стільки_ж_на_один_документ_скільки_й_на_багато()
    {
        // ⛔ Без N+1: імена сторінки — стала кількість звернень (стани, маршрути, носії, імена), фактів періоду — теж.
        // МУТАЦІЙНИЙ ДОКАЗ: читати імена в циклі по документах — лічильник для трьох документів більший.
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(ct: CancellationToken.None);
        await using (var arrange = builder.CreateContext())
        {
            await ArrangeAsync(arrange, chain, chain.DocumentId, DocumentStatus.Submitted);
        }

        long[] many;
        await using (var arrange = builder.CreateContext())
        {
            many =
            [
                chain.DocumentId,
                await AddAsync(arrange, chain, DocumentStatus.Submitted),
                await AddAsync(arrange, chain, DocumentStatus.Rejected),
            ];
        }

        async Task<int> CommandsAsync(Func<CampaignDocumentStore, Task> act)
        {
            var recorder = new CommandCounter();
            await using var db = sql.CreateContext(recorder);
            await act(new CampaignDocumentStore(db, new TestClock(Now)));
            return recorder.Commands.Count;
        }

        var one = await CommandsAsync(s => s.ResponsibleAsync(chain.PeriodKey.Value, [chain.DocumentId], CancellationToken.None));
        var three = await CommandsAsync(s => s.ResponsibleAsync(chain.PeriodKey.Value, many, CancellationToken.None));
        Assert.Equal(one, three);
        Assert.InRange(three, 1, 8);

        var load = await CommandsAsync(s => s.LoadAsync(chain.PeriodKey.Value, CancellationToken.None));
        Assert.InRange(load, 1, 4);
    }

    private static (int Sheets, int Draft, int Submitted, int Approved, int Rejected, int Returned) Counts(
        Application.Ports.CampaignDocumentFact d)
        => (d.Sheets, d.Draft, d.Submitted, d.Approved, d.Rejected, d.Returned);

    /// <summary>Документ у стані; <see cref="DocumentStatus.Draft"/> — поданий і повернутий (Reopen).</summary>
    private static async Task<long> AddAsync(EcrDbContext db, TestDocument chain, DocumentStatus status)
    {
        var document = new Document(chain.ProjectId, $"CA-{Guid.NewGuid():N}"[..20], 1, Now);
        db.Documents.Add(document);
        await db.SaveChangesAsync(CancellationToken.None);
        await ArrangeAsync(db, chain, document.Id, status);
        return document.Id;
    }

    private static async Task ArrangeAsync(EcrDbContext db, TestDocument chain, long documentId, DocumentStatus? status)
    {
        if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == documentId && s.SheetDefId == chain.SheetDefId))
        {
            db.DocumentSheets.Add(new DocumentSheet(documentId, chain.SheetDefId));
        }

        if (status is { } target)
        {
            var state = new ApprovalState(documentId, chain.SheetDefId, chain.PeriodKey.Value);
            state.Submit(1, Now.AddDays(-3));
            switch (target)
            {
                case DocumentStatus.Approved:
                    state.Approve(1, Now);
                    break;
                case DocumentStatus.Rejected:
                    state.Reject(1, "campaign", Now);
                    break;
                case DocumentStatus.Draft:
                    state.Approve(1, Now);
                    state.Reopen(1, "campaign", Now);
                    break;
            }

            db.ApprovalStates.Add(state);
        }

        await db.SaveChangesAsync(CancellationToken.None);
    }

    /// <summary>Лічильник команд читання контексту.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands.Enqueue(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
