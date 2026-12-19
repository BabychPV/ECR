// tests/Ecr.Application.Tests/Calculations/CalculationTriggerBatchTests.World.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using NSubstitute;

namespace Ecr.Application.Tests.Calculations;

public sealed partial class CalculationTriggerBatchTests
{
    /// <summary>Дані світу тесту й підміни портів над ними — поштучні й пакетні методи відповідають з тих самих даних.</summary>
    private sealed class World
    {
        private readonly Dictionary<(long Doc, int Period), Cell> cells = [];
        private readonly Dictionary<long, Doc> docs = [];

        public static World Random(int seed, int documents)
        {
            var random = new Random(seed);
            var world = new World();
            PeriodState?[] states = [null, PeriodState.Scheduled, PeriodState.Open, PeriodState.Open, PeriodState.Grace, PeriodState.Closed];
            for (long doc = 1; doc <= documents; doc++)
            {
                var included = random.Next(4) switch { 0 => Array.Empty<int>(), 1 => [10], _ => [10, 11] };
                var copies = included.Length > 0 && random.Next(3) == 0 ? new[] { (Sheet: 10, Copy: 1000 + doc) } : [];
                foreach (var period in PeriodKeys)
                {
                    var cell = world.Add(doc, period, states[random.Next(states.Length)], included, copies);
                    world.docs[doc].Window = random.Next(3) == 0 ? RecalculationWindowState.Ended : RecalculationWindowState.Open;
                    world.docs[doc].Archived = random.Next(8) == 0;
                    foreach (var sheet in included.Concat(random.Next(5) == 0 ? ExtraSheet : Array.Empty<int>()))
                    {
                        AddSheet(cell, doc, sheet, null, period, random);
                    }

                    foreach (var (sheet, copy) in copies)
                    {
                        AddSheet(cell, doc, sheet, copy, period, random);
                    }
                }
            }

            return world;
        }

        private static void AddSheet(Cell cell, long doc, int sheet, long? copy, int period, Random random)
        {
            // Найчастіше «затверджено» — щоб правило «затверджено все» (B79) траплялось часто.
            switch (random.Next(6))
            {
                case 0:
                    break;
                case 1:
                    cell.Sheets.Add(new ApprovalState(doc, sheet, period, copy));
                    break;
                case 2:
                    cell.Sheets.Add(Sheet(doc, sheet, copy, approve: false, period));
                    break;
                default:
                    cell.Sheets.Add(Sheet(doc, sheet, copy, approve: true, period));
                    break;
            }
        }

        public Cell Add(long doc, int period, PeriodState? state, int[]? included = null, (int Sheet, long Copy)[]? copies = null)
        {
            docs.TryAdd(doc, new Doc { Included = included ?? [], Copies = copies ?? [] });

            return cells[(doc, period)] = new Cell { State = state };
        }

        public List<CalculationTarget> Targets(int seed)
        {
            var random = new Random(seed + 1);
            var all = cells.Keys.Select(k => new CalculationTarget(k.Doc, new PeriodKey(k.Period))).ToList();

            // Пакет — частина пар у випадковому порядку, з повторами (кілька таблиць одного документа).
            var picked = all.Where(_ => random.Next(4) != 0).OrderBy(_ => random.Next()).ToList();
            picked.AddRange(picked.Take(5));
            return picked;
        }

        public IBackgroundJobScheduler Jobs(List<string> queued)
        {
            var jobs = Substitute.For<IBackgroundJobScheduler>();
            jobs.EnqueueCoalescedAsync<IRecalculationJob>(
                    Arg.Any<string>(), Arg.Any<object?>(), Arg.Any<CancellationToken>(), Arg.Any<int?>())
                .Returns(ci =>
                {
                    var target = ci.ArgAt<string>(0);
                    queued.Add($"{target}|{JsonSerializer.Serialize(ci.ArgAt<object?>(1), JsonSerializerOptions.Web)}|{ci.ArgAt<int?>(3)}");
                    return Task.FromResult($"IRecalculationJob~{target}");
                });
            return jobs;
        }

