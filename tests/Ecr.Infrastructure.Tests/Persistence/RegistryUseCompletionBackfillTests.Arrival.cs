using Ecr.Application.Calculations.RegistryReads;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>A registry is created after a script that names it was published.</summary>
public sealed partial class RegistryUseCompletionBackfillTests
{
    /// <summary>
    /// The creation records the use, also for whoever imports the script; a draft, a script that names another registry with a longer code and
    /// a second save add nothing.
    /// </summary>
    /// <remarks>Mutation: drop the call from <c>UnitOfWork</c> - red.</remarks>
    [Fact]
    public async Task Registry_created_later_is_a_use_of_the_scripts_that_name_it()
    {
        var code = $"RC{_tag}L";
        var naming = await ScriptAsync("S", $"REGCOUNT('{code.ToLowerInvariant()}')");
        var importer = await ScriptAsync("I", "1", imports: naming);
        var longer = await ScriptAsync("O", $"REGCOUNT('{code}2')");
        var draft = await ScriptAsync("D", $"REGCOUNT('{code}')", publish: false);

        await using var db = _builder.CreateContext();
        var registry = new RegistryDef(EcrCode.Create(code), Text("Registry"), isTemporal: false);
        db.RegistryDefs.Add(registry);
        var uow = new UnitOfWork(db);
        await uow.SaveChangesAsync(CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);

        var own = Assert.Single(await UsesAsync(0, naming));
        Assert.Equal((registry.Id, RegistryReadReasons.NamedEarlier), (own.Registry, own.Code));
        var through = Assert.Single(await UsesAsync(0, importer));
        Assert.Equal((registry.Id, RegistryReadReasons.Library), (through.Registry, through.Code));
        Assert.Empty(await UsesAsync(0, longer));
        Assert.Empty(await UsesAsync(0, draft));
    }

    /// <summary>A script version as an earlier publication left it: no uses are recorded.</summary>
    private async Task<int> ScriptAsync(string suffix, string expression, bool publish = true, int? imports = null)
    {
        await using var db = _builder.CreateContext();
        var methodology = new Methodology(EcrCode.Create($"MA{_tag}{suffix}"), Text("m"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(
            methodology.Id, "1.0", CalculationLevel.Configuration, 1, DateTime.UtcNow, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        var text = $"var x = {expression};";
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        if (imports is { } other)
        {
            var imported = await db.MethodologyVersions.Where(v => v.Id == other).Select(v => v.MethodologyId).SingleAsync();
            db.MethodologyImports.Add(new MethodologyImport(version.Id, imported, methodology.Id));
            await db.SaveChangesAsync();
        }

        if (publish)
        {
            version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        return version.Id;
    }
}
