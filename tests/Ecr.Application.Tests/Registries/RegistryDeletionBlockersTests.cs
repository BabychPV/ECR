using Ecr.Application.Ports;
using Ecr.Application.Registries.Deletion;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Application.Tests.Registries;

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): рішення «що блокує архів і видалення довідника» — без бази.
/// </summary>
/// <remarks>
/// Мутаційні докази (локально): прибрати системний перелік (<c>SystemCodes</c>) — червоніє
/// <see cref="Системні_довідники_завжди_відмова"/>; замінити збіг цілим словом на <c>Contains</c> — червоніє
/// <see cref="Вираз_із_HCL15_не_блокує_cl1_а_cl1_блокує"/>.
/// </remarks>
public sealed class RegistryDeletionBlockersTests
{
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [InlineData("STREAM")]
    [InlineData("stream_case")]
    [InlineData("GAS_COMPOSITION")]
    [InlineData("COMPONENT")]
    [InlineData("LAND_GENERIC_EQUIPSTATUS")]
    [InlineData("FLARE_LOCATION")]
    [InlineData("NAE_TREE")]
    public void Системні_довідники_завжди_відмова(string code)
    {
        var facts = Facts(code, archived: true);
        var blockers = RegistryDeletionHandler.Blockers(facts);

        Assert.Contains(blockers, b => b.Kind == RegistryDeletionHandler.SystemKind);
        Assert.Equal(RegistryDeletionHandler.SystemKey, RegistryDeletionHandler.PurgeBlockerKey(facts, blockers));
        Assert.Equal(RegistryDeletionHandler.SystemKey, RegistryDeletionHandler.ArchiveBlockerKey(Facts(code, archived: false), blockers));
        Assert.Equal(RegistryDeletionHandler.SystemKey, RegistryDeletionHandler.RestoreBlockerKey(facts, blockers));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public void Вираз_із_HCL15_не_блокує_cl1_а_cl1_блокує()
    {
        var lookalike = Facts("cl1", archived: true, new RegistryTextSource("cfg.FormulaDef#1", "REGFIND('HCL15', 'k', [A]) + 1", IsScript: false));
        Assert.Empty(RegistryDeletionHandler.Blockers(lookalike));
        Assert.Null(RegistryDeletionHandler.PurgeBlockerKey(lookalike, []));

        var used = Facts("cl1", archived: true, new RegistryTextSource("cfg.FormulaDef#2", "REGFIND('CL1', 'k', [A])", IsScript: false));
        var blocker = Assert.Single(RegistryDeletionHandler.Blockers(used));
        Assert.Equal(RegistryDeletionHandler.ExpressionKind, blocker.Kind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public void Скрипт_вирішує_компілятор_а_не_підрядок()
    {
        // Код довідника стоїть у рядку, що НЕ є аргументом довідникової функції, — компілятор його не бачить.
        var notRead = Facts("cl1", archived: true, new RegistryTextSource(
            "methodology M v1 script", "rows from T1;\nvar x = \"cl1\";", IsScript: true));
        Assert.Empty(RegistryDeletionHandler.Blockers(notRead));

        var read = Facts("cl1", archived: true, new RegistryTextSource(
            "methodology M v1 script", "rows from T1;\nvar x = REGFIND(\"cl1\", \"k\", row.A);", IsScript: true));
        Assert.Equal(RegistryDeletionHandler.ScriptKind, Assert.Single(RegistryDeletionHandler.Blockers(read)).Kind);

        // Синтаксично зламана чернетка — обережно, цілим словом.
        var broken = Facts("cl1", archived: true, new RegistryTextSource("methodology M v2 script", "rows from ((( cl1", IsScript: true));
        Assert.Equal(RegistryDeletionHandler.ScriptKind, Assert.Single(RegistryDeletionHandler.Blockers(broken)).Kind);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    public void Видалення_лише_після_архіву_а_повернення_лише_архівованого()
    {
        var active = Facts("cl1", archived: false);
        Assert.Equal(RegistryDeletionHandler.NotArchivedKey, RegistryDeletionHandler.PurgeBlockerKey(active, []));
        Assert.Equal(RegistryDeletionHandler.NotArchivedKey, RegistryDeletionHandler.RestoreBlockerKey(active, []));
        Assert.Null(RegistryDeletionHandler.ArchiveBlockerKey(active, []));

        var archived = Facts("cl1", archived: true);
        Assert.Null(RegistryDeletionHandler.PurgeBlockerKey(archived, []));
        Assert.Equal(RegistryDeletionHandler.AlreadyArchivedKey, RegistryDeletionHandler.ArchiveBlockerKey(archived, []));
        Assert.Equal(
            RegistryDeletionHandler.InUseKey,
            RegistryDeletionHandler.PurgeBlockerKey(archived, [new RegistryDeletionBlocker("templateColumn", "cfg.ColumnDef.LookupRegistryDefId", 1)]));
    }

    /// <summary>✎ P4: виведений довідник — не системний; текст неживої версії лише показується, живої — блокує.</summary>
    /// <remarks>Мутація: у <c>Blockers</c> прибрати <c>Where(t =&gt; t.Blocks)</c> → червоний; повернути код у <c>SystemCodes</c> → червоний.</remarks>
    [Fact]
    [Trait("Finding", "direct-ref-cleanup")]
    public void Виведений_довідник_блокує_лише_жива_версія()
    {
        const string code = "LAND_HSE400_COMPOSITION";
        var dead = new RegistryTextSource("cfg.FormulaDef#1", $"REGFIND('{code}', 1)", IsScript: false, Blocks: false);
        var live = new RegistryTextSource("cfg.FormulaDef#2", $"REGFIND('{code}', 1)", IsScript: false);

        var onlyDead = Facts(code, archived: true, dead);
        Assert.Empty(RegistryDeletionHandler.Blockers(onlyDead));
        Assert.Equal("cfg.FormulaDef#1", Assert.Single(RegistryDeletionHandler.Reported(onlyDead)).Location);
        Assert.Null(RegistryDeletionHandler.PurgeBlockerKey(onlyDead, RegistryDeletionHandler.Blockers(onlyDead)));

        var both = Facts(code, archived: true, dead, live);
        var blockers = RegistryDeletionHandler.Blockers(both);
        Assert.Equal("cfg.FormulaDef#2", Assert.Single(blockers).Location);
        Assert.Equal(RegistryDeletionHandler.InUseKey, RegistryDeletionHandler.PurgeBlockerKey(both, blockers));

        Assert.DoesNotContain(code, RegistryDeletionHandler.SystemCodes);
        Assert.Equal([code], RegistryDeletionHandler.RetiredCodes);
    }

    private static RegistryDeletionFacts Facts(string code, bool archived, params RegistryTextSource[] texts)
        => new(
            54,
            code,
            new LocalizedText(new Dictionary<string, string> { ["en"] = code }),
            archived,
            RegistrySourceKind.Local,
            new RegistryDeletionCounts(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
            [],
            texts);
}
