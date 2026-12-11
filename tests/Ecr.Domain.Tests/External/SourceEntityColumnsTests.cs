// tests/Ecr.Domain.Tests/External/SourceEntityColumnsTests.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Domain.Tests.External;

/// <summary>
/// integ-pi-source-wizard lane 2: спосіб читання й обрані колонки з ролями (<see cref="SourceEntity.ConfigureColumns"/>) —
/// інваріанти набору й ключ, що пишеться в <see cref="SourceEntity.KeyAttribute"/>.
/// </summary>
public sealed class SourceEntityColumnsTests
{
    private static readonly (string, SourceColumnRole, string, string?)[] Flare =
    [
        ("ID", SourceColumnRole.Key, "Подія", "Guid"),
        ("StartTime", SourceColumnRole.Start, "Початок", "DateTime"),
        ("EndTime", SourceColumnRole.End, "Кінець", "DateTime"),
        ("Modified", SourceColumnRole.ChangedAt, "Змінено", "DateTime"),
        ("Flare", SourceColumnRole.Dimension, "Факел", "String"),
        ("Volume", SourceColumnRole.Value, "Обʼєм", "Double"),
    ];

    private static SourceEntity View() => new(1, "FlareEventFull_Manual_V", RegistrySourceKind.External, SourceEntityKind.TemplateView);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Вʼюха_зберігає_обрані_колонки_в_порядку_а_ключ_пише_атрибут_ключа()
    {
        var entity = View();

        entity.ConfigureColumns(SourceReadMethod.View, null, Flare);

        Assert.Equal(SourceReadMethod.View, entity.ReadMethod);
        Assert.Null(entity.SourceSql);
        Assert.Equal(["ID", "StartTime", "EndTime", "Modified", "Flare", "Volume"], entity.Columns.Select(c => c.ColumnName));
        Assert.Equal([1, 2, 3, 4, 5, 6], entity.Columns.Select(c => c.Ordinal));
        Assert.Null(entity.KeyAttribute); // «ID» = row.Id, не атрибут
        Assert.Equal("Обʼєм", entity.Columns.Single(c => c.Role == SourceColumnRole.Value).EcrName);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Повторний_виклик_замінює_набір_цілком()
    {
        var entity = View();
        entity.ConfigureColumns(SourceReadMethod.View, null, Flare);

        entity.ConfigureColumns(SourceReadMethod.View, null,
            [("EFID", SourceColumnRole.Key, "Подія", "Guid"), ("StartTime", SourceColumnRole.Start, "Початок", "DateTime")]);

        Assert.Equal(["EFID", "StartTime"], entity.Columns.Select(c => c.ColumnName));
        Assert.Equal("EFID", entity.KeyAttribute);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Запит_зберігається_лише_для_способу_Sql_обрізаний()
    {
        var entity = View();

        entity.ConfigureColumns(SourceReadMethod.Sql, "  SELECT ID, StartTime FROM [Master].[Category].[V]  ", Flare[..2]);

        Assert.Equal("SELECT ID, StartTime FROM [Master].[Category].[V]", entity.SourceSql);
        Assert.Equal(SourceReadMethod.Sql, entity.ReadMethod);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Шаблон_елементів_без_початку_дозволено()
    {
        var entity = new SourceEntity(1, "Flare", RegistrySourceKind.External, SourceEntityKind.ElementTemplate);

        entity.ConfigureColumns(SourceReadMethod.Template, null, [("Code", SourceColumnRole.Key, "Код", "String")]);

        Assert.Equal("Code", entity.KeyAttribute);
    }

    public static TheoryData<string, SourceEntityKind, SourceReadMethod, string?, (string, SourceColumnRole, string, string?)[]> Invalid => new()
    {
        { "Method", SourceEntityKind.TemplateView, SourceReadMethod.Template, null, Flare },
        { "Method", SourceEntityKind.EventTemplate, SourceReadMethod.View, null, Flare },
        { "Method", SourceEntityKind.Attribute, SourceReadMethod.Sql, "SELECT 1", Flare },
        { "Method", SourceEntityKind.TemplateView, (SourceReadMethod)9, null, Flare },
        { "Sql", SourceEntityKind.TemplateView, SourceReadMethod.Sql, "  ", Flare },
        { "Sql", SourceEntityKind.TemplateView, SourceReadMethod.Sql, null, Flare },
        { "Sql", SourceEntityKind.TemplateView, SourceReadMethod.View, "SELECT 1", Flare },
        { "Sql", SourceEntityKind.TemplateView, SourceReadMethod.Sql, "SELECT " + new string('x', SourceEntity.MaxSourceSqlLength), Flare },
        { "Count", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [] },
        {
            "Count", SourceEntityKind.TemplateView, SourceReadMethod.View, null,
            [.. Flare, .. Enumerable.Range(0, SourceEntity.MaxColumns).Select(i => ($"T{i}", SourceColumnRole.Text, $"Текст {i}", (string?)null))]
        },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, (" ", SourceColumnRole.Text, "Порожнє", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("Note", SourceColumnRole.Text, "", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("Note", (SourceColumnRole)0, "Нотатка", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("No\tte", SourceColumnRole.Text, "Нотатка", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, (new string('n', SourceEntity.MaxColumnNameLength + 1), SourceColumnRole.Text, "Нотатка", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("No]te", SourceColumnRole.Text, "Нотатка", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("No;te", SourceColumnRole.Text, "Нотатка", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("No'te", SourceColumnRole.Text, "Нотатка", null)] },
        { "Column", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("No\"te", SourceColumnRole.Text, "Нотатка", null)] },
        { "Duplicate", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("volume", SourceColumnRole.Value, "Обʼєм 2", "Double")] },
        { "Duplicate", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("Volume2", SourceColumnRole.Value, "обʼєм", "Double")] },
        { "ChangedAtType", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [Flare[0], Flare[1], ("Rev", SourceColumnRole.ChangedAt, "Ревізія", "Int32")] },
        { "Key", SourceEntityKind.TemplateView, SourceReadMethod.View, null, Flare[1..] },
        { "Key", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("EFID", SourceColumnRole.Key, "Подія 2", "Guid")] },
        { "SingleRole", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("Start2", SourceColumnRole.Start, "Початок 2", "DateTime")] },
        { "SingleRole", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [.. Flare, ("Mod2", SourceColumnRole.ChangedAt, "Змінено 2", "DateTime")] },
        { "Start", SourceEntityKind.TemplateView, SourceReadMethod.View, null, [Flare[0], Flare[5]] },
        { "Start", SourceEntityKind.EventTemplate, SourceReadMethod.Template, null, [Flare[0], Flare[5]] },
        { "Start", SourceEntityKind.TemplateView, SourceReadMethod.Sql, "SELECT ID FROM V", [Flare[0]] },
    };

    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [MemberData(nameof(Invalid))]
    public void Порушений_інваріант_422_з_причиною_і_нічого_не_змінено(
        string reason, SourceEntityKind kind, SourceReadMethod method, string? sql, (string, SourceColumnRole, string, string?)[] columns)
    {
        var entity = new SourceEntity(1, "E", RegistrySourceKind.External, kind);

        var error = Assert.Throws<DomainException>(() => entity.ConfigureColumns(method, sql, columns));

        Assert.Equal(ErrorCodes.RequestInvalid, error.ErrorCode);
        Assert.Equal("err.ECR-REQ-0422.sourceColumns" + reason, error.Details!["messageKey"]);
        Assert.Null(entity.ReadMethod);
        Assert.Empty(entity.Columns);
        Assert.Null(entity.KeyAttribute);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Час_зміни_невідомого_типу_дозволено_а_DateTimeOffset_теж()
    {
        var entity = View();

        entity.ConfigureColumns(SourceReadMethod.View, null,
            [Flare[0], Flare[1], ("Modified", SourceColumnRole.ChangedAt, "Змінено", null), ("Ts", SourceColumnRole.Text, "Ts", "DateTimeOffset")]);

        Assert.Equal(4, entity.Columns.Count);
    }
}
