// tests/Ecr.Infrastructure.Tests/Jobs/SourceDependencyWorld.cs
using Ecr.Application.Calculations;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.DocumentDependencies;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// B179 L2 → P4: світ «шаблон-джерело → шаблон-споживач читає його документ (<c>DOCVALUE</c>)» на справжньому SQL, періоди
/// 2099xx, власні шаблони на кожен тест (робоче джерело HSE400 і чужі дані не зачіпаються).
/// Ланка — назва джерела, яку споживач пише у формулу ДО того, як відомий шаблон; <see cref="BindingAsync"/> підставляє
/// справжній код і переводить споживачів у проєкт документа-джерела (кожен проєкт читає свій документ).
/// </summary>
/// <param name="sql">Фікстура.</param>
internal sealed class SourceDependencyWorld(SqlServerFixture sql)
{
    /// <summary>Рік світу.</summary>
    public const int Year = 2099;

    private static readonly DateTime Now = new(2026, 11, 18, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
    private int _counter;

    /// <summary>Ключ періоду місяця <paramref name="month"/> року світу.</summary>
    /// <param name="month">Місяць.</param>
    public static int Period(int month) => (Year * 100) + month;

    private readonly Dictionary<int, (string Code, List<TestDocument> Consumers, int? SourceTemplateId)> _links = [];

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> Projects = new();

    /// <summary>Проєкт документа-джерела зв'язаної ланки (частина ключа цілі).</summary>
    public static int ProjectOf(int sourceTemplateId) => Projects[sourceTemplateId];

    /// <summary>Нова ланка джерела; повертає (номер, назва для формули).</summary>
    public (int Id, string Code) Link()
    {
        var id = ++_counter;
        var code = $"SD{_tag}{id}";
        _links[id] = (code, [], null);
        return (id, code);
    }

    /// <summary>Документ (свій шаблон) з екземплярами за місяці <paramref name="months"/>; періоди відкриті.</summary>
    /// <param name="months">Місяці (перший — період будівника).</param>
    /// <param name="linkCode">Ланка джерела, яку читає формула колонки 2 (місяць періоду); <c>null</c> — без формули.</param>
    /// <param name="keys">
    /// Обсяг читання (<see cref="OverrideScope"/>): <c>[Period].Year, [Period].Sequence</c> — місяць (справжній граф),
    /// <c>[Period].Year</c> — рік, <c>[Period].Year, 5</c> — літеральний місяць 5, інше — усе.
    /// </param>
    public async Task<TestDocument> DocumentAsync(int[] months, string? linkCode = null, string keys = MonthKeys)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var document = await builder.BuildAsync(periodKey: Period(months[0]));
        foreach (var month in months.Skip(1))
        {
            await builder.AddPeriodInstanceAsync(document, new PeriodKey(Period(month)));
        }

        await using var db = sql.CreateContext();
        var periods = await db.Periods.Where(p => p.ProjectId == document.ProjectId).ToListAsync();
        foreach (var period in periods)
        {
            period.AdvanceTo(PeriodState.Open, Now);
        }

        if (linkCode is not null)
        {
            var formula = new FormulaDef(
                document.TableDefId, FormulaScope.Column, $"DOCVALUE('{linkCode}', 'FG_Internal', 'Density20')",
                ExpressionDialect.Template);
            formula.AssignColumn(document.ColumnDefIds[1]);
            db.FormulaDefs.Add(formula);
        }

        await db.SaveChangesAsync();
        if (linkCode is not null && keys != MonthKeys)
        {
            OverrideScope(document.TemplateId, keys);
        }

        if (linkCode is not null)
        {
            var (_, link) = _links.Single(l => l.Value.Code == linkCode);
            link.Consumers.Add(document);
            if (link.SourceTemplateId is { } source)
            {
                document = await AttachAsync(source, linkCode, document);
            }
        }

        return document;
    }

    /// <summary>
    /// Ланка → шаблон-джерело у стані <paramref name="state"/>, перерахунок залежних увімкнено; споживачі ланки — у проєкт
    /// документа-джерела. Повертає шаблон-джерело (ключ).
    /// </summary>
    public async Task<int> BindingAsync(int sourceTemplateId, int linkId, DocumentSourceState state = DocumentSourceState.Any)
    {
        var link = _links[linkId];
        _links[linkId] = link with { SourceTemplateId = sourceTemplateId };
        await MakeSourceAsync(sql, sourceTemplateId, state);
        if (await ProjectAsync(sourceTemplateId) is { } project)
        {
            Projects[sourceTemplateId] = project;
        }

        foreach (var consumer in link.Consumers)
        {
            await AttachAsync(sourceTemplateId, link.Code, consumer);
        }

        return sourceTemplateId;
    }

