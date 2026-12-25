using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// The answer to a save in a year layout follows the month a column belongs to, as the table itself does. What is saved and when a
/// save is refused is the same for every reader; only the names in the answer differ. The permit cell belongs to January, the
/// month cell to September. Synthetic data only.
/// </summary>
public sealed partial class DocumentPermitHistoryTests
{
    /// <summary>A required input of September is empty while January is written.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, RequiredInputSeverity.Warn, true)]
    [InlineData(HistoryReader.January, RequiredInputSeverity.Warn, false)]
    [InlineData(HistoryReader.ColumnDenied, RequiredInputSeverity.Warn, false)]
    [InlineData(HistoryReader.Full, RequiredInputSeverity.Block, true)]
    [InlineData(HistoryReader.January, RequiredInputSeverity.Block, false)]
    public async Task Messages_of_a_save_name_the_columns_the_reader_sees(HistoryReader reader, RequiredInputSeverity severity, bool named)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            var january = await RequireSeptemberAsync(s, severity).ConfigureAwait(true);
            using var app = YearApp(sql);
            using var client = await SignedInAsync(app, await HistoryReaderAsync(s, reader).ConfigureAwait(true)).ConfigureAwait(true);

            var refused = severity == RequiredInputSeverity.Block;
            var (body, _) = await SavedAsync(
                app, client, s, s.AnchorInstanceId, YearAnchor, january, "3",
                refused ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.OK).ConfigureAwait(true);

