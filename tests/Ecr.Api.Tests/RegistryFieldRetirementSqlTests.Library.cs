using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Errors;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// A library reads a field of an entry its caller hands over: which registry the entry belongs to is not in the library, so the
/// read counts for every registry that has the field. Each test uses a field code of its own: the libraries stay in the database.
/// </summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_field_a_library_reads_from_an_entry_it_is_handed_is_not_retired()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        var (_, _, code) = await SeedLibraryAsync($"function note(e) = REGFIELD(e, '{field}');");

        await using var db = Context();
        var error = await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
            registry.Code, field, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));

        var refused = Assert.IsType<BusinessRuleException>(error);
        Assert.Equal("err.ECR-REG-0422.retireRead", refused.Details!["messageKey"]);
        Assert.Contains(code, (string)refused.Details["reader"]!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_library_that_reads_a_retired_field_from_an_entry_it_is_handed_is_not_published()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        await using (var db = Context())
        {
            await Retirement(db).RetireAsync(
                registry.Code, field, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        }

        var text = $"function note(e) = REGFIELD(e, '{field}');";
        var (methodologyId, versionId, _) = await SeedLibraryAsync(text);
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: true));
        Assert.Empty(compiled.Diagnostics);

        using var app = new EcrApiFactory(sql);
        await using var scope = app.Services.CreateAsyncScope();
        var materializer = scope.ServiceProvider.GetRequiredService<ScriptMaterializer>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<Ecr.Application.Ports.IUnitOfWork>();

        // As a publication does: the rows of the registries are locked inside its transaction.
        var refused = await Assert.ThrowsAsync<BusinessRuleException>(
            () => unitOfWork.ExecuteInTransactionAsync(
                ct => materializer.WriteRegistryUsesAsync(versionId, methodologyId, compiled.Script!, ct), CancellationToken.None));

        // Nobody is signed in here, so nobody is known to see the registry.
        Assert.Equal("err.ECR-REG-0422.publishReadsRetiredHidden", refused.Details!["messageKey"]);
        Assert.DoesNotContain(registry.Code, refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_script_with_space_before_the_dot_of_a_row_field_is_still_a_candidate()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var (_, versionId, _) = await SeedLibraryAsync("var a = row . Pick;", MethodologyKind.DataDriven);
        await using var db = Context();
        db.RegistryUses.Add(RegistryUse.ForMethodologyFormula(versionId, "SCRIPT", registry.Id, fieldPath: null));
        await db.SaveChangesAsync();

        var versions = await new RegistryFieldReaderStore(db).ListMethodologyVersionsAsync([registry.Id], CancellationToken.None);

        Assert.True(versions.Single(v => v.Id == versionId).MayReadField);

        // A template formula too: the parser takes the space.
        var template = await SeedDraftAsync(registry, "ROW . Pick");
        var texts = await new RegistryFieldReaderStore(db).ListTemplateReadersAsync(
            new Dictionary<int, string> { [template] = string.Empty }, CancellationToken.None);

        Assert.Contains(texts, t => t.Expression == "ROW . Pick");
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_script_stored_without_a_checksum_is_named_not_blamed_on_publications()
    {
        var (registry, field) = await SeedRegistryWithOwnFieldAsync();
        var (_, versionId, code) = await SeedLibraryAsync("function note(e) = REGFIELD(e, 'Name');");
        var hash = ScriptCompiler.Hash("function note(e) = REGFIELD(e, 'Name');");
        await using var db = Context();
        var version = db.MethodologyVersions.Where(v => v.Id == versionId);
        await version.ExecuteUpdateAsync(s => s.SetProperty(v => v.ScriptHash, (byte[]?)null));
        try
        {
            var error = await Record.ExceptionAsync(() => Retirement(db).RetireAsync(
                registry.Code, field, "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None));

            var refused = Assert.IsType<BusinessRuleException>(error);
            Assert.Equal("err.ECR-REG-0422.retireScriptNoHash", refused.Details!["messageKey"]);
            Assert.StartsWith(code, (string)refused.Details["reader"]!, StringComparison.Ordinal);
        }
        finally
        {
            // A library counts for every retirement of this database: put it back.
            await version.ExecuteUpdateAsync(s => s.SetProperty(v => v.ScriptHash, hash));
        }
    }

    private async Task<(RegistryDef Registry, string Field)> SeedRegistryWithOwnFieldAsync()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var field = "LF_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var db = Context();
        db.RegistryFieldDefs.Add(new RegistryFieldDef(registry.Id, EcrCode.Create(field), Text(field), CellDataType.String, 3));
        await db.SaveChangesAsync();
        return (registry, field);
    }

    /// <summary>A published script version of a methodology of its own.</summary>
    private async Task<(int MethodologyId, int VersionId, string Code)> SeedLibraryAsync(
        string text, MethodologyKind kind = MethodologyKind.Library)
    {
        await using var db = Context();
        var code = "RFL" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var methodology = new Methodology(EcrCode.Create(code), Text(code));
        methodology.SetKind(kind);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync();
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Now, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, TraceLevel.Off);
        version.SetScript(text, ScriptCompiler.Hash(text));
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync();
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, Now);
        await db.SaveChangesAsync();
        return (methodology.Id, version.Id, code);
    }
}
