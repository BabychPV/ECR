// tests/Ecr.Api.Tests/ScriptOwnerPeriodReadersRunSqlTests.MissedMonth.cs
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// fx-missed-month-looks-current: a month that reads a number of February either has the new number or is out of date.
/// </summary>
/// <remarks>
/// An edit goes the way of the product: the journal, the marks of the job of the edit, then the run of February. What the scripts read is
/// recorded as publication records it: without a record a script counts as reading anything and every mark would be set.
/// </remarks>
public sealed partial class ScriptOwnerPeriodReadersRunSqlTests
{
    private const string Missed = "fx-missed-month-looks-current";
    private const string NewNumber = "60";

    /// <summary>Why the number of February changes.</summary>
    public enum Change
    {
        /// <summary>An edit of an input that the source reads in every month: <c>row.IN[2]</c>.</summary>
        InputOfTheYear,

        /// <summary>An edit of an input that the source reads in its own month only: <c>row.IN[period.Month]</c>.</summary>
        InputOfTheMonth,

        /// <summary>No edit: a new version of the source is valid from February.</summary>
        NewVersion,
    }

    /// <summary>Which script reads through an imported library.</summary>
    public enum Library
    {
        /// <summary>None.</summary>
        None,

        /// <summary>The reader: the number of February.</summary>
        OfTheReader,

        /// <summary>The source: the edited input.</summary>
        OfTheSource,
    }

