// tests/Ecr.Infrastructure.Tests/Reporting/CalcSubjectRowViewTests.Shadow.cs
using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Reporting;

public sealed partial class CalcSubjectRowViewTests
{
    /// <summary>
    /// F198: a shadow stream (it calculates beside another stream, only to compare the numbers) is known by what it was set up as, not by the
    /// ending of its code. One whose code ends otherwise must stay out of the reports too, or its volumes are counted twice.
    /// </summary>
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

    /// <summary>
    /// F198: after the marks are filled by the old rule (migration CT02) the reports show the same rows as the text that read the ending of the
    /// code: a calculation, its shadow, and a stream with the same ending that stands alone.
    /// </summary>
    /// <remarks>Mutation: remove the question about <c>ShadowOfId</c> from one of the views - the rows of the shadow are there.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task The_mark_gives_the_same_rows_as_the_ending_of_the_code_gave()
    {
        const string mark = "s.ShadowOfId IS NULL";
        const string ending = "NOT EXISTS (SELECT 1 FROM calc.CalcSubject AS old WHERE s.Code = old.Code + N'_PI')";

        // Three streams with the same rows and results; every arrangement has a tag of its own.
        var compared = (await ArrangeAsync(withMethodology: true)).SubjectId;
        var shadow = (await new CalcSubjectRowViewTests(sql, output).ArrangeAsync(withMethodology: true)).SubjectId;
        var alone = (await new CalcSubjectRowViewTests(sql, output).ArrangeAsync(withMethodology: true)).SubjectId;
        await ExecAsync($"""
            UPDATE calc.CalcSubject SET Code = N'SAME_{_tag}' WHERE Id = {compared};
            UPDATE calc.CalcSubject SET Code = N'SAME_{_tag}_PI', ShadowOfId = {compared} WHERE Id = {shadow};
            UPDATE calc.CalcSubject SET Code = N'ALONE_{_tag}_PI' WHERE Id = {alone};
            """);
        var streams = $"CalcSubjectId IN ({compared}, {shadow}, {alone})";
        foreach (var (view, rows) in new[] { ("rpt.v_CalcSubjectRow", 12), ("rpt.v_FlaringResults", 2) })
        {
            var text = await DefinitionAsync(view);
            Assert.Equal(2, text.Split(mark).Length);
            var at = text.IndexOf(view, StringComparison.Ordinal);
            var old = $"rpt.[old_{view[4..]}_{_tag}]";
            await ExecAsync((text[..at] + old + text[(at + view.Length)..]).Replace(mark, ending, StringComparison.Ordinal));
            try
            {
                Assert.Equal((rows, rows), (
                    await CountAsync($"SELECT COUNT(*) FROM {old} WHERE {streams}"), await CountAsync($"SELECT COUNT(*) FROM {view} WHERE {streams}")));
                Assert.Equal(0, await CountAsync($"""
                    SELECT COUNT(*) FROM ((SELECT * FROM {view} WHERE {streams} EXCEPT SELECT * FROM {old} WHERE {streams})
                                          UNION ALL
                                          (SELECT * FROM {old} WHERE {streams} EXCEPT SELECT * FROM {view} WHERE {streams})) AS d
                    """));
                Assert.Equal(0, await CountAsync($"SELECT COUNT(*) FROM {view} WHERE CalcSubjectId = {shadow}"));
            }
            finally
            {
                await ExecAsync($"DROP VIEW IF EXISTS {old};");
            }
        }

        foreach (var id in new[] { compared, shadow, alone })
        {
            await GenerateAsync(id);
        }

        Assert.Equal(
            (true, false, true),
            (await ViewExistsAsync($"cs_SAME_{_tag}"), await ViewExistsAsync($"cs_SAME_{_tag}_PI"), await ViewExistsAsync($"cs_ALONE_{_tag}_PI")));
    }

    /// <summary>F198: a stream is not its own shadow, and a shadow has no shadow, whichever of the two is saved last.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "CALC-PI-AC-4")]
    public async Task A_stream_is_not_its_own_shadow_and_a_shadow_has_no_shadow()
    {
        var first = (await ArrangeAsync(withMethodology: true)).SubjectId;
        await using var db = Context();
        var author = Substitute.For<ICurrentUser>();
        author.UserId.Returns(1);
        author.CorrelationId.Returns("shadow-test");
        var store = new CalcSubjectStreamAdminStore(
            db, new CalcSubjectSyncStore(db, new CalcSubjectStore(db, null!)), new AuditWriter(db), author, new SystemClock());
        var stream = (await store.LoadAsync(first, default))!;
        Task<int> SaveNewAsync(string name, int? shadowOf)
            => store.SaveAsync(null, stream with { Id = null, Code = $"{name}_{_tag}", ShadowOfId = shadowOf }, default);

        async Task RefusedAsync(string key, Func<Task> save)
        {
            var refused = await Assert.ThrowsAsync<BusinessRuleException>(save);
            Assert.Equal((key, "shadowOfId"), (refused.Details!["messageKey"], refused.Details["field"]));
        }

        var shadow = await SaveNewAsync("CHECK", first);
        var ordinary = await SaveNewAsync("ORDINARY", null);
        var saved = (await store.LoadAsync(shadow, default))!;
        Assert.Equal((first, stream.Code), (saved.ShadowOfId, saved.ShadowOfCode));

        await RefusedAsync(CalcSubjectStreamService.ShadowOfItselfKey, () => store.SaveAsync(first, stream with { ShadowOfId = first }, default));
        await RefusedAsync(CalcSubjectStreamService.ShadowOfShadowKey, () => SaveNewAsync("SECOND", shadow));
        await RefusedAsync(CalcSubjectStreamService.ShadowHasShadowKey, () => store.SaveAsync(first, stream with { ShadowOfId = ordinary }, default));
        await RefusedAsync(CalcSubjectStreamService.ShadowBaseMissingKey, () => SaveNewAsync("LOST", int.MaxValue));
        Assert.Null((await store.LoadAsync(first, default))!.ShadowOfId);

        // The mark is taken off as it was put on; the database itself refuses a stream that is its own shadow.
        await store.SaveAsync(shadow, saved with { ShadowOfId = null }, default);
        Assert.Null((await store.LoadAsync(shadow, default))!.ShadowOfId);
        await Assert.ThrowsAnyAsync<Exception>(() => ExecAsync($"UPDATE calc.CalcSubject SET ShadowOfId = Id WHERE Id = {shadow};"));
    }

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
            await ExecAsync($"UPDATE calc.CalcSubject SET ShadowOfId = {baseId} WHERE Id = {kit.SubjectId};");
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
