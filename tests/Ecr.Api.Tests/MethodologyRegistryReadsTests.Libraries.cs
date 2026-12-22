using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A library version published after its importers: they read what it reads, although nobody publishes them again.</summary>
public sealed partial class MethodologyRegistryReadsTests
{
    /// <summary>
    /// The importer gets the use at once, but its month becomes out of date only if the registry changed after the run of that month.
    /// </summary>
    [Theory]
    [InlineData("REGFIELD(REGFIND('{FUEL}', 'F1'), 'FACTOR')", false)]
    [InlineData("REGFIELD(REGFIND('{FUEL}', 'F1'), 'FACTOR')", true)]
    [InlineData("REGFIELD(@FUEL, 'FACTOR')", false)]
    [InlineData("REGFIELD(@FUEL, 'FACTOR')", true)]
    [InlineData("REGFIELD(@FUEL, 'GROUP.WEIGHT')", true)]
    public async Task Later_library_version_is_recorded_for_its_importers(string expression, bool changedAfterRun)
    {
        var w = await ArrangeAsync(MethodologyEngine.Formulas, "!LIBF * 1", "1");
        await using var provider = Provider(w);
        await PublishFormulasAsync(provider, w.VersionId);
        Assert.Empty(await RecordedAsync(w, w.VersionId));
        var calculated = await ResultAsync(w);
        await using (var db = w.Builder.CreateContext())
        {
            var fuel = w.Code("FUEL");
            (await db.RegistryDefs.SingleAsync(r => r.Code == fuel)).MarkDataChanged(calculated.AddMinutes(changedAfterRun ? 1 : -1));
            await db.SaveChangesAsync();
        }

        int library;
        await using (var db = w.Builder.CreateContext())
        {
            (_, library) = await VersionAsync(
                db, "ML" + w.Tag, MethodologyEngine.Formulas, MethodologyKind.Library, "LIBF", Text(expression, w.Tag), w.LibraryId, From.AddMonths(1));
        }

        Assert.False(await StaleAsync(w));
        await PublishFormulasAsync(provider, library);

        // An entry of the caller can belong to every registry its run loads: FUEL refers to GROUP.
        Assert.Equal(
            expression.Contains('@', StringComparison.Ordinal) ? [w.Code("FUEL"), w.Code("GROUP")] : [w.Code("FUEL")],
            (await RecordedAsync(w, w.VersionId)).Order(StringComparer.Ordinal));
        Assert.Equal(changedAfterRun, await StaleAsync(w));

        // The same publication again adds nothing.
        await PublishFormulasAsync(provider, library);
        var recorded = await RecordedAsync(w, w.VersionId);
        await using var check = w.Builder.CreateContext();
        Assert.Equal(recorded.Count, await check.RegistryUses.CountAsync(u => u.SourceKind == 1 && u.SourceId == w.VersionId));
    }

    /// <summary>A current result of the importer for the document month; returns the start of its run.</summary>
    private static async Task<DateTime> ResultAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        var started = await db.Database.SqlQuery<DateTime>($"SELECT CAST(SYSUTCDATETIME() AS datetime2(3)) AS Value").SingleAsync();
        started = DateTime.SpecifyKind(started, DateTimeKind.Utc);
        var run = new CalculationRun(w.Document.ProjectId, w.Document.PeriodKey.Value, null, started, w.Document.DocumentId);
        run.Complete("Succeeded", started, null, null);
        run.MakeCurrent();
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync();
        await new CalculationResultStore(db, new TestClock(started)).WriteResultsAsync(
            run.Id,
            [new CalculationOutput(w.Document.DocumentId, "R1", [new CalculationOutputValue(w.VersionId, null, "OUT", 1m, await KgAsync(db))], [])],
            default);
        await db.SaveChangesAsync();
        return started;
    }

    private static async Task<bool> StaleAsync(World w)
    {
        await using var db = w.Builder.CreateContext();
        return (await new MethodologyStore(db).GetCalculationFreshnessAsync(w.Document.DocumentId, w.Document.PeriodKey.Value, null, default)).IsStale;
    }
}
