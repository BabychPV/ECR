// tests/Ecr.Infrastructure.Tests/Persistence/RegistryUseCompletionBackfillTests.NewReference.cs
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A registry gets a field that refers to another registry after a script that works its path out was published.</summary>
/// <remarks>The uses decide which results a change of a registry marks as out of date (<c>StaleResultsQuery</c>).</remarks>
public sealed partial class RegistryUseCompletionBackfillTests
{
    /// <summary>
    /// The script can go through the new field, so the registry behind it, and the one that refers to in turn, become its uses, also for
    /// whoever imports the script. A path written in the text cannot name a field that was not there, and a script that does not read the
    /// changed registry reads nothing new.
    /// </summary>
    [Fact]
    public async Task Reference_added_later_is_a_use_of_the_scripts_that_work_their_path_out()
    {
        var read = await RegistryAsync("NA");
        var behind = await RegistryAsync("NB");
        var further = await RegistryAsync("NC");
        var other = await RegistryAsync("ND");
        await ReferAsync("FURTHER", behind, further);

        var entry = $"REGFIND('{read.Code}', 'K')";
        var working = await ScriptAsync("NW", $"REGFIELD({entry}, 'NAME' + part)");
        var importer = await ScriptAsync("NI", "1", imports: working);
        var written = await ScriptAsync("NT", $"REGFIELD({entry}, 'NAME')");
        var elsewhere = await ScriptAsync("NE", $"REGFIELD(REGFIND('{other.Code}', 'K'), part)");
        await using (var db = _builder.CreateContext())
        {
            db.RegistryUses.AddRange(
                RegistryUse.ForMethodologyFormula(working, "SCRIPT", read.Id, fieldPath: null),
                RegistryUse.ForMethodologyFormula(importer, RegistryReadReasons.Library, read.Id, fieldPath: null),
                RegistryUse.ForMethodologyFormula(written, "SCRIPT", read.Id, fieldPath: null),
                RegistryUse.ForMethodologyFormula(elsewhere, "SCRIPT", other.Id, fieldPath: null));
            await db.SaveChangesAsync();
        }

        await ReferAsync("BEHIND", read, behind);
        await ReferAsync("AGAIN", read, behind);

        int[] all = [read.Id, behind.Id, further.Id];
        Assert.Equal(all.Order(), (await UsesAsync(0, working)).Select(u => u.Registry).Order());
        Assert.Equal(all.Order(), (await UsesAsync(0, importer)).Select(u => u.Registry).Order());
        Assert.All(
            (await UsesAsync(0, working)).Where(u => u.Registry != read.Id),
            u => Assert.Equal(RegistryReadReasons.ThroughRegistry, u.Code));
        Assert.Equal(read.Id, Assert.Single(await UsesAsync(0, written)).Registry);
        Assert.Equal(other.Id, Assert.Single(await UsesAsync(0, elsewhere)).Registry);
    }

    /// <summary>The same for a formula of a methodology and a formula of a template.</summary>
    [Fact]
    public async Task Reference_added_later_is_a_use_of_the_formulas_that_work_their_path_out()
    {
        var document = await _builder.BuildAsync();
        var read = await RegistryAsync("PA");
        var behind = await RegistryAsync("PB");
        var expression = $"REGFIELD(REGFIND('{read.Code}', 'K'), IF(1 = 1, 'NAME', 'RATE'))";
        var methodology = await MethodologyAsync("PM", expression, document: null);
        var formula = await FormulaAsync(document, expression);
        await using (var db = _builder.CreateContext())
        {
            db.RegistryUses.AddRange(
                RegistryUse.ForMethodologyFormula(methodology, "F1", read.Id, fieldPath: null),
                RegistryUse.ForTemplateFormula(formula, read.Id, fieldPath: null));
            await db.SaveChangesAsync();
        }

        await ReferAsync("BEHIND", read, behind);

        int[] all = [read.Id, behind.Id];
        Assert.Equal(all.Order(), (await UsesAsync(0, methodology)).Select(u => u.Registry).Order());
        Assert.Equal(all.Order(), (await UsesAsync(formula, 0)).Select(u => u.Registry).Order());
    }

    /// <summary>Saves a reference field the way the registry screen does.</summary>
    private async Task ReferAsync(string code, RegistryDef from, RegistryDef to)
    {
        await using var db = _builder.CreateContext();
        var field = new RegistryFieldDef(from.Id, EcrCode.Create(code), Text(code), CellDataType.Lookup, 50 + code.Length);
        field.PointTo(to.Id);
        db.RegistryFieldDefs.Add(field);
        await new UnitOfWork(db).SaveChangesAsync(CancellationToken.None);
    }
}
