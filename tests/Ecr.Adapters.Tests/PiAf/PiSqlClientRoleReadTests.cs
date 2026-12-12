using System.Data;
using Ecr.Adapters.PiAf;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using NSubstitute;
using Xunit;

namespace Ecr.Adapters.Tests.PiAf;

/// <summary>
/// ✎ integ-pi-source-wizard lane 3 (AC-3a, AC-3b): читання подій за ролями колонок — текст запиту вʼюхи з межею рядків і
/// вікном за Start (без необмеженого скану PI), дельта за ChangedAt, власний запит лише SELECT і лише з межами періоду,
/// рядки → події. Колонки — як у живій вʼюсі <c>FlareEventFull_Manual_V</c> (ID, Modified, StartTime, EndTime, Name…).
/// </summary>
public sealed class PiSqlClientRoleReadTests
{
    private const string Requirement = "ФВ-13.13";

    private static readonly DateTime From = new(2026, 10, 31, 19, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime To = new(2026, 11, 30, 19, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Mark = new(2026, 12, 11, 15, 54, 0, DateTimeKind.Utc);

    private static readonly SourceRoleColumn[] ViewColumns =
    [
        new("ID", SourceColumnRole.Key),
        new("StartTime", SourceColumnRole.Start),
        new("EndTime", SourceColumnRole.End),
        new("Modified", SourceColumnRole.ChangedAt),
        new("Flare", SourceColumnRole.Dimension),
        new("Volume", SourceColumnRole.Value),
        new("Reason", SourceColumnRole.Text),
    ];

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Вʼюха_читається_обраними_колонками_зі_стелею_і_вікном_за_Start()
    {
        var roles = new SourceRoleRead(SourceReadMethod.View, null, ViewColumns);

        var (text, values) = PiSqlClientDataSource.RoleEventCommand("FlareEventFull_Manual_V", roles, From, To, 5_000);

        Assert.Equal(
            "SELECT TOP 5001 [ID], [StartTime], [EndTime], [Modified], [Flare], [Volume], [Reason] "
            + "FROM [Master].[Category].[FlareEventFull_Manual_V] WHERE [StartTime] >= ? AND [StartTime] < ? ORDER BY [StartTime]",
            text);
        Assert.Equal([From, To], values);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Дельта_додає_межу_часу_зміни_параметром()
    {
        var roles = new SourceRoleRead(SourceReadMethod.View, null, ViewColumns, Mark);

        var (text, values) = PiSqlClientDataSource.RoleEventCommand("FlareEventFull_Manual_V", roles, From, To, 10);

        Assert.EndsWith("WHERE [StartTime] >= ? AND [StartTime] < ? AND [Modified] >= ? ORDER BY [StartTime]", text, StringComparison.Ordinal);
        Assert.Equal([From, To, Mark], values);

        // Без колонки ролі ChangedAt межа нічого не звужує — повне читання вікна.
        var noChanged = roles with { Columns = [.. ViewColumns.Where(c => c.Role != SourceColumnRole.ChangedAt)] };
        Assert.False(noChanged.IsDelta);
        Assert.DoesNotContain(">= ? AND [Modified]", PiSqlClientDataSource.RoleEventCommand("V", noChanged, From, To, 10).Text, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Імена_в_дужках_без_інʼєкції_і_вʼюха_без_Start_відмова()
    {
        var roles = new SourceRoleRead(
            SourceReadMethod.View, null, [new("I]D", SourceColumnRole.Key), new("StartTime", SourceColumnRole.Start)]);
        var text = PiSqlClientDataSource.RoleEventCommand("V]; DROP", roles, From, To, 1).Text;
        Assert.Contains("[I]]D]", text, StringComparison.Ordinal);
        Assert.Contains("[Master].[Category].[V]]; DROP]", text, StringComparison.Ordinal);

        var noStart = new SourceRoleRead(SourceReadMethod.View, null, [new("ID", SourceColumnRole.Key)]);
        var error = Assert.Throws<BusinessRuleException>(() => PiSqlClientDataSource.RoleEventCommand("V", noStart, From, To, 1));
        Assert.Equal(PiSqlClientDataSource.RoleColumnMissingKey, error.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Власний_запит_лише_SELECT_і_лише_з_обома_межами_періоду()
    {
        Sql("SELECT ID, StartTime FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart AND StartTime < @PeriodEnd");

        // Без однієї з меж — відмова: читання без меж періоду сканувало б усе джерело.
        var unbounded = Assert.Throws<BusinessRuleException>(() => Sql("SELECT ID, StartTime FROM [Master].[Category].[V] WHERE StartTime >= @PeriodStart"));
        Assert.Equal(PiSqlClientDataSource.PeriodBoundsMissingKey, unbounded.Details!["messageKey"]);
        var commented = Assert.Throws<BusinessRuleException>(() => Sql("SELECT ID FROM V -- @PeriodStart @PeriodEnd"));
        Assert.Equal(PiSqlClientDataSource.PeriodBoundsMissingKey, commented.Details!["messageKey"]);

        // RequireSelectOnly лишається: DML у запиті людини не виконується.
        var dml = Assert.Throws<BusinessRuleException>(() => Sql("DELETE FROM V WHERE T >= @PeriodStart AND T < @PeriodEnd"));
        Assert.NotEqual(PiSqlClientDataSource.PeriodBoundsMissingKey, dml.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Власний_запит_межі_й_дельта_параметрами_по_порядку()
    {
        const string text = "SELECT * FROM V WHERE S >= @PeriodStart AND S < @PeriodEnd AND M >= @Modified";

        var full = Sql(text);
        Assert.Equal("SELECT * FROM V WHERE S >= ? AND S < ? AND M >= ?", full.Text);
        Assert.Equal([From, To, PiSqlClientDataSource.NoChangedSince], full.Values);

        var delta = Sql(text, Mark);
        Assert.Equal([From, To, Mark], delta.Values);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Рядки_за_ролями_стають_подіями()
    {
        using var table = Table("ID", "Modified", "StartTime", "EndTime", "Name", "Flare", "Volume", "Reason", "EventFrameID");
        table.Rows.Add("f1d4de7c", Mark, From.AddDays(2), From.AddDays(2).AddHours(1), "Manual 1", "FL-101", 12.84m, "Compressor trip", "x");

        using var reader = table.CreateDataReader();
        var read = await PiSqlClientDataSource.ReadRoleRowsAsync(
            reader, "Flert_real", "FlareEventFull_Manual_V", new SourceRoleRead(SourceReadMethod.View, null, ViewColumns), 10, CancellationToken.None);

        var ev = Assert.Single(read.Events);
        Assert.False(read.Truncated);
        Assert.Equal(("f1d4de7c", From.AddDays(2), From.AddDays(2).AddHours(1), Mark), (ev.EventId, ev.StartUtc, ev.EndUtc, ev.ModifiedUtc));
        Assert.Equal("FlareEventFull_Manual_V", ev.TemplateName);
        Assert.Equal(["Flare", "Volume", "Reason"], ev.Attributes.Select(a => a.Name)); // не обрані (Name, EventFrameID) не читаються
        Assert.Equal(12.84m, ev.Attributes[1].ValueNumeric);
        Assert.Equal("FL-101", ev.Attributes[0].ValueString);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Стеля_подій_зупиняє_читання_і_позначає_неповне()
    {
        using var table = Table("ID", "StartTime");
        for (var i = 0; i < 4; i++)
        {
            table.Rows.Add("e" + i, From.AddHours(i));
        }

        var roles = new SourceRoleRead(SourceReadMethod.View, null, [new("ID", SourceColumnRole.Key), new("StartTime", SourceColumnRole.Start)]);
        using var reader = table.CreateDataReader();
        var read = await PiSqlClientDataSource.ReadRoleRowsAsync(reader, "S", "V", roles, 2, CancellationToken.None);

        Assert.True(read.Truncated);
        Assert.Equal(["e0", "e1"], read.Events.Select(e => e.EventId));
        Assert.Empty(read.Events[0].Attributes);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Немає_обраної_колонки_чи_ключа_відмова()
    {
        var roles = new SourceRoleRead(SourceReadMethod.Sql, "x", ViewColumns);
        using (var missing = Table("ID", "StartTime"))
        {
            using var reader = missing.CreateDataReader();
            var error = await Assert.ThrowsAsync<BusinessRuleException>(
                () => PiSqlClientDataSource.ReadRoleRowsAsync(reader, "S", "V", roles, 5, CancellationToken.None));
            Assert.Equal((PiSqlClientDataSource.RoleColumnMissingKey, "EndTime"), (error.Details!["messageKey"], error.Details["column"]));
        }

        var keyed = new SourceRoleRead(SourceReadMethod.View, null, [new("ID", SourceColumnRole.Key), new("StartTime", SourceColumnRole.Start)]);
        using var noKey = Table("ID", "StartTime");
        noKey.Rows.Add(null, From);
        using var noKeyReader = noKey.CreateDataReader();
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(
            () => PiSqlClientDataSource.ReadRoleRowsAsync(noKeyReader, "S", "V", keyed, 5, CancellationToken.None));
        Assert.Equal("err.ECR-INT-0422.eventIdMissing", refusal.Details!["messageKey"]);
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public void Шаблон_за_ролями_читає_обрані_атрибути()
    {
        var roles = new SourceRoleRead(
            SourceReadMethod.Template,
            null,
            [new("ID", SourceColumnRole.Key), new("StartTime", SourceColumnRole.Start), new("Volume", SourceColumnRole.Value), new("Flare", SourceColumnRole.Dimension)]);
        Assert.Equal(["Volume", "Flare"], PiSqlClientDataSource.TemplateAttributes(roles).Select(a => a.Name));

        var businessKey = roles with { Columns = [new("FlareCode", SourceColumnRole.Key), new("Volume", SourceColumnRole.Value)] };
        Assert.Equal(["FlareCode", "Volume"], PiSqlClientDataSource.TemplateAttributes(businessKey).Select(a => a.Name));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Запит_без_меж_відмовляє_до_зʼєднання_а_вʼюха_доходить_до_нього()
    {
        var adapter = Adapter();
        var query = new SourceEventQuery(
            1, 7, "FlareEventFull_Manual_V", From, To, [], 100, SourceEntityKind.TemplateView,
            new SourceRoleRead(SourceReadMethod.Sql, "SELECT * FROM V", ViewColumns));

        var refused = await Assert.ThrowsAsync<BusinessRuleException>(() => adapter.ReadEventsAsync(query, CancellationToken.None));
        Assert.Equal(PiSqlClientDataSource.PeriodBoundsMissingKey, refused.Details!["messageKey"]);

        // Вʼюха за ролями: текст зібрано, далі — з'єднання (рядок з'єднання тут не розбирається).
        await Assert.ThrowsAsync<SourceNotConfiguredException>(() => adapter.ReadEventsAsync(
            query with { Roles = new SourceRoleRead(SourceReadMethod.View, null, ViewColumns) }, CancellationToken.None));
    }

    [Fact]
    [Trait("Requirement", Requirement)]
    public async Task Ролі_разом_із_полями_й_звуженням_мапінгів_читаються_з_їхньою_областю()
    {
        // ✎ огляд #1144 MED-1: наявні SourceEventMap (поле Pressure, звуження Unit області первинного елемента) на
        // сутності з ролями — ці атрибути читаються разом з ролями, з власною областю; інакше звуження давало «невідомо».
        IReadOnlyList<SourceEventAttributeRef> mapped =
        [
            new("Pressure", SourceEventAttributeScope.Event),
            new("Unit", SourceEventAttributeScope.PrimaryElement),
            new("Volume", SourceEventAttributeScope.Event), // уже роль — без повтору
        ];
        var roles = new SourceRoleRead(SourceReadMethod.View, null, ViewColumns);

        var (text, _) = PiSqlClientDataSource.RoleEventCommand("FlareEventFull_Manual_V", roles, From, To, 10, mapped);
        Assert.StartsWith(
            "SELECT TOP 11 [ID], [StartTime], [EndTime], [Modified], [Flare], [Volume], [Reason], [Pressure], [Unit] FROM",
            text);

        using var table = Table("ID", "Modified", "StartTime", "EndTime", "Flare", "Volume", "Reason", "Pressure", "Unit");
        table.Rows.Add("e1", Mark, From, From.AddHours(1), "FL-101", 3m, "trip", 4.5m, "U-7");
        using (var reader = table.CreateDataReader())
        {
            var ev = Assert.Single((await PiSqlClientDataSource.ReadRoleRowsAsync(
                reader, "S", "V", roles, 10, CancellationToken.None, mapped)).Events);
            Assert.Equal(
                ["Flare/Event", "Volume/Event", "Reason/Event", "Pressure/Event", "Unit/PrimaryElement"],
                ev.Attributes.Select(a => $"{a.Name}/{a.Scope}"));
            Assert.Equal("U-7", ev.Attributes.Single(a => a.Name == "Unit").ValueString);
        }

        // Колонки мапінгу немає у відповіді власного запиту — відмова з іменем, а не тихе «невідомо».
        using var without = Table("ID", "Modified", "StartTime", "EndTime", "Flare", "Volume", "Reason", "Pressure");
        using var withoutReader = without.CreateDataReader();
        var refusal = await Assert.ThrowsAsync<BusinessRuleException>(() => PiSqlClientDataSource.ReadRoleRowsAsync(
            withoutReader, "S", "V", roles with { Method = SourceReadMethod.Sql, Sql = "x" }, 10, CancellationToken.None, mapped));
        Assert.Equal((PiSqlClientDataSource.RoleColumnMissingKey, "Unit"), (refusal.Details!["messageKey"], refusal.Details["column"]));

        // Шаблон: обрані атрибути ∪ атрибути мапінгів.
        Assert.Equal(
            ["Flare/Event", "Volume/Event", "Reason/Event", "Pressure/Event", "Unit/PrimaryElement"],
            PiSqlClientDataSource.TemplateAttributes(roles with { Method = SourceReadMethod.Template }, mapped)
                .Select(a => $"{a.Name}/{a.Scope}"));
    }

    private static (string Text, IReadOnlyList<object?> Values) Sql(string text, DateTime? changedSince = null)
        => PiSqlClientDataSource.RoleEventCommand(
            "ignored", new SourceRoleRead(SourceReadMethod.Sql, text, ViewColumns, changedSince), From, To, 10);

    private static PiSqlClientDataSource Adapter()
    {
        var store = Substitute.For<ICollectionStore>();
        store.FindDataSourceAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(PiSqlClientSourceKeyTests.Rtqp("AIR"));
        return new PiSqlClientDataSource(store, Substitute.For<ISecretProvider>(), PiSqlClientSourceKeyTests.Settings());
    }

    private static DataTable Table(params string[] columns)
    {
        var table = new DataTable();
        foreach (var column in columns)
        {
            table.Columns.Add(column, typeof(object));
        }

        return table;
    }
}
