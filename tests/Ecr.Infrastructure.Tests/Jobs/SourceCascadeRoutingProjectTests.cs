// tests/Ecr.Infrastructure.Tests/Jobs/SourceCascadeRoutingProjectTests.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3, AC-7, P-1130-HSE400-PROJ): відображення «зміна джерела → споживачі» ключоване
/// шаблоном-джерелом; ребро лише прямого посилання (<c>DOCVALUE</c>) будить лише проєкт документа-джерела, ребро зі зв'язкою
/// B80 (Land v24 із REGFIND, до P4) — усі проєкти, як доти; ціль задачі розбирається в обох формах (b/t, -p).
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): прибрати фільтр проєкту в <c>SourceCascadeRouting.ConsumersAsync</c> →
/// <see cref="Пряме_посилання_будить_лише_проєкт_джерела"/> червоний; фільтрувати й ребра зі зв'язкою (без
/// <c>ProjectScoped</c>) → <see cref="Ребро_зі_зв_язкою_будить_усі_проєкти_AC7"/> червоний.
/// </remarks>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait("Directive", "hse400-direct-ref")]
public sealed class SourceCascadeRoutingProjectTests
{
    private const int Source = 10;
    private const int Consumer = 20;

    private static IRegistryImpactStore Impact()
    {
        var impact = Substitute.For<IRegistryImpactStore>();
        impact.ListTemplateConsumersRoutedAsync(
                Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<int?>(),
                Arg.Any<IReadOnlySet<int>?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<RegistryImpactRow>>(
            [
                new RegistryImpactRow(96, "LAND-96", 7, 209903, PeriodState.Open, "-"),
                new RegistryImpactRow(500, "LAND-500", 8, 209903, PeriodState.Open, "-"),
            ]));
        return impact;
    }

    private static DependencyGraphSnapshot Graph(int? bindingId)
        => new(
            "r", [], [],
            [new TemplateDependency(Source, Consumer, bindingId, bindingId is null ? null : 100, PeriodScope.Month, true, false, Direct: bindingId is null)],
            [[Source], [Consumer]], [], []);

    [Fact]
    public async Task Пряме_посилання_будить_лише_проєкт_джерела()
    {
        var routed = await SourceCascadeRouting.ConsumersAsync(
            Graph(bindingId: null), Impact(), -Source, 2099, 3, null, CancellationToken.None, sourceProjectId: 7);

        Assert.Equal([96L], Assert.Single(routed).Rows.Select(r => r.DocumentId));
    }

    [Fact]
    public async Task Ребро_зі_зв_язкою_будить_усі_проєкти_AC7()
    {
        var routed = await SourceCascadeRouting.ConsumersAsync(
            Graph(bindingId: 1), Impact(), 1, 2099, 3, null, CancellationToken.None, sourceProjectId: 7);

        Assert.Equal([96L, 500L], Assert.Single(routed).Rows.Select(r => r.DocumentId).Order());
    }

    [Fact]
    public async Task Зміна_налаштувань_джерела_без_проєкту_будить_усіх()
    {
        var routed = await SourceCascadeRouting.ConsumersAsync(
            Graph(bindingId: null), Impact(), -Source, 2099, 3, null, CancellationToken.None);

        Assert.Equal(2, Assert.Single(routed).Rows.Count);
    }

    [Theory]
    [InlineData("source-change-b4-y2099-m3", 4, 3, null, false)]
    [InlineData("src-t10-y2099-m3-p7", -10, 3, 7, false)]
    [InlineData("src-t10-y2099-p7-appr", -10, null, 7, true)]
    public void Ціль_задачі_впливу_розбирається_в_обох_формах(string target, int edgeKey, int? month, int? project, bool approved)
    {
        Assert.True(SourceChangeKey.TryParse(target, out SourceChangeKey.Parsed key));
        Assert.Equal(new SourceChangeKey.Parsed(edgeKey, 2099, month, project, approved), key);
        Assert.Equal(
            target,
            edgeKey < 0
                ? RegistryImpactRecalculationTarget.ForDirectSourceChange(-edgeKey, 2099, month, project, approved)
                : RegistryImpactRecalculationTarget.ForSourceChange(edgeKey, 2099, month, approved));
    }

    /// <summary>Ціль із типом задачі й guid уміщається в <c>JobId nvarchar(100)</c> (дзеркало Quartz) — інакше 500.</summary>
    [Fact]
    public void Ціль_прямого_посилання_вміщається_в_JobId()
        => Assert.True(
            $"{nameof(IRegistryImpactRecalculationJob)}~{RegistryImpactRecalculationTarget.ForDirectSourceChange(99999, 2099, 12, 99999, true)}~{Guid.NewGuid():N}".Length <= 100);
}
