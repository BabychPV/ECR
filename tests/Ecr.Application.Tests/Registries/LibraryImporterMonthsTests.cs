using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Abstractions;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// The edition of a library names an importer only for months that will still be calculated: an approved month keeps its number, whatever the
/// library is then.
/// </summary>
public sealed class LibraryImporterMonthsTests
{
    private const int Library = 1;
    private const int Importer = 2;
    private static readonly int[] ImporterVersions = [20, 21, 22];

    /// <summary>
    /// The first version of the importer reads a formula that the edition of March 2099 doesn't have; from June on a second version reads nothing.
    /// </summary>
    /// <param name="unapproved">Months not approved yet.</param>
    /// <param name="named">The first version loses a result.</param>
    [Theory]
    [InlineData("2099-02-01", false)]
    [InlineData("2099-02-01 2099-07-01", false)]
    [InlineData("2099-02-01 2099-05-01", true)]
    [InlineData("2099-03-01", true)]
    public async Task An_older_version_is_named_only_for_a_month_that_is_not_approved(string unapproved, bool named)
    {
        var faults = await FaultsAsync(unapproved, hasLaterVersion: true, new DateOnly(2099, 3, 1)).ConfigureAwait(true);

        Assert.Equal(named, faults.Any(f => f.Version.Id == 21));
    }

    /// <summary>The edition starts in the middle of a month that is not approved: the run takes the version of its last day.</summary>
    [Fact]
    public async Task An_edition_that_starts_inside_an_unapproved_month_names_the_older_version()
    {
        var faults = await FaultsAsync("2099-02-01", hasLaterVersion: true, new DateOnly(2099, 2, 15)).ConfigureAwait(true);

        Assert.Contains(faults, f => f.Version.Id == 21);
    }

    /// <summary>The newest version counts without any month: the next one will take it.</summary>
    [Fact]
    public async Task The_newest_version_is_named_without_a_month()
    {
        var faults = await FaultsAsync(string.Empty, hasLaterVersion: false, new DateOnly(2099, 3, 1)).ConfigureAwait(true);

        Assert.Contains(faults, f => f.Version.Id == 21);
    }

    /// <summary>A period can be a quarter: the first one is calculated on 31 March, with the first version of the importer and the edition of March.</summary>
    [Fact]
    public async Task An_edition_inside_an_unapproved_quarter_names_the_version_that_the_quarter_takes()
    {
        var faults = await FaultsAsync(
            "2099-01-01", new DateOnly(2099, 3, 1), 3, (21, new DateOnly(2099, 1, 1)), (22, new DateOnly(2099, 4, 1))).ConfigureAwait(true);

        Assert.Contains(faults, f => f.Version.Id == 21);
    }

    /// <summary>A month is calculated with the versions of its last day: one that starts on 15 March and ends with it is asked about.</summary>
    [Fact]
    public async Task A_version_that_starts_inside_an_unapproved_month_is_named()
    {
        var faults = await FaultsAsync(
            "2099-03-01", new DateOnly(2099, 3, 1), periodMonths: 1,
            (20, new DateOnly(2099, 1, 1)), (21, new DateOnly(2099, 3, 15)), (22, new DateOnly(2099, 4, 1))).ConfigureAwait(true);

        Assert.Contains(faults, f => f.Version.Id == 21);
    }

    /// <summary>A calculation without a document takes the version of the day of each row: the rows of 1 to 14 March use the first version.</summary>
    [Fact]
    public async Task A_version_that_ends_inside_an_unapproved_month_is_named()
    {
        var faults = await FaultsAsync(
            "2099-03-01", new DateOnly(2099, 3, 1), 1, (21, new DateOnly(2099, 1, 1)), (22, new DateOnly(2099, 3, 15))).ConfigureAwait(true);

        Assert.Contains(faults, f => f.Version.Id == 21);
    }

    private static Task<IReadOnlyList<ImporterDay>> FaultsAsync(string unapproved, bool hasLaterVersion, DateOnly edition)
        => hasLaterVersion
            ? FaultsAsync(unapproved, edition, 1, (21, new DateOnly(2099, 1, 1)), (22, new DateOnly(2099, 6, 1)))
            : FaultsAsync(unapproved, edition, 1, (21, new DateOnly(2099, 1, 1)));

    /// <summary>Version 21 of the importer reads the formula that is gone, the others read nothing.</summary>
    private static async Task<IReadOnlyList<ImporterDay>> FaultsAsync(
        string unapproved, DateOnly edition, int periodMonths, params (int Id, DateOnly From)[] importer)
    {
        List<MethodologyReaderVersion> versions =
        [
            Version(11, Library, "1.0", new DateOnly(2099, 1, 1)),
            Version(12, Library, "2.0", edition),
            .. importer.Select(v => Version(v.Id, Importer, $"{v.Id}.0", v.From)),
        ];
        List<FormulaText> formulas =
        [
            new(1, 11, "GONE", "2 + 2"), new(2, 20, "OUT", "1 + 1"), new(3, 21, "OUT", "!GONE * 2"), new(4, 22, "OUT", "1 + 1"),
        ];
        var months = unapproved.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(m => DateOnly.Parse(m, CultureInfo.InvariantCulture))
            .Select(m => new UnapprovedMonth(1, null, (m.Year * 100) + m.Month, m, m.AddMonths(periodMonths).AddDays(-1)))
            .ToList();
        var store = Substitute.For<IRegistryFieldReaderStore>();
        store.ListImporterVersionsAsync(Library, Arg.Any<CancellationToken>()).Returns(new HashSet<int> { 20, 21, 22 });
        store.ListMethodologyVersionsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>()).Returns(versions);
        store.ListUnapprovedMonthsAsync(Arg.Any<DateTime>(), Arg.Any<CancellationToken>()).Returns(months);
        store.ListImportsAsync(Arg.Any<CancellationToken>())
            .Returns(ImporterVersions.ToLookup(version => version, _ => Library));
        store.ListFormulaTextsAsync(Arg.Any<IReadOnlyCollection<int>>(), Arg.Any<CancellationToken>())
            .Returns(call => formulas.Where(f => call.Arg<IReadOnlyCollection<int>>().Contains(f.VersionId)).ToList());

        // The importers are calculated by formulas: scripts and rules are not asked for.
        var readers = new RegistryFieldReaders(store, scripts: null!, new RealFormulaEngine(), ruleCompiler: null!, Substitute.For<IClock>());
        var importers = await readers.ListImportersAsync(Library, edition, CancellationToken.None).ConfigureAwait(false);
        return await readers.FormulaFaultsAsync(importers, CancellationToken.None).ConfigureAwait(false);
    }

    private static MethodologyReaderVersion Version(int id, int methodology, string number, DateOnly from)
        => new(id, methodology, methodology == Library ? "L" : "M", number, from, IsScript: false, MayReadField: false, IsLibrary: methodology == Library);
}
