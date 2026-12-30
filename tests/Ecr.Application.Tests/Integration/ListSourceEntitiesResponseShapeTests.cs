using System.Reflection;
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Application.Tests.Integration;

/// <summary>
/// D9: перелік сутностей збору читає й користувач лише з Integration.View, тому його
/// відповідь — закритий список полів. Нове поле (особливо endpoint, секрет, ім'я секрету,
/// рядок підключення) червонить цей тест, доки його свідомо не додано сюди.
/// </summary>
public sealed class ListSourceEntitiesResponseShapeTests
{
    private static readonly string[] Allowed =
    [
        "id", "code", "displayName", "entityPath", "transport", "isActive", "lastRun", "oldestGap",
        "dataSourceId", "dataSourceCode", "collectsNothing", "onMissingInSource", "validFromAttribute", "validToAttribute",
        "validToInclusive", "registryDefId",
        // D-597: вид сутності й власник — не секрет, потрібні вкладці Entities.
        "kind", "ownerEntityId",
        // PI-FLOW-C2 (AC-8): атрибут бізнес-ключа — назва атрибута PI, не секрет; потрібен вкладці Entities.
        "keyAttribute",
        // F294: the gap is older than the look-back; where the entity writes (names only with the right to see them).
        "gapOverDays", "target",
        // F294: two yes/no words about that gap: a mass deletion waits for a person; the schedule is off.
        "removalBlocked", "scheduleOff",
        // F359, F369: a time and a yes/no word: when a synchronisation without a run last read this entity, and whether that try failed. The
        // registry keys give the time per connection and registry, so it may come from another entity of the same connection; which one, its
        // name, address or error is not said.
        "readElsewhereAt", "readElsewhereFailed",
    ];

    // F294: the reason of a failed read is the one the run details give under the same right (an envelope of the run log, without
    // the text of the transport - `CollectionRunnerRefusalEventSqlTests`).
    private static readonly string[] AllowedLastRun = ["finishedAt", "status", "pointsRetrieved", "errorMessage"];

    private static readonly string[] AllowedTarget = ["kind", "id", "code", "nameL10n", "methodologyId", "methodologyCode"];

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void DTO_переліку_має_лише_дозволені_поля()
    {
        var names = typeof(SourceEntityStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));

        Assert.Equal(Allowed.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));

        var runNames = typeof(CollectionRunStatus).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));
        Assert.Equal(AllowedLastRun.Order(StringComparer.Ordinal), runNames.Order(StringComparer.Ordinal));

        var targetNames = typeof(SourceEntityTarget).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name));
        Assert.Equal(AllowedTarget.Order(StringComparer.Ordinal), targetNames.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Серіалізована_відповідь_не_несе_секретів_адреси_і_імені_секрету()
    {
        var row = new SourceEntityStatus(
            1, "Flare01", "Flare", @"\\AF\ECR", "PiWebApi", true,
            new CollectionRunStatus(DateTime.UtcNow, "Succeeded", 5), DateTime.UtcNow,
            7, "PI", RegistryMissingPolicy.MarkOrphaned, null, null, false, 3);

        var json = JsonSerializer.Serialize(new[] { row }, Web);
        using var doc = JsonDocument.Parse(json);

        var keys = doc.RootElement[0].EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal);
        Assert.Equal(Allowed.Order(StringComparer.Ordinal), keys);

        foreach (var forbidden in new[] { "endpoint", "secret", "password", "connectionString", "userinfo", "DataSource." })
        {
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
    }
}
