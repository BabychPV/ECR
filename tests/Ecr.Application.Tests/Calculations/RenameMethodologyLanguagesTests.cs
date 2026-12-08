// tests/Ecr.Application.Tests/Calculations/RenameMethodologyLanguagesTests.cs
using Ecr.Application.Calculations;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using NSubstitute;
using Xunit;

namespace Ecr.Application.Tests.Calculations;

/// <summary>
/// ms-rename-lows (AC-1): перейменування пише назву мовами РЕЄСТРУ (<c>sys_ecr.Language</c>, D-95), а не зашитими en/ru/kz.
/// ⛔ Мутація: у <c>RenameMethodologyHandler</c> передати <c>Methodology.NameLanguages</c> замість мов реєстру — червоний перший тест.
/// </summary>
public sealed class RenameMethodologyLanguagesTests
{
    private const int MethodologyId = 7;
    private const int UserId = 9;

    private readonly IMethodologyDraftStore _drafts = Substitute.For<IMethodologyDraftStore>();
    private readonly IUnitOfWork _uow = Substitute.For<IUnitOfWork>();
    private readonly IAuditWriter _audit = Substitute.For<IAuditWriter>();
    private readonly IAccessDecisionService _access = Substitute.For<IAccessDecisionService>();
    private readonly ICurrentUser _user = Substitute.For<ICurrentUser>();
    private readonly IClock _clock = Substitute.For<IClock>();
    private readonly IUiStringCatalog _catalog = Substitute.For<IUiStringCatalog>();
    private readonly Methodology _methodology = new(
        EcrCode.Create("RNL1"),
        new LocalizedText(new Dictionary<string, string> { ["en"] = "Initial" }));

    public RenameMethodologyLanguagesTests()
    {
        _user.UserId.Returns(UserId);
        _access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = UserId }.Permission(RenameMethodologyHandler.Permission).Build());
        _uow.ExecuteInTransactionAsync(Arg.Any<Func<CancellationToken, Task>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<Func<CancellationToken, Task>>()(CancellationToken.None));
        _drafts.FindAsync(MethodologyId, Arg.Any<CancellationToken>()).Returns(_methodology);
    }

    private RenameMethodologyHandler Handler() => new(_drafts, _uow, _audit, _access, _user, _clock, _catalog);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Назва_пишеться_кожною_мовою_реєстру_зокрема_новою()
    {
        _catalog.ListLanguagesAsync(Arg.Any<CancellationToken>()).Returns(
            (IReadOnlyList<LanguageDto>)
            [
                new LanguageDto("en", "English", true),
                new LanguageDto("ru", "Русский", false),
                new LanguageDto("de", "Deutsch", false),
            ]);

        var result = await Handler().HandleAsync(MethodologyId, "Факел", CancellationToken.None);

        Assert.Equal(3, result.NameL10n.Values.Count);
        Assert.Equal("Факел", result.NameL10n.Values["de"]);
        Assert.False(result.NameL10n.Values.ContainsKey("kz"));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage4)]
    public async Task Порожній_реєстр_мов_лишає_типові_en_ru_kz()
    {
        _catalog.ListLanguagesAsync(Arg.Any<CancellationToken>()).Returns((IReadOnlyList<LanguageDto>)[]);

        var result = await Handler().HandleAsync(MethodologyId, "Факел", CancellationToken.None);

        Assert.Equal(["en", "kz", "ru"], result.NameL10n.Values.Keys.Order(StringComparer.Ordinal));
    }
}
