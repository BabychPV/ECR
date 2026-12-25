using Ecr.Application.Registries.Retirement;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>A month that was given back reads a field retired while it was approved: the month says so.</summary>
public sealed partial class RegistryFieldRetirementSqlTests
{
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_month_whose_formula_reads_a_retired_field_names_the_formula_and_the_field()
    {
        // Deprecated: a published version that is the newest of its template counts even when its months are approved.
        var (registry, document) = await UsedVersionAsync(TemplateVersionStatus.Deprecated, approved: true);
        await using (var db = Context())
        {
            // Allowed while the month is approved; then the month is given back.
            await Retirement(db).RetireAsync(
                registry.Code, "Area", "no longer collected", $"\"{registry.DefinitionVersion}\"", CancellationToken.None);
        }

        await using var read = Context();
        var found = await MonthReads(read, "Document.View").HandleAsync(
            document.DocumentId, document.PeriodKey.Value, year: false, CancellationToken.None);

        var item = Assert.Single(found.Items);
        Assert.Equal("Area", item.FieldName.Values["en"]);
        Assert.StartsWith("Retire ", item.RegistryName.Values["en"], StringComparison.Ordinal);
        Assert.NotEmpty(item.ReaderName);
        Assert.False(item.MayRead);
        Assert.False(found.CanBringBack);
        Assert.True(found.MonthApproved);
        Assert.Equal([document.PeriodKey.Value], item.PeriodKeys);

        // The list of a year names only months that are not approved.
        var ofYear = await MonthReads(read, "Document.View").HandleAsync(
            document.DocumentId, document.PeriodKey.Value, year: true, CancellationToken.None);
        Assert.Empty(ofYear.Items);

        var administrator = await MonthReads(
                read, "Document.View", Ecr.Application.Registries.SaveRegistryDefinitionHandler.Permission,
                Ecr.Application.Registries.PublishRegistryDefinitionHandler.Permission)
            .HandleAsync(document.DocumentId, document.PeriodKey.Value, year: false, CancellationToken.None);

        Assert.True(administrator.CanBringBack);
    }

    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_month_that_reads_no_retired_field_names_nothing()
    {
        var (_, document) = await UsedVersionAsync(TemplateVersionStatus.Published, approved: false);
        var other = await SeedRegistryAsync(entries: 0);
        await using (var db = Context())
        {
            await Retirement(db).RetireAsync(
                other.Code, "Area", "no longer collected", $"\"{other.DefinitionVersion}\"", CancellationToken.None);
        }

        await using var read = Context();
        var found = await MonthReads(read, "Document.View").HandleAsync(
            document.DocumentId, document.PeriodKey.Value, year: true, CancellationToken.None);

        Assert.Empty(found.Items);
    }
}
