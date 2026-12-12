// tests/Ecr.Calculations.Tests/Scripting/ScriptPreviewSourceGateTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Calculations.Tests.Scripting;

/// <summary>
/// ✎ AZ-1: справжній <see cref="ScriptPreviewRunner"/> над справжнім <see cref="ScriptCalculationModule"/> — (1) значення
/// DOCVALUE і STREAMVALUE доходять до ВІДПОВІДІ перегляду (тому доступ до джерел і потрібен), (2) рушій кличе рішення про
/// джерела з тим, що справді прочитає, і (3) відмова зупиняє прогін ДО першого читання.
/// </summary>
/// <remarks>
/// Мутації: прибрати виклик <c>AuthorizeSources</c> з <c>ScriptCalculationModule.PrepareAsync</c> або перенести його після
/// читань — червоніють <see cref="Відмова_зупиняє_прогін_до_читання_документів_джерел_і_потоків"/> і
/// <see cref="Відмова_зупиняє_прогін_до_завантаження_довідників"/>; не передати його з <c>ScriptPreviewRunner</c> — теж.
/// </remarks>
public sealed class ScriptPreviewSourceGateTests
{
    private const int ProjectId = 5;
    private const long SourceDocumentId = 9_001;

    private const string Script = """
        rows from T1;
        var leakedDoc = DOCVALUE("HSE400", "FG_Internal", "Density20");
        var leakedStream = STREAMVALUE("S1", "Density", period.End, "Unit", "U1");
        output X : t = row.V;
        """;

    private static (ScriptStand Stand, FakeSourceDocumentValues Sources, CountingReferenceRows Streams) Arrange()
    {
        var sources = new FakeSourceDocumentValues()
            .Document(ScriptStand.DocumentId, ProjectId)
            .DocumentId(ProjectId, "HSE400", 2099, SourceDocumentId)
            .Value(ProjectId, "HSE400", 2099, 1, "FG_Internal", "Density20", 0.8125m);
        var streams = new CountingReferenceRows(
            new CalcSubjectReferenceRow("S1", "a", new DateTime(2099, 1, 10, 0, 0, 0, DateTimeKind.Utc), null, """{"Unit":"U1","Density":0.4375}"""));
        var stand = new ScriptStand(Script) { SourceDocuments = sources, ReferenceRows = streams };
        stand.AddTable("T1").Column("V").Row("R1", ("V", 2m));
        return (stand, sources, streams);
    }

    private static ScriptPreviewRequest Request(ScriptStand stand, Func<ScriptDataSources, CancellationToken, Task>? authorize)
        => new(ScriptStand.VersionId, stand.Text, ScriptStand.DocumentId, ScriptStand.PeriodValue, TableInstanceId: null, MaxRows: 50)
        {
            AuthorizeSources = authorize,
        };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Значення_DOCVALUE_і_STREAMVALUE_доходять_до_відповіді_а_рушій_називає_саме_ці_джерела()
    {
        var (stand, _, _) = Arrange();
        ScriptDataSources? seen = null;

        var result = await stand.PreviewRunner().RunAsync(
            Request(stand, (sources, _) =>
            {
                seen = sources;
                return Task.CompletedTask;
            }),
            CancellationToken.None);

        // Доказ витоку: величини `var` віддаються текстом у відповіді перегляду — прочитане скриптом бачить людина.
        var values = Assert.Single(Assert.Single(result.Tables).Rows).Values;
        Assert.Equal("0.8125", values.Single(v => v.Name == "leakedDoc").Text);
        Assert.Equal("0.4375", values.Single(v => v.Name == "leakedStream").Text);

        Assert.NotNull(seen);
        Assert.Equal(["HSE400"], seen!.SourceTemplates);
        Assert.Equal([SourceDocumentId], seen.SourceDocumentIds!);
        Assert.Equal(["S1"], seen.ReferenceStreams);
        Assert.Empty(seen.RegistryIds);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Відмова_зупиняє_прогін_до_читання_документів_джерел_і_потоків()
    {
        var (stand, sources, streams) = Arrange();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stand.PreviewRunner().RunAsync(
            Request(stand, (_, _) => throw new UnauthorizedAccessException()), CancellationToken.None));

        Assert.Empty(sources.Reads);
        Assert.Equal(0, streams.Reads);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Відмова_зупиняє_прогін_до_завантаження_довідників()
    {
        var loader = Substitute.For<IRegistrySnapshotLoader>();
        var stand = new ScriptStand("""
            rows from T1;
            var secret = REGFIELD(REGFIND("GAS", "H2S"), "MOL");
            output X : t = row.V;
            """) { RegistryLoader = loader };
        var gas = new RegistryDef(EcrCode.Create("GAS"), new LocalizedText(new Dictionary<string, string> { ["en"] = "GAS" }), false);
        typeof(Entity<int>).GetProperty("Id")!.SetValue(gas, 77);
        stand.RegistryDefinitions.Add(gas);
        stand.AddTable("T1").Column("V").Row("R1", ("V", 2m));
        ScriptDataSources? seen = null;

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stand.PreviewRunner().RunAsync(
            Request(stand, (sources, _) =>
            {
                seen = sources;
                throw new UnauthorizedAccessException();
            }),
            CancellationToken.None));

        Assert.Equal([77], seen!.RegistryIds);
        Assert.Empty(loader.ReceivedCalls());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage7)]
    [Trait("Finding", "AZ-1")]
    public async Task Читач_що_не_вміє_назвати_документи_джерела_дає_null_а_не_порожньо()
    {
        var sources = new FakeSourceDocumentValues()
            .Document(ScriptStand.DocumentId, ProjectId)
            .Value(ProjectId, "HSE400", 2099, 1, "FG_Internal", "Density20", 0.8125m);
        var stand = new ScriptStand(Script) { SourceDocuments = sources };
        stand.AddTable("T1").Column("V").Row("R1", ("V", 2m));
        ScriptDataSources? seen = null;

        await stand.PreviewRunner().RunAsync(
            Request(stand, (s, _) =>
            {
                seen = s;
                return Task.CompletedTask;
            }),
            CancellationToken.None);

        Assert.Null(seen!.SourceDocumentIds);
    }

    /// <summary>Сховище рядків потоків, що рахує читання.</summary>
    private sealed class CountingReferenceRows(params CalcSubjectReferenceRow[] rows) : ICalcSubjectReferenceRows
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<CalcSubjectReferenceRow>> ReadAsync(
            IReadOnlyCollection<string> streamCodes, DateTime until, CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<CalcSubjectReferenceRow>>(
                [.. rows.Where(r => streamCodes.Contains(r.StreamCode, StringComparer.OrdinalIgnoreCase) && r.SourceTime < until)]);
        }
    }
}