        public IPeriodStore Periods()
        {
            var periods = Substitute.For<IPeriodStore>();
            periods.FindPeriodStateAsync(Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult(StateOf(ci.ArgAt<long>(0), ci.ArgAt<int>(1))));
            periods.FindPeriodStatesOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult<IReadOnlyDictionary<long, PeriodState?>>(
                    ci.ArgAt<IReadOnlyCollection<long>>(0).Distinct().ToDictionary(d => d, d => StateOf(d, ci.ArgAt<int>(1)))));
            periods.FindRecalculationWindowAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult(docs.TryGetValue(ci.ArgAt<long>(0), out var d) ? d.Window : RecalculationWindowState.Open));
            periods.IsDocumentProjectArchivedOrArchivingAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult(docs.TryGetValue(ci.ArgAt<long>(0), out var d) && d.Archived));
            periods.DocumentsWithArchivedProjectAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult<IReadOnlySet<long>>(
                    ci.ArgAt<IReadOnlyCollection<long>>(0).Where(d => docs.TryGetValue(d, out var x) && x.Archived).ToHashSet()));
            return periods;
        }

        public IWorkflowStore Workflow()
        {
            var workflow = Substitute.For<IWorkflowStore>();
            workflow.GetSheetsAsync(Arg.Any<long>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult(SheetsOf(ci.ArgAt<long>(0), ci.ArgAt<PeriodKey>(1).Value)));
            workflow.GetSheetsOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<PeriodKey>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<ApprovalState>>>(
                    ci.ArgAt<IReadOnlyCollection<long>>(0).Distinct()
                        .ToDictionary(d => d, d => SheetsOf(d, ci.ArgAt<PeriodKey>(1).Value))));
            return workflow;
        }

        public IDocumentStore Documents()
        {
            var documents = Substitute.For<IDocumentStore>();
            documents.GetIncludedSheetIdsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult(IncludedOf(ci.ArgAt<long>(0))));
            documents.GetIncludedSheetIdsOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<int>>>(
                    ci.ArgAt<IReadOnlyCollection<long>>(0).Distinct().ToDictionary(d => d, IncludedOf)));
            return documents;
        }

        public IDocumentSheetCopyStore Copies()
        {
            var copies = Substitute.For<IDocumentSheetCopyStore>();
            copies.ListGroupsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult(GroupsOf(ci.ArgAt<long>(0))));
            copies.ListGroupsOfDocumentsAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
                .Returns(ci => Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<SheetCopyGroupInfo>>>(
                    ci.ArgAt<IReadOnlyCollection<long>>(0).Distinct().ToDictionary(d => d, GroupsOf)));
            return copies;
        }

        private PeriodState? StateOf(long doc, int period) => cells.TryGetValue((doc, period), out var c) ? c.State : null;

        private IReadOnlyList<ApprovalState> SheetsOf(long doc, int period)
            => cells.TryGetValue((doc, period), out var c) ? [.. c.Sheets] : [];

        private IReadOnlyList<int> IncludedOf(long doc) => docs.TryGetValue(doc, out var d) ? d.Included : [];

        private IReadOnlyList<SheetCopyGroupInfo> GroupsOf(long doc)
            => docs.TryGetValue(doc, out var d)
                ? [.. d.Copies.GroupBy(c => c.Sheet).Select(g => new SheetCopyGroupInfo(
                    g.Key, null, [.. g.Select((c, i) => new SheetCopyOrdinal(c.Copy, (short)(i + 2)))]))]
                : [];

        public sealed class Cell
        {
            public PeriodState? State { get; init; }

            public List<ApprovalState> Sheets { get; } = [];
        }

        private sealed class Doc
        {
            public int[] Included { get; init; } = [];

            public (int Sheet, long Copy)[] Copies { get; init; } = [];

            public RecalculationWindowState Window { get; set; }

            public bool Archived { get; set; }
        }
    }
}