    /// <summary>Шаблон, як його бачить <c>DOCVALUE</c>: один документ на проєкт, таблиця-потік і налаштування джерела.</summary>
    public static async Task MakeSourceAsync(SqlServerFixture sql, int templateId, DocumentSourceState state = DocumentSourceState.Any)
    {
        await using var db = sql.CreateContext();
        await db.Templates.Where(x => x.Id == templateId).ExecuteUpdateAsync(x => x
            .SetProperty(y => y.SingleDocumentPerProject, true)
            .SetProperty(y => y.SourceState, state)
            .SetProperty(y => y.SourceRecalculateDependents, true));
        var tables = await (
                from v in db.TemplateVersions
                where v.TemplateId == templateId
                join s in db.SheetDefs on v.Id equals s.TemplateVersionId
                join d in db.TableDefs on s.Id equals d.SheetDefId
                orderby d.Id
                select new { d.Id, d.Code })
            .ToListAsync();
        if (tables.Count > 0 && !tables.Exists(t => t.Code.StartsWith("FG_", StringComparison.Ordinal)))
        {
            var first = tables[0].Id;
            await db.TableDefs.Where(d => d.Id == first).ExecuteUpdateAsync(x => x.SetProperty(y => y.Code, "FG_Internal"));
        }
    }

