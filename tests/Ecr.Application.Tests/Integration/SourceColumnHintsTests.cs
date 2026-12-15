using Ecr.Application.Common;
using Ecr.Application.Integration;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// no-hardcode-sources AC-1 (людина 14.12): імена колонок, за якими майстер підказує ключ і ролі, — з конфігурації
/// (<c>Integration:SourceColumnHints:*</c>), а не з коду. Джерело з іншими іменами колонок працює без зміни коду.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально, не в коміті): (1) у <c>SourceObjectCatalogHandler.ColumnsAsync</c> передати
/// <c>SourceColumnHints.Default</c> замість налаштованих підказок → <c>Інші_імена_колонок_з_налаштування_дають_ключ_і_ролі</c>
/// червоний; (2) у <c>PreviewAsync</c> те саме для сортування → <c>Перегляд_сортує_за_налаштованою_колонкою_початку</c>
/// червоний; (3) у <c>SourceColumnHints.From</c> ігнорувати прочитане значення → <c>Підказки_читаються_з_ключів_через_кому</c>
/// червоний.
/// </remarks>
[Collection(SourceReadCeilingCollection.Name)]
public sealed class SourceColumnHintsTests
{
    private const int Actor = 11;
    private const int SourceId = 7;
    private const string View = "Synthetic_Events_V";

    /// <summary>Синтетична вʼюха: жодне ім'я не збігається з типовими (ID/StartTime/EndTime/Modified).</summary>
    private static readonly SourceObjectColumn[] Columns =
    [
        new("RecordKey", "Guid", false, 1),
        new("OpenedAt", "DateTime", false, 2),
        new("ClosedAt", "DateTime", true, 3),
        new("TouchedAt", "DateTime", false, 4),
        new("Amount", "Double", true, 5),
    ];

    private static readonly SourceColumnHints Custom = SourceColumnHints.From(key => key switch
    {
        SourceColumnHints.KeyKey => "RecordKey",
        SourceColumnHints.StartKey => "OpenedAt",
        SourceColumnHints.EndKey => "ClosedAt",
        SourceColumnHints.ChangedAtKey => "TouchedAt",
        _ => null,
    });

    private readonly IDataSourceStore _store = Substitute.For<IDataSourceStore>();
    private readonly ISourceObjectCatalog _catalog = Substitute.For<ISourceObjectCatalog>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly SourceReadGate _gate = new();

    public SourceColumnHintsTests()
    {
        _user.UserId.Returns(Actor);
        _access.BuildProfileAsync(Actor, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = Actor }.Permission("Integration.Manage").Build());
        _catalog.Transport.Returns(ExternalTransport.PiSqlClient);
        var source = new DataSource(
            EcrCode.Create("SYN_PI"), new LocalizedText(new Dictionary<string, string> { ["en"] = "Synthetic" }),
            ExternalTransport.PiSqlClient, "Driver={PI SQL Client};AF Server=pi.example;AF Database=Synthetic", "DataSource.SYN_PI");
        typeof(Entity<int>).GetProperty("Id")!.SetValue(source, SourceId);
        _store.FindAsync(SourceId, Arg.Any<CancellationToken>()).Returns(source);
        _catalog.ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, Arg.Any<CancellationToken>()).Returns(Columns);
        _catalog.PreviewAsync(SourceId, Arg.Any<SourcePreviewQuery>(), Arg.Any<CancellationToken>())
            .Returns(new SourcePreview([new("RecordKey", "Guid"), new("OpenedAt", "DateTime")], [], false));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public async Task Інші_імена_колонок_з_налаштування_дають_ключ_і_ролі()
    {
        var roles = (await Handler(Custom).ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default))
            .ToDictionary(c => c.Name, c => c.SuggestedRole);

        Assert.Equal(SourceColumnRole.Key, roles["RecordKey"]);
        Assert.Equal(SourceColumnRole.Start, roles["OpenedAt"]);
        Assert.Equal(SourceColumnRole.End, roles["ClosedAt"]);
        Assert.Equal(SourceColumnRole.ChangedAt, roles["TouchedAt"]);
        Assert.Equal(SourceColumnRole.Value, roles["Amount"]);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public async Task Без_налаштування_типові_імена_не_вгадують_чужих_колонок()
    {
        var roles = (await Handler(null).ColumnsAsync(SourceId, SourceCatalogKinds.TemplateView, View, default))
            .ToDictionary(c => c.Name, c => c.SuggestedRole);

        Assert.DoesNotContain(SourceColumnRole.Key, roles.Values);
        Assert.DoesNotContain(SourceColumnRole.Start, roles.Values);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public async Task Перегляд_сортує_за_налаштованою_колонкою_початку()
    {
        await Handler(Custom).PreviewAsync(SourceId, new SourceObjectPreviewRequest(View, null, null, null, null), default);

        await _catalog.Received(1).PreviewAsync(
            SourceId, Arg.Is<SourcePreviewQuery>(q => q.OrderDescColumn == "OpenedAt"), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait("Acceptance", "AC-1")]
    public void Підказки_читаються_з_ключів_через_кому()
    {
        var hints = SourceColumnHints.From(key => key == SourceColumnHints.KeyKey ? " RowNo , RecordKey,rowno " : null);

        Assert.Equal(["RowNo", "RecordKey"], hints.Key);
        Assert.Equal(SourceColumnHints.Default.Start, hints.Start);

        // Порядок — пріоритет: перший наявний кандидат стає ключем, другий — «не читати».
        var roles = SourceObjectCatalogHandler.SuggestRoles([("RecordKey", "Guid"), ("RowNo", "Int64")], hints);
        Assert.Equal(SourceColumnRole.Key, roles["RowNo"]);
        Assert.False(roles.ContainsKey("RecordKey"));
    }

    private SourceObjectCatalogHandler Handler(SourceColumnHints? hints)
        => new(_store, [_catalog], new SourceCatalogPolicy(TimeSpan.FromSeconds(10)), _access, _user, _gate, hints);
}
