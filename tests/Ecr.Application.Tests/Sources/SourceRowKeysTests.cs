using Ecr.Application.Integration.RegistrySync;
using Ecr.Application.Ports;
using Ecr.Application.Sources;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Application.Tests.Sources;

/// <summary>
/// PI-FLOW-C2 (AC-8): рядки вʼюхи / запиту за шаблоном зіставляються за значенням атрибута бізнес-ключа, а не за
/// <c>ID</c> AF (після переїзду сервера 14 з 15 елементів отримали новий <c>ID</c>); рядок без ключа пропускається й
/// робить знімок неповним, а не валить прогін.
/// </summary>
/// <remarks>
/// Мутаційні докази (2026-12-10, worktree <c>integ-pi-data-flow-c2</c>, кожна окремо, збірка зелена, після — відкат):
/// К1 — <c>KeyOf</c> ігнорує атрибут ключа (завжди <c>ID</c>) → червоніє <see cref="Синк_довідника_зіставляє_за_атрибутом_ключа"/>;
/// К2 — у <c>RegistrySyncRows.Snapshot</c> рядок без ключа не скидає повноти → червоніє
/// <see cref="Рядок_без_ключа_пропускається_і_знімок_неповний"/>;
/// К3 — <c>RekeyEvents</c> без переведення <c>ParentId</c> → червоніє <see cref="Події_отримують_ключ_а_дочірні_нового_батька"/>.
/// </remarks>
public sealed class SourceRowKeysTests
{
    private const string Requirement = "ФВ-13.13";

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Синк_довідника_зіставляє_за_атрибутом_ключа()
    {
        // Той самий елемент після переїзду сервера — новий ID, той самий IssueId.
        var rows = new[] { Row("guid-NEW-1", "0001", ("IssueId", "KZ-17"), ("Name_En", "Area A")) };

        var (elements, complete, rejections) = RegistrySyncRows.Snapshot(rows.Select(r => (r, (string?)null)), complete: true, "issueid");

        var element = Assert.Single(elements);
        Assert.Equal(("KZ-17", "0001"), (element.ExternalId, element.Name));
        Assert.Equal("Area A", element.Attributes["Name_En"]);
        Assert.True(complete);
        Assert.Empty(rejections);

        // Без атрибута ключа — як раніше, за ID.
        Assert.Equal("guid-NEW-1", Assert.Single(RegistrySyncRows.Snapshot(rows.Select(r => (r, (string?)null)), true, null).Elements).ExternalId);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Шлях_рядка_вьюхи_це_імя_елемента()
    {
        // fx-low-followups-1312 (огляд #1104 LOW): без шляху перепривʼязка перествореного елемента недоступна.
        var rows = new[] { Row("g1", "FL-01"), Row("g2", " ") };

        var (elements, _, _) = RegistrySyncRows.SnapshotOfViewRows(rows, complete: true, keyAttribute: null);

        Assert.Equal(["FL-01", null], elements.Select(e => e.ExternalPath));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Рядок_без_ключа_пропускається_і_знімок_неповний()
    {
        var rows = new[]
        {
            Row("g1", "0001", ("IssueId", "KZ-17")),
            Row("g2", "0002", ("IssueId", "  ")),
            Row("g3", "0003"),
            Row("g4", "0004", ("IssueId", 18m)),
        };

        var (elements, complete, rejections) = RegistrySyncRows.Snapshot(rows.Select(r => (r, (string?)null)), complete: true, "IssueId");

        Assert.Equal(["KZ-17", "18"], elements.Select(e => e.ExternalId));
        Assert.False(complete);
        Assert.Equal(2, rejections.Count);
        Assert.All(rejections, r => Assert.Contains(RegistrySyncRows.KeyMissingKey, r, StringComparison.Ordinal));
        Assert.Contains("name=0002", rejections[0], StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Дубль_ключа_робить_знімок_неповним()
    {
        var rows = new[] { Row("g1", "0001", ("IssueId", "K")), Row("g2", "0002", ("IssueId", "k")) };

        var (elements, complete, rejections) = RegistrySyncRows.Snapshot(rows.Select(r => (r, (string?)null)), complete: true, "IssueId");

        Assert.Single(elements);
        Assert.False(complete);

        // Огляд #1104 (LOW): дубль не мовчки — рядок відмови з ключем і обома ID. Мутація: прибрати `rejections.Add`
        // у гілці дубля → червоне.
        var rejection = Assert.Single(rejections);
        Assert.Contains("key=K;", rejection, StringComparison.Ordinal);
        Assert.Contains("ids=g1,g2;", rejection, StringComparison.Ordinal);
        Assert.Contains(SourceRowKeys.KeyDuplicateKey, rejection, StringComparison.Ordinal);
    }

    /// <summary>
    /// Огляд #1104 (MED-1): дві події AF з одним значенням ключа відкидаються ОБИДВІ й названі; та сама подія (той самий
    /// ID) двічі — не дубль. Мутація: прибрати відкидання групи дублів у <c>RekeyEvents</c> → червоне.
    /// </summary>
    [Fact]
    [Trait("Requirement", Requirement)]
    public void Події_з_одним_ключем_відкидаються_всі_і_названі()
    {
        var a = Event("ef-1", null, ("IssueId", "K"));
        var b = Event("ef-2", null, ("IssueId", "k"));
        var c = Event("ef-3", null, ("IssueId", "K2"));
        var again = Event("ef-3", null, ("IssueId", "K2"));

        var (result, skipped, duplicates) = SourceRowKeys.RekeyEvents(new SourceEventResult([a, b, c, again], false, null), "IssueId");

        Assert.Equal(["K2", "K2"], result.Events.Select(e => e.EventId));
        Assert.Equal(2, skipped);
        var duplicate = Assert.Single(duplicates);
        Assert.Equal(["ef-1", "ef-2"], duplicate.SourceIds);

        var line = SourceRowKeys.RejectionOf(duplicate, "IssueId");
        Assert.Contains("ids=ef-1,ef-2;", line, StringComparison.Ordinal);
        Assert.Contains("keyAttribute=IssueId;", line, StringComparison.Ordinal);
        Assert.Contains(SourceRowKeys.KeyDuplicateKey, line, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Події_отримують_ключ_а_дочірні_нового_батька()
    {
        var parent = Event("ef-1", null, ("IssueId", "P-1"));
        var child = Event("ef-2", "ef-1", ("IssueId", "C-1"));
        var nokey = Event("ef-3", null);

        var (result, skipped, _) = SourceRowKeys.RekeyEvents(new SourceEventResult([parent, child, nokey], false, null), "IssueId");

        Assert.Equal(1, skipped);
        Assert.Equal([("P-1", (string?)null), ("C-1", "P-1")], result.Events.Select(e => (e.EventId, e.ParentId)));

        // Без атрибута ключа — без змін.
        var same = SourceRowKeys.RekeyEvents(new SourceEventResult([nokey], false, null), null);
        Assert.Equal((0, "ef-3"), (same.Skipped, Assert.Single(same.Result.Events).EventId));
    }

    private static SourceRow Row(string id, string name, params (string Name, object? Value)[] values)
        => new(id, name, values.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase));

    private static SourceEvent Event(string id, string? parent, params (string Name, string Value)[] attributes)
        => new(
            id, "HSE_401_Air", id, new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), null, null, null, parent,
            [.. attributes.Select(a => new SourceEventAttribute(a.Name, SourceEventAttributeScope.Event, null, a.Value, null))]);
}