    /// <summary>The passes of the reader months are queued and never run (cancelled, or the process died).</summary>
    [Theory]
    [InlineData(Change.InputOfTheYear, Library.None)]
    [InlineData(Change.InputOfTheMonth, Library.None)]
    [InlineData(Change.NewVersion, Library.None)]
    [InlineData(Change.InputOfTheMonth, Library.OfTheReader)]
    [InlineData(Change.InputOfTheYear, Library.OfTheSource)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Missed)]
    public async Task A_month_whose_pass_was_lost_is_out_of_date(Change change, Library library)
    {
        var world = await ArrangeReadersAsync(change, library);
        await CalculateYearAsync(world);

        await using var press = await ChangeAsync(world, change);
        await press.RunAsync(world, periodKey: Period(2));

        Assert.Equal([Period(1), Period(3)], press.Passes.Select(p => p.PeriodKey!.Value).Order().ToArray());
        await NewOrOutOfDateAsync(world, "Z", 1, 2, 3);
    }

    /// <summary>All passes run, but none is queued for a month that is approved or closed.</summary>
    [Theory]
    [InlineData(Change.InputOfTheYear, 3, true)]
    [InlineData(Change.InputOfTheMonth, 3, true)]
    [InlineData(Change.InputOfTheMonth, 1, true)]
    [InlineData(Change.NewVersion, 3, true)]
    [InlineData(Change.InputOfTheYear, 3, false)]
    [InlineData(Change.InputOfTheMonth, 3, false)]
    [InlineData(Change.NewVersion, 3, false)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Missed)]
    public async Task An_approved_or_closed_month_is_out_of_date(Change change, int month, bool approved)
    {
        var world = await ArrangeReadersAsync(change, Library.None);
        await CalculateYearAsync(world);
        if (approved)
        {
            await ApproveAsync(world, month);
        }
        else
        {
            await using var db = world.Builder.CreateContext();
            var key = Period(month);
            (await db.Periods.SingleAsync(p => p.ProjectId == world.Doc.ProjectId && p.PeriodKeyValue == key))
                .AdvanceTo(PeriodState.Closed, Now);
            await db.SaveChangesAsync();
        }

        await using var press = await ChangeAsync(world, change);
        await press.RunAsync(world, periodKey: Period(2));
        await press.RunPassesAsync(world);

        await NewOrOutOfDateAsync(world, "Z", month);
    }

    /// <summary>A second script writes the number of March from the one of February, a third reads March in every month. All passes run.</summary>
    [Theory]
    [InlineData(Change.InputOfTheYear)]
    [InlineData(Change.InputOfTheMonth)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Missed)]
    public async Task A_number_over_two_months_is_new_or_out_of_date(Change change)
    {
        var world = await ArrangeReadersAsync(change, Library.None);
        await AddSecondHopAsync(world);
        await CalculateYearAsync(world, "Z2");

        await using var press = await ChangeAsync(world, change);
        await press.RunAsync(world, periodKey: Period(2));
        await press.RunPassesAsync(world);

        await NewOrOutOfDateAsync(world, "Z2", 1, 2, 3);
    }

    /// <summary>
    /// The run of February marks the months that read its new number and not February itself. Their runs take the marks away, and the marks
    /// make nobody calculate a month a second time.
    /// </summary>
    [Theory]
    [InlineData(Change.InputOfTheYear)]
    [InlineData(Change.InputOfTheMonth)]
    [InlineData(Change.NewVersion)]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", Missed)]
    public async Task A_month_that_reads_a_changed_one_is_marked_until_its_only_run(Change change)
    {
        var world = await ArrangeReadersAsync(change, Library.None);
        await CalculateYearAsync(world);
        await using var press = await ChangeAsync(world, change, keepsRuns: true);
        var before = await RunsAsync(world);

        await press.RunAsync(world, periodKey: Period(2));
        Assert.Equal([Period(1), Period(3)], await OutOfDateMonthsAsync(world));
        Assert.Equal([0, 1, 0], (await RunsAsync(world)).Zip(before, (now, then) => now - then));

        await press.RunPassesAsync(world);

        Assert.Empty(await OutOfDateMonthsAsync(world));
        Assert.Equal("Z|" + NewNumber, await ReaderValueAsync(world, 3));
        Assert.Equal([1, 1, 1], (await RunsAsync(world)).Zip(before, (now, then) => now - then));
        Assert.Empty(press.Passes);
    }

    /// <summary>How many runs January, February and March have; those that were replaced count while the harness keeps them.</summary>
    private static async Task<int[]> RunsAsync(World world)
    {
        await using var db = world.Builder.CreateContext();
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.DocumentId == world.Doc.DocumentId).Select(r => r.PeriodKey).ToListAsync();
        return [.. Enumerable.Range(1, 3).Select(month => runs.Count(p => p == Period(month)))];
    }

    // ── steps ────────────────────────────────────────────────────────────

    /// <summary>The whole year is calculated from 10 and shows 20 everywhere; nothing is out of date.</summary>
    private async Task CalculateYearAsync(World world, string output = "Z")
    {
        for (var month = 1; month <= 3; month++)
        {
            await SetInputAsync(world, month, 10m);
        }

        await using var harness = NewHarness();
        await harness.RefreshRegistryAsync();
        for (var i = 0; i < 3; i++)
        {
            await harness.RunAsync(world, periodKey: null);
            await harness.RunPassesAsync(world);
        }

        for (var month = 1; month <= 3; month++)
        {
            Assert.Equal(output + "|20", await ReaderValueAsync(world, month, output));
        }

        Assert.Empty(await OutOfDateMonthsAsync(world));
    }

    /// <summary>Changes the number of February from 20 to 60; the answer is the harness of the press that follows.</summary>
    private async Task<Harness> ChangeAsync(World world, Change change, bool keepsRuns = false)
    {
        if (change == Change.NewVersion)
        {
            await PublishNewSourceAsync(world);
        }
        else
        {
            await SetInputAsync(world, month: 2, 30m);
            await JournalAsync(world, month: 2, "10", "30", minutes: 1);
            await using var edit = new Harness(sql.ConnectionString, Now.AddMinutes(1));
            await edit.RefreshRegistryAsync();
            await edit.MarkReadersOfEditAsync(world, month: 2);
            Assert.Contains(Period(2), await OutOfDateMonthsAsync(world));
        }

        var press = new Harness(sql.ConnectionString, Now.AddMinutes(10), keepsRuns: keepsRuns);
        await press.RefreshRegistryAsync();
        return press;
    }

    private static async Task NewOrOutOfDateAsync(World world, string output, params int[] months)
    {
        var outOfDate = await OutOfDateMonthsAsync(world);
        var wrong = new List<string>();
        foreach (var month in months)
        {
            var value = await ReaderValueAsync(world, month, output);
            if (value != output + "|" + NewNumber && !outOfDate.Contains(Period(month)))
            {
                wrong.Add($"month {month} shows {value}");
            }
        }

        Assert.True(
            wrong.Count == 0,
            $"{string.Join(", ", wrong)} instead of {NewNumber} and looks current; out of date: [{string.Join(", ", outOfDate)}]");
    }

    /// <summary>The months that the document shows as out of date: by the journals and marks, and approved ones by comparison.</summary>
    private static async Task<int[]> OutOfDateMonthsAsync(World world)
        => [.. (await StaleMonthsAsync(world)).Union(await MarkedAsync(world)).Order()];

    // ── scripts ──────────────────────────────────────────────────────────

    /// <summary>The world of the class with its two scripts published anew: with the reads of the case, and recorded.</summary>
    private async Task<World> ArrangeReadersAsync(Change change, Library library)
    {
        var world = await ArrangeAsync();
        await using (var db = world.Builder.CreateContext())
        {
            await db.CalculationBindings.Where(b => b.TableDefId == world.Doc.TableDefId).ExecuteDeleteAsync();
        }

        var input = change == Change.InputOfTheMonth ? "row.IN[period.Month]" : "row.IN[2]";
        var source = await PublishRecordedAsync(world, "M02", Code("X", 2), input, " * 2", library == Library.OfTheSource);
        var reader = await PublishRecordedAsync(world, "Z", "ZRES", "row.X[2]", string.Empty, library == Library.OfTheReader);
        if (library != Library.OfTheReader)
        {
            // Publication sees the results a script reads itself, not those its library reads.
            await DependAsync(world, reader, source);
        }

        return world;
    }

    private static async Task AddSecondHopAsync(World world)
    {
        await using (var db = world.Builder.CreateContext())
        {
            db.ColumnDefs.Add(new ColumnDef(world.Doc.TableDefId, EcrCode.Create("ZRES2"), Name("ZRES2"), 100, CellDataType.Calculated));
            await db.SaveChangesAsync();
        }

        var source = await MethodologyOfAsync(world, "M02");
        var hop = await PublishRecordedAsync(world, "M03", Code("X", 3), "row.X[2]", string.Empty, library: false);
        var last = await PublishRecordedAsync(world, "Z2", "ZRES2", "row.X[3]", string.Empty, library: false);
        await DependAsync(world, hop, source);
        await DependAsync(world, last, hop);
    }

    /// <summary>Version 2.0 of the source, valid from February: three times the number.</summary>
    private static async Task PublishNewSourceAsync(World world)
    {
        await PublishVersionAsync(
            world, await MethodologyOfAsync(world, "M02"), "M02", "rows from " + world.TableCode + ";\noutput M02: kg = row.IN[2] * 6;");
    }

    /// <summary>Version 2.0 of a methodology, valid from February.</summary>
    private static async Task PublishVersionAsync(World world, int methodologyId, string outputCode, string text)
    {
        await using var db = world.Builder.CreateContext();
        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
        var version = new MethodologyVersion(methodologyId, "2.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 2, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();

        var output = new MethodologyOutput(version.Id, EcrCode.Create(outputCode), unitId, 1);
        output.SetPerSubstance(false);
        db.MethodologyOutputs.Add(output);
        await db.SaveChangesAsync();
        await RecordReadsAsync(world, version.Id, Compile(text, library: null));
    }

    private static async Task<int> MethodologyOfAsync(World world, string output)
    {
        await using var db = world.Builder.CreateContext();
        return await db.CalculationBindings
            .Where(b => b.TableDefId == world.Doc.TableDefId && b.OutputCode == output)
            .Select(b => b.MethodologyId)
            .SingleAsync();
    }

    /// <summary>Publishes one output of <paramref name="read"/>, bound to a column; with a library the library does the reading.</summary>
    private static async Task<int> PublishRecordedAsync(
        World world, string output, string columnCode, string read, string rest, bool library)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        int unitId;
        int columnId;
        await using (var db = world.Builder.CreateContext())
        {
            unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync();
            columnId = (await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == world.Doc.TableDefId).ToListAsync())
                .Single(c => c.Code == columnCode).Id;
        }

        var libraryCode = "LB" + tag;
        CompiledScript? compiledLibrary = null;
        var libraryId = 0;
        if (library)
        {
            var libraryText = "var Base = " + read + ";";
            compiledLibrary = Compile(libraryText, library: null, isLibrary: true);
            libraryId = await PublishLibraryAsync(world, libraryCode, libraryText, compiledLibrary);
        }

        var text = (library ? "import " + libraryCode + ";\n" : string.Empty)
                   + "rows from " + world.TableCode + ";\noutput " + output + ": kg = " + (library ? libraryCode + ".Base" : read) + rest + ";";
        var (methodologyId, versionId) = await PublishAsync(
            world.Builder, world.Doc, unitId, output + tag, text, output, columnId, _ => compiledLibrary);
        await RecordReadsAsync(world, versionId, Compile(text, compiledLibrary));
        if (library)
        {
            await using var db = world.Builder.CreateContext();
            db.MethodologyImports.Add(new MethodologyImport(versionId, libraryId, methodologyId));
            await db.SaveChangesAsync();
            await DependAsync(world, methodologyId, libraryId);
        }

        return methodologyId;
    }

    private static async Task<int> PublishLibraryAsync(World world, string code, string text, CompiledScript compiled)
    {
        await using var db = world.Builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create(code), Name("library"));
        methodology.SetKind(MethodologyKind.Library);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(Year, 1, 1), testsPassed: true, Now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        await RecordReadsAsync(world, version.Id, compiled);
        return methodology.Id;
    }

    private static CompiledScript Compile(string text, CompiledScript? library, bool isLibrary = false)
    {
        var result = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, isLibrary, _ => library));
        Assert.True(result.IsSuccess, string.Join("; ", result.Diagnostics.Select(d => d.Message)));
        return result.Script!;
    }

    /// <summary>Records the fields a version reads, by the rule of publication.</summary>
    private static async Task RecordReadsAsync(World world, int versionId, CompiledScript script)
    {
        await using var db = world.Builder.CreateContext();
        db.MethodologyReadFields.Add(new MethodologyReadField(versionId, MethodologyReadField.RecordedMarker, otherMonths: false));
        db.MethodologyReadFields.AddRange(
            ScriptReadFields.Of(script).Select(f => new MethodologyReadField(versionId, f.FieldCode, f.OtherMonths)));
        await db.SaveChangesAsync();
    }

    private static async Task DependAsync(World world, int reader, int source)
    {
        await using var db = world.Builder.CreateContext();
        db.MethodologyDependencies.Add(new MethodologyDependency(reader, source));
        await db.SaveChangesAsync();
    }
}
