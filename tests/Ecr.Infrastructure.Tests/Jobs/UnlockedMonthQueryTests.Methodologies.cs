// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.Methodologies.cs
using System.Diagnostics;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>fx-returned-month-old-inputs: the months older than a methodology, when a project opens.</summary>
public sealed partial class UnlockedMonthQueryTests
{
    /// <summary>
    /// The project is locked while its months are marked: the number of commands is the same for 3 and for 200 documents, except the
    /// portions of the marks, and a portion stays below the number of locks at which the server locks the whole journal. Only the
    /// sheet that calculates by the methodology is marked, not an approved one and not a document without it. The published methodology
    /// is not bound itself: the bound one imports it.
    /// </summary>
    /// <param name="documents">Documents of the project.</param>
    [Theory]
    [InlineData(3)]
    [InlineData(200)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-returned-month-old-inputs")]
    public async Task Opening_a_project_marks_the_sheets_of_a_published_methodology_in_few_commands(int documents)
    {
        TestDocument chain;
        TestDocument other;
        IReadOnlyList<long> ids;
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            (chain, other) = (await BuildAsync(), await BuildAsync());
            await AddMonthsAsync(db, chain);
            ids = await AddDocumentsAsync(db, chain, documents + 1);
            await AddInstancesAsync(db, ids.Select((id, i) => (id, i == documents ? other.TableDefId : chain.TableDefId, false)));
            foreach (var id in ids)
            {
                foreach (var month in Months)
                {
                    AddRun(db, chain.ProjectId, month, id, Older, "doc", current: true);
                }
            }

            var approved = new ApprovalState(ids[0], chain.SheetDefId, Months[0]);
            approved.Submit(1, Created);
            approved.Approve(1, Created);
            db.ApprovalStates.Add(approved);
            await db.SaveChangesAsync();

            var imported = await PublishedMethodologyAsync(db, "I", Newer);
            var bound = await PublishedMethodologyAsync(db, "B", Created.AddDays(-10));
            db.MethodologyImports.Add(new MethodologyImport(bound.Version, imported.Methodology, bound.Methodology));
            db.CalculationBindings.Add(new CalculationBinding(chain.TableDefId, chain.ColumnDefIds[0], bound.Methodology, "E_CO2", "{}"));
            await db.SaveChangesAsync();
        }

        var capture = new Capture();
        await using var opening = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
        var trigger = Substitute.For<ICalculationTrigger>();
        _ = trigger.FilterRecalculableAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<CalculationTarget>>().ToList());
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(DateTime.UtcNow);
        var outbox = Substitute.For<IRecalcOutbox>();
        RecalcIntent? stored = null;
        _ = outbox.AddAsync(Arg.Do<RecalcIntent>(intent => stored = intent), Arg.Any<CancellationToken>()).Returns(new RecalcIntentRef(1));
        var service = new UnlockedMonthRecalculation(opening, trigger, Substitute.For<IBackgroundJobScheduler>(), outbox, clock);
        var time = Stopwatch.StartNew();
        await using (var transaction = await opening.Database.BeginTransactionAsync())
        {
            Assert.NotNull(await service.MarkAsync(new UnlockedMonths(chain.ProjectId), CancellationToken.None));
            await transaction.CommitAsync();
            var payload = RecalcIntents.Read<RecalcIntents.DocumentPeriodsPayload>(stored!.PayloadJson);
            Assert.Equal(documents * Months.Length, payload.Documents.Sum(d => d.PeriodKeys.Count));
        }

        Console.WriteLine($"METHODOLOGIES {documents} documents: {capture.Commands.Count} commands, {time.ElapsedMilliseconds} ms");
        Assert.Equal((documents * Months.Length) - 1, capture.Written.Sum());
        Assert.All(capture.Written, rows => Assert.InRange(rows, 0, 1000));
        Assert.InRange(capture.Commands.Count - capture.Written.Count, 1, 14);
        var marks = await opening.Database.SqlQuery<long>($"""
            SELECT DISTINCT DocumentId AS Value FROM aud.RowChange
             WHERE Origin = {CellChangeOrigins.MethodologyPublished} AND TableDefId = {chain.TableDefId}
            """).ToListAsync();
        Assert.Equal(ids.Take(documents).Order(), marks.Order());
    }

    private static async Task<(int Methodology, int Version)> PublishedMethodologyAsync(EcrDbContext db, string prefix, DateTime at)
    {
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = prefix });
        var methodology = new Methodology(EcrCode.Create($"{prefix}{Guid.NewGuid():N}"[..16].ToUpperInvariant()), name);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, at);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        db.MethodologyFormulas.Add(version.AddFormula(EcrCode.Create("F1"), "1", FormulaResultType.Number, null));
        version.Publish(1, "test", new DateOnly(2025, 1, 1), testsPassed: true, at);
        await db.SaveChangesAsync();
        return (methodology.Id, version.Id);
    }
}
