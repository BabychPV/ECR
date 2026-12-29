using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Application.Projects.Archive;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// A person archives a project while somebody reopens two of its months: the refusal has to say which months, in the language of the
/// person. Through the handler and the error pipeline of the application.
/// </summary>
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Architecture)]
public sealed class ArchivingRefusalSentenceTests
{
    private const int March = 202603;

    private const int August = 202608;

    private static readonly DateTime Now = new(2026, 2, 10, 9, 0, 0, DateTimeKind.Utc);

    private readonly IPeriodStore _periods = Substitute.For<IPeriodStore>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IArchiveReadinessStore _store = Substitute.For<IArchiveReadinessStore>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();

    public ArchivingRefusalSentenceTests()
    {
        _clock.UtcNow.Returns(Now);
        _user.UserId.Returns(9);
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<Func<CancellationToken, Task>>(0)(call.ArgAt<CancellationToken>(1)));
        _access.BuildProfileAsync(9, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = 9 }
                .Permission("Project.Manage")
                .Grant(ResourceKind.Project, 10, GrantLevel.Manage)
                .Build());
        _access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());
        ReadableSheets.Arrange(_access, 10);
        _store.ReadAsync(Arg.Any<int>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new ArchiveReadinessData([], [], 0, 0));
    }

    /// <summary>Red before the fix: the sentence has <c>({periodKeys})</c> where the two months should be.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    [InlineData("kz")]
    public async Task Two_months_reopened_during_the_archiving_are_named(string language)
    {
        var project = ArrangeClosed(reopened: [March, August]);

        var sentence = await SentenceAsync(project, "err.ECR-PRD-0409.archivePeriodsChanged", language);

        Assert.False(
            sentence.Contains('{', StringComparison.Ordinal),
            $"The person reads the name of a parameter instead of the two months: {sentence}");
        foreach (var month in new[] { March, August })
        {
            Assert.True(Names(sentence, month, language), $"The month {month} changed, but the sentence does not name it: {sentence}");
        }
    }

    /// <summary>Control, green today: the refusal of the same handler because of a submitted sheet names the sheet and its month.</summary>
    [Theory]
    [InlineData("en")]
    [InlineData("ru")]
    [InlineData("kz")]
    public async Task A_submitted_sheet_that_stops_the_archiving_is_named(string language)
    {
        var project = ArrangeClosed(reopened: []);
        var name = new LocalizedText(new Dictionary<string, string> { ["en"] = "Pumps", ["ru"] = "Pumps", ["kz"] = "Pumps" });
        var submitted = new SheetPeriodStatus(7, "DOC-7", 100, "F1", name, 1, March, 1, false, false, true);
        _store.ReadAsync(project.Id, Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(new ArchiveReadinessData([submitted], [], 0, 0));

        var sentence = await SentenceAsync(project, "err.ECR-PRD-0409.archiveSubmittedNotApproved", language);

        Assert.DoesNotContain("{", sentence, StringComparison.Ordinal);
        Assert.Contains("DOC-7", sentence, StringComparison.Ordinal);
        Assert.True(Names(sentence, March, language), sentence);
    }

    /// <summary>The month as a number, or by its name in the language.</summary>
    private static bool Names(string sentence, int month, string language)
    {
        var text = month.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var number = month % 100;
        var name = RefusalSentences.Catalog(language).Strings[$"periods.month.{number}"];
        return sentence.Contains(text, StringComparison.Ordinal)
               || sentence.Contains(text.Insert(4, "-"), StringComparison.Ordinal)
               || sentence.Contains(name, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string> SentenceAsync(Project project, string messageKey, string language)
    {
        var handler = new ArchiveProjectHandler(_periods, _access, _user, _uow, _clock, readiness: _store, audit: _audit);

        var refusal = await Assert.ThrowsAsync<ConcurrencyConflictException>(() => handler.HandleAsync(project.Id, CancellationToken.None));

        Assert.Equal(messageKey, refusal.Details!["messageKey"]);
        return await RefusalSentences.OfAsync(refusal, language);
    }

    /// <summary>A project whose months were read as closed; the reopened ones are open again when they are read under the lock.</summary>
    private Project ArrangeClosed(int[] reopened)
    {
        var project = ProjectBuilder.Project(timeZoneId: "UTC");
        ProjectBuilder.Attach(project, PeriodCalendar.Build(project, ProjectBuilder.Policy(), TimeZoneInfo.Utc, []));
        project.Activate(Now);
        foreach (var period in project.Periods)
        {
            period.TransitionTo(PeriodState.Open, Now);
            period.TransitionTo(PeriodState.Grace, Now);
            period.TransitionTo(PeriodState.Closed, Now);
        }

        _periods.FindProjectAsync(project.Id, Arg.Any<CancellationToken>()).Returns(project);
        _periods.GetPeriodStatesAsync(project.Id, null, Arg.Any<CancellationToken>())
            .Returns(project.Periods
                .Select(p => new PeriodStateRef(p.PeriodKeyValue, reopened.Contains(p.PeriodKeyValue) ? PeriodState.Grace : p.State))
                .ToList());
        return project;
    }
}
