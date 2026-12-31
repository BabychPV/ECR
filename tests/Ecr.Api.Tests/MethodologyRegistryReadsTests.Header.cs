using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>F400, portion 7: an entry chosen in the header of the document is read by a script, and its registries are recorded.</summary>
public sealed partial class MethodologyRegistryReadsTests
{
    [Fact]
    [Trait("Requirement", "F400-7")]
    public async Task An_entry_of_the_header_is_read_and_recorded()
    {
        var w = await ArrangeAsync(MethodologyEngine.Script);
        await using var provider = Provider(w);
        await using (var db = w.Builder.CreateContext())
        {
            var part = await db.RegistryDefs.SingleAsync(r => r.Code == w.Code("PART"));
            var piece = new HeaderFieldDef(w.TemplateVersionId, EcrCode.Create("PIECE"), Name("piece"), 1, CellDataType.Lookup);
            piece.SetLookup(part.Id);
            db.HeaderFieldDefs.Add(piece);
            await db.SaveChangesAsync();

            await using var scope = provider.CreateAsyncScope();
            var entry = await db.RegistryEntries.Where(e => e.RegistryDefId == part.Id).Select(e => e.Id).SingleAsync();
            await scope.ServiceProvider.GetRequiredService<IDocumentHeaderStore>().SaveValuesAsync(
                w.Document.DocumentId,
                new Dictionary<int, DocumentHeaderValueData> { [piece.Id] = new() { ValueRegistryEntryId = entry } },
                default);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync(default);
        }

        var versionId = await PublishScriptAsync(
            provider, w, $"rows from {w.TableCode};\noutput OUT : kg = REGFIELD(header.PIECE, \"OWNER.FACTOR\");");

        await CalculateAsync(provider, w, versionId);
        await AssertRecordedAsync(w, versionId, "entry of the header", "PART,FUEL");
        await using (var scope = provider.CreateAsyncScope())
        {
            var field = Assert.Single(await scope.ServiceProvider.GetRequiredService<ICalculationBindingStore>()
                .ListHeaderLookupsAsync(w.MethodologyId, [], default));
            Assert.Equal(
                (TemplateRegistryUses.HeaderColumnCode("PIECE"), w.Code("PART")), (field.Code, field.RegistryCode));
        }
    }
}
