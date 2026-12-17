using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.External;

/// <summary>
/// ✎ all1217-pi-data-flow: ID елемента сутності йде в читання (вікно рядка, поточні значення) лише для шляху, що адресує
/// САМЕ її елемент, і лише коли ID визначено; інакше — читання за іменем.
/// </summary>
/// <remarks>Мутації: без перевірки елемента шляху / без перевірки стану Resolved — червоніє тут.</remarks>
public sealed class SourceEntityElementIdTests
{
    private const string Id = "6f1c0e9a-0000-4000-8000-00000000000a";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Визначений_ID_іде_для_шляху_свого_елемента()
    {
        var entity = new SourceEntity(5, "1300-EDV-001", RegistrySourceKind.External);
        entity.SetElementId(Id);

        Assert.Equal(Id, entity.ElementIdFor("1300-EDV-001|Flow"));
        Assert.Equal(Id, entity.ElementIdFor("1300-edv-001|Flow"));
        Assert.Null(entity.ElementIdFor("1300-EDV-002|Flow"));
        Assert.Null(entity.ElementIdFor("tag.total"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Невизначений_чи_неоднозначний_ID_не_йде_читання_за_іменем()
    {
        var unresolved = new SourceEntity(5, "1300-EDV-001", RegistrySourceKind.External);
        Assert.Null(unresolved.ElementIdFor("1300-EDV-001|Flow"));

        var ambiguous = new SourceEntity(5, "1300-EDV-001", RegistrySourceKind.External);
        ambiguous.SetElementId(Id);
        ambiguous.MarkElementIdAmbiguous();
        Assert.Null(ambiguous.ElementIdFor("1300-EDV-001|Flow"));
    }
}