            Assert.Equal(refused, body.Contains("err.ECR-CALC-0437.requiredInputs", StringComparison.Ordinal));
            Assert.Equal(named, body.Contains(s.SepColumnCode, StringComparison.Ordinal));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The picked permit ends in June, the row has a value in September.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, true)]
    [InlineData(HistoryReader.January, false)]
    [InlineData(HistoryReader.ColumnDenied, false)]
    public async Task A_refused_permit_names_the_months_the_reader_sees(HistoryReader reader, bool named)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            var permit = await AddHalfYearPermitAsync(s, stored: false).ConfigureAwait(true);
            using var app = YearApp(sql);
            using (var writer = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
            {
                await WriteSeptemberAsync(app, writer, s).ConfigureAwait(true);
            }

            using var client = await SignedInAsync(app, await PermitPickerAsync(s, reader).ConfigureAwait(true)).ConfigureAwait(true);
            var (body, _) = await SavedAsync(
                app, client, s, s.AnchorInstanceId, YearAnchor, s.PermitColumnCode, permit, HttpStatusCode.UnprocessableEntity)
                .ConfigureAwait(true);

            Assert.True(body.Contains("err.ECR-CELL-4223.permitNotCoveringMonths", StringComparison.Ordinal), body);
            Assert.Contains("KZ-YL-H", body, StringComparison.Ordinal);
            Assert.Equal(named, body.Contains("Sep 2099", StringComparison.Ordinal));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>The permit of the row ends in June, September is written from its own month.</summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    [InlineData(HistoryReader.Full, true)]
    [InlineData(HistoryReader.September, false)]
    public async Task A_refused_month_names_the_permit_the_reader_sees(HistoryReader reader, bool named)
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            _ = await AddHalfYearPermitAsync(s, stored: true).ConfigureAwait(true);
            using var app = YearApp(sql);
            using var client = await SignedInAsync(app, await HistoryReaderAsync(s, reader).ConfigureAwait(true)).ConfigureAwait(true);
            var (body, _) = await SavedAsync(
                app, client, s, s.SeptemberInstanceId, YearSeptember, s.SepColumnCode, "12", HttpStatusCode.UnprocessableEntity)
                .ConfigureAwait(true);

            Assert.True(body.Contains("err.ECR-CELL-4223.permitNotCoveringMonths", StringComparison.Ordinal), body);
            Assert.Contains("Sep 2099", body, StringComparison.Ordinal);
            Assert.Equal(named, body.Contains("KZ-YL-H", StringComparison.Ordinal));
            Assert.Equal(named, body.Contains(s.PermitColumnCode, StringComparison.Ordinal));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>What an answer names costs one SQL command at most, and a refused save none.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "Q-17")]
    public async Task Saves_with_such_answers_send_a_fixed_number_of_commands()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            var january = await RequireSeptemberAsync(s, RequiredInputSeverity.Warn).ConfigureAwait(true);
            var permit = await AddHalfYearPermitAsync(s, stored: false).ConfigureAwait(true);

            // As installations run it. The three commands more of the queue in memory are named in PatchCellsQueryCountTests.
            using var app = YearApp(sql, RequestCommands.TemplateWindow, databaseQueue: true);
            using var client = await SignedInAsync(app, await PermitPickerAsync(s, HistoryReader.January).ConfigureAwait(true)).ConfigureAwait(true);

            Task<(string Body, CommandTallySnapshot Commands)> SaveAsync(string value) => SavedAsync(
                app, client, s, s.AnchorInstanceId, YearAnchor, january, value, HttpStatusCode.OK);
            Task<(string Body, CommandTallySnapshot Commands)> PickAsync() => SavedAsync(
                app, client, s, s.AnchorInstanceId, YearAnchor, s.PermitColumnCode, permit, HttpStatusCode.UnprocessableEntity);

            _ = await SaveAsync("3").ConfigureAwait(true);
            var saved = await SaveAsync("4").ConfigureAwait(true);

            using (var writer = await SignedInAsync(app, s.UserName).ConfigureAwait(true))
            {
                await WriteSeptemberAsync(app, writer, s).ConfigureAwait(true);
            }

            _ = await PickAsync().ConfigureAwait(true);
            var refused = await PickAsync().ConfigureAwait(true);
            Assert.Contains("err.ECR-CELL-4223.permitNotCoveringMonths", refused.Body, StringComparison.Ordinal);

            Assert.True(
                saved.Commands.Total <= SavedCommands && refused.Commands.Total <= RefusedCommands,
                $"SQL commands: saved {saved.Commands.Total} (allowed {SavedCommands}), refused {refused.Commands.Total} (allowed {RefusedCommands}).\n"
                + $"Saved:\n{saved.Commands.Format()}\nRefused:\n{refused.Commands.Format()}");
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// The same reader who may also pick a permit: a role limited to months never gives that right, and without it the pick is refused as
    /// an entry that does not exist, before the months are looked at.
    /// </summary>
    private async Task<string> PermitPickerAsync(YearScenario s, HistoryReader reader)
    {
        var name = await HistoryReaderAsync(s, reader).ConfigureAwait(false);
        await AddRightAsync(name, "Registry.View").ConfigureAwait(false);
        return name;
    }

    /// <summary>
    /// 53 before the answers followed the month of a column. The one more reads the document, to learn which month owns which column:
    /// only for a reader whose limits differ between months, and only when the answer is about to name a column.
    /// </summary>
    private const int SavedCommands = 54;

    /// <summary>As many as before the answers followed the month of a column.</summary>
    private const int RefusedCommands = 42;

    /// <summary>Saves one cell as the page does and returns the text of the answer and the SQL commands of the request.</summary>
    private static async Task<(string Body, CommandTallySnapshot Commands)> SavedAsync(
        EcrApiFactory app, HttpClient client, YearScenario s, long instanceId, int period, string columnCode, object value,
        HttpStatusCode expected)
    {
        var row = await SliceRowAsync(app, client, s, instanceId).ConfigureAwait(false);
        using var request = new HttpRequestMessage(
            HttpMethod.Patch, new Uri($"/api/v1/documents/{s.DocumentId.ToString(CultureInfo.InvariantCulture)}/cells", UriKind.Relative))
        {
            Content = JsonContent.Create(new
            {
                tableInstanceId = instanceId,
                periodKey = period,
                origin = "UserEdit",
                rows = new[]
                {
                    new
                    {
                        rowKey = s.RowKey,
                        baseVersion = row.GetProperty("rowVersion").GetString(),
                        cells = new[] { new { columnCode, value, expected = SeenCell.Of(row, columnCode) } },
                    },
                },
            }),
        };
        var (commands, body) = await RequestCommands.OfAsync(client, request, expected, () => app.ErrorsText).ConfigureAwait(false);

        // Compared as text, whatever the serializer escapes.
        using (body)
        {
            return (JsonSerializer.Serialize(body.RootElement, Readable), commands);
        }
    }

    private static readonly JsonSerializerOptions Readable = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>A permit of January to June in the registry of the scenario; <paramref name="stored"/> puts it into the row.</summary>
    private async Task<long> AddHalfYearPermitAsync(YearScenario s, bool stored)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registryId = await db.RegistryEntries.AsNoTracking()
            .Where(e => e.Id == s.PermitBId).Select(e => e.RegistryDefId).SingleAsync().ConfigureAwait(false);
        var permit = new RegistryEntry(registryId, EcrCode.Create("YLH"), Text("KZ-YL-H"));
        permit.SetValidity(new DateOnly(2099, 1, 1), new DateOnly(2099, 7, 1));
        db.RegistryEntries.Add(permit);
        await db.SaveChangesAsync().ConfigureAwait(false);

        if (stored)
        {
            var tableDefId = await TableOfAsync(db, s).ConfigureAwait(false);
            var columns = await db.ColumnDefs.AsNoTracking().Where(c => c.TableDefId == tableDefId).ToListAsync().ConfigureAwait(false);
            var columnId = columns.Single(c => c.Code == s.PermitColumnCode).Id;
            var changed = await db.CellValues.Where(c => c.PeriodKeyValue == YearAnchor && c.ColumnDefId == columnId)
                .ExecuteUpdateAsync(set => set.SetProperty(c => c.ValueRegistryEntryId, permit.Id)).ConfigureAwait(false);
            Assert.Equal(1, changed);
        }

        return permit.Id;
    }

    private static Task<int> TableOfAsync(Ecr.Infrastructure.Persistence.EcrDbContext db, YearScenario s)
        => db.ColumnDefs.AsNoTracking().Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync();

    /// <summary>A calculation of the table that needs September; returns the code of the January column.</summary>
    private async Task<string> RequireSeptemberAsync(YearScenario s, RequiredInputSeverity severity)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var now = DateTime.UtcNow;
        var methodology = new Methodology(EcrCode.Create($"SVA_{Guid.NewGuid():N}"[..16].ToUpperInvariant()), Text("Save answers"));
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, createdByUserId: 1, now);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var tableDefId = await TableOfAsync(db, s).ConfigureAwait(false);
        var months = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableDefId && (c.MonthNumber == 1 || c.MonthNumber == 2))
            .OrderBy(c => c.MonthNumber).ToListAsync().ConfigureAwait(false);
        db.MethodologyRules.Add(version.AddRule(EcrCode.Create("all"), "{}", 100));
        db.MethodologyRequiredInputs.Add(version.AddRequiredInput(s.SepColumnId, severity, hint: null));
        version.Publish(publishedByUserId: 2, "synthetic", new DateOnly(2026, 1, 1), testsPassed: true, now);
        db.CalculationBindings.Add(new CalculationBinding(tableDefId, months[1].Id, methodology.Id, "OUT", "{}"));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return months[0].Code.ToString();
    }
}
