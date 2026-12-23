// tests/Ecr.Infrastructure.Tests/Jobs/CalcSubjectJobCacheScopeTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-recalc-coalesce (D1, п. 5): задачі суб'єктів розрахунку відкривають кеш виконання (<see cref="CalculationJobCache"/>),
/// як <c>RecalculationJob</c>, — тоді опис шаблону-джерела (<c>SourceDocumentCompositionReader.PerJobAsync</c>) читається раз на виконання.
/// Що під областю опис читається раз, а дані щоразу (лічильник команд), — <c>SourceDocumentCompositionCacheTests</c>
/// («У_задачі_перерахунку_опис_шаблону_читається_раз_а_дані_щоразу»); тут — що задачі цю область справді відкривають і закривають.
/// </summary>
public sealed class CalcSubjectJobCacheScopeTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Прохід_складу_іде_в_області_кешу_задачі_і_закриває_її()
    {
        CalculationJobCache? seen = null;
        var store = Substitute.For<ICalcSubjectStore>();
        store.ListAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            seen = CalculationJobCache.Current;
            return Task.FromResult<IReadOnlyList<CalcSubjectInfo>>([]);
        });
        var sweep = new CalcSubjectCompositionSweep(
            store, Substitute.For<IBackgroundJobScheduler>(), Substitute.For<ICalcSubjectSyncStore>(), Substitute.For<IClock>());

        await new CalcSubjectCompositionJob(sweep).ExecuteAsync(null, Substitute.For<IJobProgress>(), CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Null(CalculationJobCache.Current);
    }

    /// <summary>
    /// Область відкриває <see cref="CalcSubjectRunJob"/>; потокова задача (<see cref="CalcSubjectStreamRunJob"/>) делегує їй —
    /// обидві перевіряються окремо (огляд L #1312: тест мав покривати саме змінений клас).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public async Task Прогін_суб_єкта_іде_в_області_кешу_задачі_і_закриває_її(bool stream)
    {
        CalculationJobCache? seen = null;
        var store = Substitute.For<ICalcSubjectStore>();
        store.FindAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            seen = CalculationJobCache.Current;
            return Task.FromResult<CalcSubjectInfo?>(null);
        });
        var handler = new RunCalcSubjectHandler(
            store,
            Substitute.For<ICalcSubjectEvaluator>(),
            [],
            Substitute.For<IClock>(),
            Substitute.For<ICalcSubjectRowSource>(),
            Substitute.For<ICalcSubjectSyncStore>());
        IBackgroundJob job = stream ? new CalcSubjectStreamRunJob(handler) : new CalcSubjectRunJob(handler);

        // Суб'єкта немає — прогін відмовляє; важливо лише, що звернення до сховища вже було в області кешу задачі.
        await Assert.ThrowsAnyAsync<Exception>(() => job
            .ExecuteAsync(new CalcSubjectRunRequest(1, 202611), Substitute.For<IJobProgress>(), CancellationToken.None));

        Assert.NotNull(seen);
        Assert.Null(CalculationJobCache.Current);
    }
}
