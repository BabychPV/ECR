// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.ApprovedCause.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// F12: the mark of an approved month says what has changed: data, or a methodology with the version of the approval, the one valid now and since when.
/// </summary>
/// <remarks>
/// Mutations: the version of the approval taken from now - red in "names"; every mark counted as data - red in "names"; the versions left out of the
/// month's cause - red in "both"; no bound in <c>ApprovedReadsMark.CauseOf</c> - red in "more"; the version of the approval looked for only among what the old
/// version imported - red in "only the new version imports".
/// </remarks>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string ApprovedCause = "approved-mark-names-version";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCause)]
    public async Task A_new_version_names_the_methodology_and_both_versions_and_says_nothing_of_data()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        var reader = await MethodologyOfAsync(world, "Z");
        await PublishAgainAsync(world, reader, "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));

        var cause = await CauseAsync(world);

        Assert.False(cause.DataChanged);
        Assert.Equal(1, cause.VersionCount);
        var change = Assert.Single(cause.Versions);
        await using var db = world.Builder.CreateContext();
        var methodology = await db.Methodologies.AsNoTracking().SingleAsync(m => m.Id == reader);
        Assert.Equal((reader, methodology.Code, "1.0", "2.0"), (change.MethodologyId, change.Code, change.ApprovedVersion, change.Version));
        Assert.Equal("script", change.NameL10n.Get("en"));
        Assert.Equal((Now.AddMinutes(1), DateTimeKind.Utc), (change.PublishedAt, change.PublishedAt.Kind));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCause)]
    public async Task Changed_data_names_no_version_and_both_are_told_together()
    {
        var world = await ArrangeAsync();
        await ApproveAsync(world, 3);
        await JournalAsync(world, month: 2, "7", "11", minutes: 1);

        var data = await CauseAsync(world);
        Assert.Equal((true, 0, 0), (data.DataChanged, data.VersionCount, data.Versions.Count));

        await PublishAgainAsync(world, await MethodologyOfAsync(world, "Z"), "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(2));

        var both = await CauseAsync(world);
        Assert.True(both.DataChanged);
        Assert.Equal("2.0", Assert.Single(both.Versions).Version);
    }

    /// <summary>The methodology itself has the same version, the library it imports another one: the library is named.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCause)]
    public async Task A_new_version_of_a_library_names_the_library()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.OfTheReader);
        await ApproveAsync(world, 2);
        var reader = await MethodologyOfAsync(world, "Z");
        int library;
        await using (var db = world.Builder.CreateContext())
        {
            library = await db.MethodologyImports
                .Where(i => db.MethodologyVersions.Any(v => v.Id == i.MethodologyVersionId && v.MethodologyId == reader))
                .Select(i => i.ImportedMethodologyId)
                .SingleAsync();
        }

        await PublishAgainAsync(world, library, "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));

        Assert.Equal(library, Assert.Single((await CauseAsync(world)).Versions).MethodologyId);
    }

    /// <summary>The new version imports a library the old one did not: the library had the same version at the approval, so only the methodology is named.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", ApprovedCause)]
    public async Task A_library_that_only_the_new_version_imports_is_not_named_when_its_own_version_is_the_same()
    {
        var world = await ArrangeReadersAsync(Change.InputOfTheMonth, Library.None);
        const string text = "var Other = 1;";
        var library = await PublishLibraryAsync(world, "LN" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(), text, Compile(text, null, isLibrary: true));
        await ApproveAsync(world, 2);
        var reader = await MethodologyOfAsync(world, "Z");
        await PublishAgainAsync(world, reader, "2.0", new DateOnly(Year, 1, 15), Now.AddMinutes(1));
        await using (var db = world.Builder.CreateContext())
        {
            var version = await db.MethodologyVersions.Where(v => v.MethodologyId == reader && v.Version == "2.0").Select(v => v.Id).SingleAsync();
            db.MethodologyImports.Add(new MethodologyImport(version, library, reader));
            await db.SaveChangesAsync();
        }

        Assert.Equal(reader, Assert.Single((await CauseAsync(world)).Versions).MethodologyId);
    }

    /// <summary>Several sheets and methodologies of one month: one list by code, a methodology once, the first five and how many there are.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", ApprovedCause)]
    public void More_versions_than_are_named_are_counted()
    {
        ApprovedReadsMark.Live Mark(params int[] ids)
            => new(Period(3), Now, [.. ids.Select(i => new ApprovedVersionChange(
                i, "M" + i, new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }), "1.0", "2.0", Now))]);

        var cause = ApprovedReadsMark.CauseOf([Mark(7, 3, 1), Mark(3, 2, 6), Mark(5, 4)]);

        Assert.False(cause.DataChanged);
        Assert.Equal(7, cause.VersionCount);
        Assert.Equal(["M1", "M2", "M3", "M4", "M5"], cause.Versions.Select(v => v.Code));
        Assert.True(ApprovedReadsMark.CauseOf([Mark(1), new ApprovedReadsMark.Live(Period(3), Now)]).DataChanged);
    }

    /// <summary>
    /// Two sheets of the month approved with different versions of one methodology: both changes are told and counted. So what is counted is changes of
    /// version, not methodologies, and the words for the rest say so (<c>CalcStatusChip.test.tsx</c>).
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait("Requirement", ApprovedCause)]
    public void Two_sheets_approved_with_different_versions_of_one_methodology_are_two_changes()
    {
        ApprovedReadsMark.Live Sheet(string approvedWith)
            => new(Period(3), Now, [new ApprovedVersionChange(
                7, "M7", new LocalizedText(new Dictionary<string, string> { ["en"] = "m" }), approvedWith, "3.0", Now)]);

        var cause = ApprovedReadsMark.CauseOf([Sheet("2.0"), Sheet("1.0"), Sheet("2.0")]);

        Assert.Equal(2, cause.VersionCount);
        Assert.Equal(["1.0", "2.0"], cause.Versions.Select(v => v.ApprovedVersion));
    }

    private static async Task<ApprovedReadsCause> CauseAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var marked = Assert.Single(await new DocumentCalcStatusStore(db).ApprovedReadsChangedAsync(world.Doc.DocumentId, default));
        Assert.NotNull(marked.Cause);
        return marked.Cause;
    }
}
