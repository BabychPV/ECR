// tests/Ecr.Infrastructure.Tests/Jobs/CalcSubjectRunJobMessageTests.cs
using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Jobs;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ integ-flert-methodologies (самоогляд): журнал задачі прогону суб'єкта називає відхилені рядки, але вміщається в
/// <c>JobProgress.Message</c> (<c>nvarchar(400)</c>) — інакше довгі причини валили б задачу вже ПІСЛЯ записаного прогону.
/// </summary>
public sealed class CalcSubjectRunJobMessageTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Повідомлення_називає_відхилені_рядки()
    {
        var message = CalcSubjectRunJob.ProgressMessage(Result([new CalcSubjectRejection("EF-1", "row.V < 0")]));

        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal(CalcSubjectRunJob.DoneDetailsKey, envelope.Key);
        Assert.Equal(("1", "EF-1: row.V < 0"), (envelope.Params!["rejected"], envelope.Params["details"]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Довгі_причини_обрізано_до_межі_стовпця()
    {
        var reason = new string('x', 300);
        var message = CalcSubjectRunJob.ProgressMessage(
            Result([.. Enumerable.Range(1, 5).Select(i => new CalcSubjectRejection($"EF-{i}", reason))]));

        Assert.Equal(JobProgressMessageCodec.MaxEncodedLength, message.Length);
        Assert.True(JobProgressMessageCodec.TryDecode(message, out var envelope));
        Assert.Equal(("7", "10"), (envelope.Params!["run"], envelope.Params["rows"]));
        Assert.EndsWith("…", envelope.Params["details"], StringComparison.Ordinal);
    }

    private static CalcSubjectRunResult Result(IReadOnlyList<CalcSubjectRejection> rejections)
        => new(7, 10, 20, 0, 0) { RowsRejected = rejections.Count, Rejections = rejections };
}