    /// <summary>Документ — у проєкт <paramref name="projectId"/> разом із його періодами, яких у проєкті ще немає.</summary>
    public static async Task MoveAsync(SqlServerFixture sql, long documentId, int projectId)
    {
        await using var db = sql.CreateContext();
        var old = await db.Documents.Where(d => d.Id == documentId).Select(d => d.ProjectId).SingleAsync();
        if (old == projectId)
        {
            return;
        }

        // Документ у чужому проєкті — документ приєднаного шаблону (doc.ProjectTemplate), інакше шаблон періоду взято б із проєкту-цілі.
        var own = await (
                from i in db.TableInstances
                where i.DocumentId == documentId
                join d in db.TableDefs on i.TableDefId equals d.Id
                join s in db.SheetDefs on d.SheetDefId equals s.Id
                join v in db.TemplateVersions on s.TemplateVersionId equals v.Id
                select new { v.TemplateId, VersionId = v.Id })
            .FirstAsync();
        await db.Database.ExecuteSqlAsync(
            $"INSERT doc.ProjectTemplate (ProjectId, TemplateId, CurrentTemplateVersionId) SELECT {projectId}, {own.TemplateId}, {own.VersionId} WHERE NOT EXISTS (SELECT 1 FROM doc.ProjectTemplate WHERE ProjectId = {projectId} AND TemplateId = {own.TemplateId})");
        await db.Documents.Where(d => d.Id == documentId).ExecuteUpdateAsync(x => x
            .SetProperty(d => d.ProjectId, projectId)
            .SetProperty(d => d.TemplateId, (int?)own.TemplateId));
        await db.Periods.Where(p => p.ProjectId == old && !db.Periods.Any(o => o.ProjectId == projectId && o.PeriodKeyValue == p.PeriodKeyValue))
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.ProjectId, projectId));
    }

    private async Task<TestDocument> AttachAsync(int sourceTemplateId, string code, TestDocument consumer)
    {
        await using var db = sql.CreateContext();
        var templateCode = await db.Templates.Where(x => x.Id == sourceTemplateId).Select(x => x.Code).SingleAsync();
        await db.Database.ExecuteSqlAsync(
            $"UPDATE cfg.FormulaDef SET Expression = REPLACE(Expression, {code}, {templateCode}) WHERE TableDefId = {consumer.TableDefId}");
        if (await ProjectAsync(sourceTemplateId) is not { } target)
        {
            return consumer;
        }

        await MoveAsync(sql, consumer.DocumentId, target);
        return consumer with { ProjectId = target };
    }

    private async Task<int?> ProjectAsync(int sourceTemplateId)
    {
        await using var db = sql.CreateContext();
        return await (
                from v in db.TemplateVersions
                where v.TemplateId == sourceTemplateId
                join s in db.SheetDefs on v.Id equals s.TemplateVersionId
                join d in db.TableDefs on s.Id equals d.SheetDefId
                join i in db.TableInstances on d.Id equals i.TableDefId
                join doc in db.Documents on i.DocumentId equals doc.Id
                orderby doc.Id descending
                select (int?)doc.ProjectId)
            .FirstOrDefaultAsync();
    }

    /// <summary>Біт «перераховувати залежних» джерела.</summary>
    public async Task SetRecalculateDependentsAsync(int sourceTemplateId, bool value)
    {
        await using var db = sql.CreateContext();
        await db.Templates.Where(x => x.Id == sourceTemplateId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.SourceRecalculateDependents, value));
    }

    /// <summary>Аркуш документа за період — у стан <paramref name="status"/> (подано/затверджено).</summary>
    public async Task SetSheetAsync(TestDocument document, int month, DocumentStatus status)
    {
        await using var db = sql.CreateContext();
        var approval = new ApprovalState(document.DocumentId, document.SheetDefId, Period(month));
        approval.Submit(userId: 5, Now);
        if (status == DocumentStatus.Approved)
        {
            approval.Approve(userId: 6, Now);
        }

        db.ApprovalStates.Add(approval);
        await db.SaveChangesAsync();
    }

    /// <summary>Період документа — закритий.</summary>
    public async Task CloseAsync(TestDocument document, int month)
    {
        await using var db = sql.CreateContext();
        var projectId = await db.Documents.Where(d => d.Id == document.DocumentId).Select(d => d.ProjectId).SingleAsync();
        var period = await db.Periods.SingleAsync(p => p.ProjectId == projectId && p.PeriodKeyValue == Period(month));
        period.TransitionTo(PeriodState.Closed, Now);
        await db.SaveChangesAsync();
    }

    /// <summary>✎ B179 L2 (замість N4-тесту RegistryImpactBoundConsumersTests): період документа — у пільговому стані Grace.</summary>
    public async Task GraceAsync(TestDocument document, int month)
    {
        await using var db = sql.CreateContext();
        var projectId = await db.Documents.Where(d => d.Id == document.DocumentId).Select(d => d.ProjectId).SingleAsync();
        var period = await db.Periods.SingleAsync(p => p.ProjectId == projectId && p.PeriodKeyValue == Period(month));
        period.TransitionTo(PeriodState.Grace, Now);
        await db.SaveChangesAsync();
    }

    /// <summary>Ключі місячного читання (обсяг справжнього ребра <c>DOCVALUE</c>).</summary>
    public const string MonthKeys = "[Period].Year, [Period].Sequence";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, PeriodScope> Scopes = new();

    /// <summary>
    /// Обсяг ребра споживача: <c>DOCVALUE</c> дає «місяць», ширші обсяги приходять через методології й читання їхніх
    /// результатів — тести розподілу періодів задають їх тут, решта графа справжня.
    /// </summary>
    public static void OverrideScope(int consumerTemplateId, string keys)
        => Scopes[consumerTemplateId] = keys switch
        {
            MonthKeys => PeriodScope.Month,
            "[Period].Year" => PeriodScope.Year,
            _ when keys.StartsWith("[Period].Year, ", StringComparison.Ordinal)
                => PeriodScope.FixedMonth(int.Parse(keys["[Period].Year, ".Length..], System.Globalization.CultureInfo.InvariantCulture)),
            _ => PeriodScope.All,
        };

    /// <summary>Справжній граф залежностей (без вікна ревізії — свіжі дані тесту видно одразу).</summary>
    public static IDependencyGraphProvider Graph(EcrDbContext db)
        => new ScopedGraph(new DependencyGraphProvider(
            db, new MemoryCache(new MemoryCacheOptions()), new RealFormulaEngine(), new MethodologyRegistryEdges(db),
            new CacheLifetimes(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30), TimeSpan.Zero)));

    private sealed class ScopedGraph(IDependencyGraphProvider inner) : IDependencyGraphProvider
    {
        public async Task<DependencyGraphSnapshot> GetAsync(CancellationToken ct) => Apply(await inner.GetAsync(ct));

        public async Task<DependencyGraphSnapshot> GetFreshAsync(CancellationToken ct) => Apply(await inner.GetFreshAsync(ct));

        private static DependencyGraphSnapshot Apply(DependencyGraphSnapshot graph)
            => graph with
            {
                TemplateDependencies = [.. graph.TemplateDependencies.Select(
                    d => Scopes.TryGetValue(d.ConsumerTemplateId, out var scope) ? d with { Scope = scope } : d)],
            };
    }

    /// <summary>Ціль перерахунку залежного документа за місяць.</summary>
    public static string DependentsTarget(TestDocument document, int month)
        => CalculationTrigger.DependentsTargetOf(document.DocumentId, new PeriodKey(Period(month)));

    private static LocalizedText Text(string en) => new(new Dictionary<string, string> { ["en"] = en });
}
