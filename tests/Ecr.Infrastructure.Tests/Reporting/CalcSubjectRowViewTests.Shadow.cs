// tests/Ecr.Infrastructure.Tests/Reporting/CalcSubjectRowViewTests.Shadow.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

public sealed partial class CalcSubjectRowViewTests
{
    /// <summary>
    /// F198: a shadow stream (it calculates beside another stream, only to compare the numbers) is known by what it was set up as, not by the
    /// ending of its code. One whose code ends otherwise must stay out of the reports too, or its volumes are counted twice.
    /// </summary>
    /// <remarks>
    /// The mark is <c>calc.CalcSubject.ShadowOfId</c>. Until the migration adds it nobody can say that this stream is a shadow, and it stands
    /// in every place the test names: that is the red of today.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task A_shadow_stream_with_another_ending_of_the_code_is_not_in_the_reports()
        => Assert.Equal([], await ReportedInAsync("_CHECK", isShadow: true));

    /// <summary>
    /// F198, the other side: the ending says nothing by itself. An ordinary stream <c>X_PI</c> beside a stream <c>X</c>, not marked as its shadow,
    /// is reported as every other stream is.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task An_ordinary_stream_is_in_the_reports_whatever_its_code_ends_with()
        => Assert.Equal(
            ["the list of streams", "the sources of a dataset", "rpt.cs_*", "rpt.v_CalcSubjectRow", "rpt.v_FlaringResults"],
            await ReportedInAsync("_PI", isShadow: false));

    /// <summary>The places that show the stream <c>X + ending</c> as an ordinary one while the stream <c>X</c> stands beside it.</summary>
    private async Task<List<string>> ReportedInAsync(string ending, bool isShadow)
    {
        var kit = await ArrangeAsync(withMethodology: true);
        var baseCode = "SHD_" + _tag;
        var code = baseCode + ending;
        int baseId;
        await using (var db = Context())
        {
            var stream = await db.CalcSubjects.AsNoTracking().SingleAsync(s => s.Id == kit.SubjectId);
            var other = new CalcSubject(
                baseCode, "Beside " + _tag, stream.DataSourceId, "SELECT 1", "EventId", null, stream.MethodologyId, CalcSubjectGrain.Event, null);
            db.CalcSubjects.Add(other);
            await db.SaveChangesAsync();
            baseId = other.Id;
        }

        await ExecAsync($"UPDATE calc.CalcSubject SET Code = N'{code}' WHERE Id = {kit.SubjectId};");
        if (isShadow)
        {
            await ExecAsync($"""
                IF COL_LENGTH(N'calc.CalcSubject', N'ShadowOfId') IS NOT NULL
                    EXEC (N'UPDATE calc.CalcSubject SET ShadowOfId = {baseId} WHERE Id = {kit.SubjectId};');
                """);
        }

        await GenerateAsync(kit.SubjectId);
        var places = new List<string>();
        await using (var db = Context())
        {
            if (!(await new CalcSubjectStore(db, null!).FindAsync(kit.SubjectId, default))!.IsShadow)
            {
                places.Add("the list of streams");
            }

            if ((await new ReportDatasetStore(db).CalcSubjectsAsync(default)).Any(s => s.Code == code))
            {
                places.Add("the sources of a dataset");
            }
        }

        if (await ViewExistsAsync("cs_" + code))
        {
            places.Add("rpt.cs_*");
        }

        foreach (var view in new[] { "rpt.v_CalcSubjectRow", "rpt.v_FlaringResults" })
        {
            if (await CountAsync($"SELECT COUNT(*) FROM {view} WHERE CalcSubjectId = {kit.SubjectId}") > 0)
            {
                places.Add(view);
            }
        }

        return places;
    }
}
