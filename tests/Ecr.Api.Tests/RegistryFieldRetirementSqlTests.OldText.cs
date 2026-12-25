using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Api.Tests;

public sealed partial class RegistryFieldRetirementSqlTests
{
    /// <summary>
    /// F95c: a published version holds a text that is refused today (<c>[Period:-1].Days</c>, the only one of a template) and reads another field of the same
    /// registry. Nobody reads <c>Area</c>, so it is retired.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "F95c")]
    public async Task A_formula_whose_text_is_refused_today_does_not_stop_the_retirement_of_a_field_it_does_not_read()
    {
        var registry = await SeedRegistryAsync(entries: 0);
        var versionId = await SeedDraftAsync(registry, "IF(REGFIELD([Pick], 'Name') = 'x', 1, 2) * [Period:-1].Days");
        await using (var db = Context())
        {
            await SetStatusAsync(db, versionId, TemplateVersionStatus.Published, Now);
        }

        Assert.Null(await TryRetireAsync(registry));
    }
}
