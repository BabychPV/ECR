// tests/Ecr.Infrastructure.Tests/Jobs/SourceChangeSubjectSweepTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ fx-calc-subject-recalc-triggers (AC-2): зміна, затвердження, повернення чи видалення документа-джерела (будь-який шаблон
/// <c>DOCVALUE</c>; усі ці шляхи сходяться в задачі «залежні від джерела») ставить прохід штампів розрахунків-суб'єктів — злиту
/// задачу <see cref="ICalcSubjectCompositionJob"/>. Правка довідника старої форми («довідник × рік») — ні: її ставить екран складу
/// газу сам. ⛔ Доказ: прибрати виклик <c>EnqueueSubjectSweepAsync</c> у задачі — червоне.
/// </summary>
public sealed class SourceChangeSubjectSweepTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public async Task Зміна_документа_джерела_ставить_прохід_розрахунків_суб_єктів()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        await new RegistryImpactRecalculationJob(Substitute.For<IRegistryImpactStore>(), Substitute.For<ICalculationTrigger>(), jobs: jobs)
            .ExecuteAsync(
                new RegistryImpactRecalculationRequest(0, [], "source 2097/5 approved", 2097, Month: 5, SourceTemplateId: 77, SourceProjectId: 3),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);

        await jobs.Received(1).EnqueueCoalescedAsync<ICalcSubjectCompositionJob>(
            CalcSubjectCompositionSweep.Target, null, Arg.Any<CancellationToken>(), null);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public async Task Правка_довідника_старої_форми_прохід_не_ставить()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();

        await new RegistryImpactRecalculationJob(Substitute.For<IRegistryImpactStore>(), Substitute.For<ICalculationTrigger>(), jobs: jobs)
            .ExecuteAsync(
                new RegistryImpactRecalculationRequest(82, [], "registry", 2097),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);

        await jobs.DidNotReceiveWithAnyArgs().EnqueueCoalescedAsync<ICalcSubjectCompositionJob>(default!, default, default, default);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait("Acceptance", "AC-2")]
    public async Task Збій_постановки_проходу_не_валить_задачу()
    {
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        jobs.EnqueueCoalescedAsync<ICalcSubjectCompositionJob>(default!, default, default, default)
            .ReturnsForAnyArgs<string>(_ => throw new InvalidOperationException("queue down"));

        await new RegistryImpactRecalculationJob(Substitute.For<IRegistryImpactStore>(), Substitute.For<ICalculationTrigger>(), jobs: jobs)
            .ExecuteAsync(
                new RegistryImpactRecalculationRequest(0, [], "source", 2097, Month: 5, SourceTemplateId: 77),
                Substitute.For<IJobProgress>(),
                CancellationToken.None);
    }
}
