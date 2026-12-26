using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The number of an approved month was made by the version that was valid for the month then. When another version is valid for it now, of the
/// methodology or of a library it imports, the month is marked: today it would be calculated by that one.
/// </summary>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedVersions = "approved-registry-or-version-changed";

    /// <summary>February is approved; version 2.0 is published some milliseconds after it and is valid from a day.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(1, 1, 15, true)]
    [InlineData(1, 2, 28, true)]
    [InlineData(1, 3, 1, false)]
    [InlineData(0, 1, 15, false)]
    [InlineData(-1, 1, 15, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedVersions)]
    public async Task A_version_published_after_the_approval_marks_the_month_only_if_it_is_valid_for_it(
        int milliseconds, int month, int day, bool marked)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await ApproveAsync(world, 2);
        Assert.Empty(await MarkedAsync(world));

        await PublishAgainAsync(world, await MethodologyOfAsync(world, "Z"), "2.0", new DateOnly(Year, month, day), Now.AddMilliseconds(milliseconds));

        Assert.Equal(marked ? [Period(2)] : [], await MarkedAsync(world));
    }

    /// <summary>A correction of the past is published, but at the end of February a later version is valid, as it was at the approval.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedVersions)]
    public async Task A_new_version_marks_nothing_while_another_one_stays_valid_at_the_end_of_the_month()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        var reader = await MethodologyOfAsync(world, "Z");
        await PublishAgainAsync(world, reader, "3.0", new DateOnly(Year, 2, 1), Now.AddMinutes(-1));
        await ApproveAsync(world, 1);
        await ApproveAsync(world, 2);

        await PublishAgainAsync(world, reader, "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));

        // January is calculated by version 2.0 now, February by 3.0 as before.
        Assert.Equal([Period(1)], await MarkedAsync(world));
    }

    /// <summary>The methodology did not change, the library it imports did.</summary>
    [Theory(Skip = "TEMP")]
    [InlineData(true)]
    [InlineData(false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedVersions)]
    public async Task A_new_version_of_a_library_marks_the_month_if_it_is_imported(bool imported)
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.OfTheReader);
        await ApproveAsync(world, 2);
        var reader = await MethodologyOfAsync(world, "Z");
        int library;
        if (imported)
        {
            await using var db = world.Builder.CreateContext();
            library = await db.MethodologyImports
                .Where(i => db.MethodologyVersions.Any(v => v.Id == i.MethodologyVersionId && v.MethodologyId == reader))
                .Select(i => i.ImportedMethodologyId)
                .SingleAsync();
        }
        else
        {
            const string text = "var Other = 1;";
            library = await PublishLibraryAsync(world, "LN" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), text, Compile(text, null, isLibrary: true));
        }

        await PublishAgainAsync(world, library, "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));

        Assert.Equal(imported ? [Period(2)] : [], await MarkedAsync(world));
    }

    /// <summary>In a year sheet the column of February holds the number of February: a new version of its methodology says nothing of January.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedVersions)]
    public async Task A_new_version_for_the_column_of_a_month_marks_only_that_month()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await ApproveAsync(world, 1);
        await ApproveAsync(world, 2);

        // Valid for January too: only the month of the column keeps January out.
        await PublishAgainAsync(world, await MethodologyOfAsync(world, "M02"), "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));

        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>A kept answer is made again when a version is published; a month approved again stands for the version of the newest approval.</summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedVersions)]
    public async Task A_month_approved_again_stands_for_the_version_of_the_newest_approval()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        var reader = await MethodologyOfAsync(world, "Z");
        await ApproveAsync(world, 2);
        using var cache = new CountingCache();
        Assert.Empty(await MarkedAsync(world, cache));

        await PublishAgainAsync(world, reader, "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));
        Assert.Equal([Period(2)], await MarkedAsync(world, cache));

        await ReturnAsync(world, Now.AddMinutes(2));
        await ApproveAgainAsync(world, Now.AddMinutes(3));
        Assert.Empty(await MarkedAsync(world, cache));

        await PublishAgainAsync(world, reader, "3.0", new DateOnly(Year, 1, 16), Now.AddMinutes(4));
        Assert.Equal([Period(2)], await MarkedAsync(world, cache));
    }

    /// <summary>
    /// February is approved, with the confirmation, although it was never calculated: nobody knows which version its numbers would be of, but none from
    /// before the document. What comes after its creation counts.
    /// </summary>
    [Fact(Skip = "TEMP")]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedVersions)]
    public async Task An_approval_that_was_never_calculated_stands_for_the_creation_of_the_document()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        await using (var db = world.Builder.CreateContext())
        {
            await db.Documents.Where(d => d.Id == world.Doc.DocumentId).ExecuteUpdateAsync(x => x.SetProperty(d => d.CreatedAt, Now.AddMinutes(1)));
        }

        await ApproveWithOldNumbersAsync(world, 2, Now.AddMinutes(10), calculatedAt: null);
        Assert.Empty(await MarkedAsync(world));

        await PublishAgainAsync(world, await MethodologyOfAsync(world, "Z"), "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(5));
        Assert.Equal([Period(2)], await MarkedAsync(world));
    }

    /// <summary>
    /// One more version of a methodology with the text and the imports of the first one, valid from a day. No two versions start on one day, and the
    /// first starts on 1 January; a month is calculated with the version that is valid on its last day.
    /// </summary>
    private static async Task PublishAgainAsync(World world, int methodologyId, string number, DateOnly from, DateTime publishedAt)
    {
        await using var db = world.Builder.CreateContext();
        var first = await db.MethodologyVersions.AsNoTracking().SingleAsync(v => v.MethodologyId == methodologyId && v.Version == "1.0");
        var version = new MethodologyVersion(methodologyId, number, CalculationLevel.Configuration, 1, publishedAt, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(first.ScriptText!, ScriptCompiler.Hash(first.ScriptText!));
        version.Publish(2, "test", from, testsPassed: true, publishedAt);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        foreach (var imported in await db.MethodologyImports.AsNoTracking()
                     .Where(i => i.MethodologyVersionId == first.Id).Select(i => i.ImportedMethodologyId).ToListAsync())
        {
            db.MethodologyImports.Add(new MethodologyImport(version.Id, imported, methodologyId));
        }

        // What publication records of the script: the fields the first version reads.
        foreach (var read in await db.MethodologyReadFields.AsNoTracking().Where(f => f.MethodologyVersionId == first.Id).ToListAsync())
        {
            db.MethodologyReadFields.Add(new MethodologyReadField(version.Id, read.FieldCode, read.OtherMonths));
        }

        await db.SaveChangesAsync();
    }
}
