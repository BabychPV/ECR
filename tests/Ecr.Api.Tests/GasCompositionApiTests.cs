// tests/Ecr.Api.Tests/GasCompositionApiTests.cs
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ecr.Application.GasComposition;
using Ecr.Application.Registries;
using Ecr.Application.Registries.Flert;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// Сторінка «Склад газу» (D-610, людина 24.11) через справжній HTTP-шлях: права, повний цикл потік → кейс → версії
/// (вставка обрізає, перенесення тягне сусіда, видалення продовжує попередню), журнал, заборона
/// загальних редакторів довідників, імпорт лише в порожню базу.
/// </summary>
/// <remarks>
/// ⚠ База тестів спільна (<c>EcrTest_*</c>): довідники <c>STREAM</c>/<c>STREAM_CASE</c>/<c>GAS_COMPOSITION</c> можуть уже мати
/// записи інших прогонів — тести працюють лише зі своїм потоком (назва з GUID) і не рахують чужих.
/// <para>
/// Мутаційні докази (локально, не в коміті): (1) прибрати <c>PermissionCheck.RequireAsync(… Edit …)</c> у
/// <c>RequireEditAsync</c> → <c>Без_Edit_зміни_403_а_перегляд_200</c> червоний; (2) у <c>CreateVersionAsync</c> не
/// застосовувати <c>plan.Adjustments</c> → <c>Повний_цикл_версій_потоку</c> червоний (409 перетину ключа у вікні);
/// (3) прибрати гілку <c>IsGasCompositionRegistry</c> у <c>ExternalRegistryGuard</c> →
/// <c>Загальний_редактор_довідника_відмовляє_для_складу_газу</c> червоний.
/// </para>
/// </remarks>
[Collection("SqlServer")]
public sealed partial class GasCompositionApiTests(SqlServerFixture sql)
{
    private const string Password = "Gas-Composition-Api-2026!";

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Без_Edit_зміни_403_а_перегляд_200()
    {
        using var app = new EcrApiFactory(sql);
        using var viewer = await SignedInAsync(app, ["GasComposition.View"]);

        using var list = await viewer.GetAsync(Url("streams"));
        Assert.True(list.StatusCode == HttpStatusCode.OK, $"{list.StatusCode}: {await list.Content.ReadAsStringAsync()} | {app.ErrorsText}");
        var root = JsonDocument.Parse(await list.Content.ReadAsStringAsync()).RootElement;
        Assert.False(root.GetProperty("canEdit").GetBoolean());
        Assert.False(root.GetProperty("canImport").GetBoolean());

        using var components = await viewer.GetAsync(Url("components"));
        Assert.Equal(HttpStatusCode.OK, components.StatusCode);

        using var create = await viewer.PostAsJsonAsync(Url("streams"), Stream("viewer"));
        Assert.Equal(HttpStatusCode.Forbidden, create.StatusCode);

        using var import = await viewer.PostAsync(Url("import"), null);
        Assert.Equal(HttpStatusCode.Forbidden, import.StatusCode);

        using var none = await SignedInAsync(app, ["Registry.View"]);
        using var denied = await none.GetAsync(Url("streams"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Повний_цикл_версій_потоку()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);

        long eventsBefore;
        await using (var db = Context())
        {
            eventsBefore = await db.Database.SqlQuery<long>($"SELECT CAST(ISNULL(MAX(Id), 0) AS bigint) AS [Value] FROM aud.SecurityEvent").SingleAsync();
        }

        // Потік: Id = найбільший + 1.
        var name = $"Test stream {Guid.NewGuid():N}"[..30];
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream(name)), app);
        var stream = created.GetProperty("stream");
        var streamEntryId = stream.GetProperty("id").GetInt64();
        Assert.True(stream.GetProperty("streamId").GetInt32() > 0);
        Assert.Equal(0, stream.GetProperty("cases").GetArrayLength());

        // Та сама назва й розташування — 409.
        using var duplicate = await editor.PostAsJsonAsync(Url("streams"), Stream(name));
        await AssertProblemAsync(duplicate, HttpStatusCode.Conflict, "err.ECR-REG-0409.gasCompositionStreamNameTaken");

        // Перша версія кейсу з 2026-01.
        var first = await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("370 Winter", "2026-01-01", ("Methane", 97m), ("Ethane", 3m))), app);
        var versions = Versions(first, "370 Winter");
        var v1 = Assert.Single(versions);
        Assert.Equal("2026-01-01", v1.GetProperty("validFrom").GetString());
        Assert.Equal(JsonValueKind.Null, v1.GetProperty("validTo").ValueKind);
        Assert.Equal(100m, Dec(v1.GetProperty("sum")));

        // Not from the 1st of a month - 422.
        using var midMonth = await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("370 Winter", "2026-03-15", ("Methane", 100m)));
        await AssertProblemAsync(midMonth, HttpStatusCode.UnprocessableEntity, "err.ECR-REG-0422.gasCompositionMonthStart");

        // The second version from 2026-07 (its sum of 90 is a finding, not a refusal): the first one ends at 2026-07.
        var second = await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("370 Winter", "2026-07-01", ("Methane", 90m))), app);
        versions = Versions(second, "370 Winter");
        Assert.Equal(2, versions.Count);
        Assert.Equal("2026-07-01", versions[0].GetProperty("validTo").GetString());
        var v2Id = versions[1].GetProperty("id").GetInt64();
        Assert.Equal(90m, Dec(versions[1].GetProperty("sum")));

        // Перенесення другої на 2026-05 зі зміною складу: перша тягнеться до 2026-05; Ethane прибрано (рядок вимкнено).
        var moved = await OkAsync(await editor.PutAsJsonAsync(Url($"versions/{v2Id}"),
            Update("2026-05-01", ("Methane", 99.8m), ("H2S", 0.2m))), app);
        versions = Versions(moved, "370 Winter");
        Assert.Equal("2026-05-01", versions[0].GetProperty("validTo").GetString());
        Assert.Equal("2026-05-01", versions[1].GetProperty("validFrom").GetString());
        var components = versions[1].GetProperty("components").EnumerateArray()
            .ToDictionary(c => c.GetProperty("code").GetString()!, c => Dec(c.GetProperty("molPct")));
        Assert.Equal(2, components.Count);
        Assert.Equal(0.2m, components["H2S"]);

        // Версія з тією ж датою — 409.
        using var taken = await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("370 Winter", "2026-05-01", ("Methane", 100m)));
        await AssertProblemAsync(taken, HttpStatusCode.Conflict, "err.ECR-REG-0409.gasCompositionDateTaken");

        // Перейменування кейсу — усіх версій.
        var renamed = await OkAsync(await editor.PutAsJsonAsync(Url($"streams/{streamEntryId}/cases"),
            new { from = "370 Winter", to = "370 Winter (rev 2)" }), app);
        Assert.Equal(2, Versions(renamed, "370 Winter (rev 2)").Count);

        // Видалення другої: перша знову відкрита.
        var deleted = await OkAsync(await editor.DeleteAsync(Url($"versions/{v2Id}")), app);
        var left = Assert.Single(Versions(deleted, "370 Winter (rev 2)"));
        Assert.Equal(JsonValueKind.Null, left.GetProperty("validTo").ValueKind);

        // Журнал: подія на кожну дію людини (потік, 2 версії, перенесення, перейменування, видалення версії = 6).
        // ⚠ Колекція "SqlServer" серіалізована — інших писачів журналу між двома замірами немає.
        await using (var db = Context())
        {
            var events = await db.Database
                .SqlQuery<int>($"SELECT COUNT(*) AS [Value] FROM aud.SecurityEvent WHERE EventType = N'GasCompositionChanged' AND Id > {eventsBefore}")
                .SingleAsync();
            Assert.Equal(6, events);
        }

        // Імпорт у непорожню базу — 409.
        using var importer = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit", "Integration.Manage"]);
        using var import = await importer.PostAsync(Url("import"), null);
        await AssertProblemAsync(import, HttpStatusCode.Conflict, "err.ECR-REG-0409.gasCompositionAlreadyImported");

        // Видалення потоку — зникає з переліку.
        var gone = await OkAsync(await editor.DeleteAsync(Url($"streams/{streamEntryId}")), app);
        Assert.Equal(JsonValueKind.Null, gone.GetProperty("stream").ValueKind);
        var list = await OkAsync(await editor.GetAsync(Url("streams")), app);
        Assert.DoesNotContain(list.GetProperty("streams").EnumerateArray(), s => s.GetProperty("id").GetInt64() == streamEntryId);
        using var missing = await editor.GetAsync(Url($"streams/{streamEntryId}"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "D-476")]
    public async Task Загальний_редактор_довідника_відмовляє_для_складу_газу()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit", "Registry.View", "Registry.EditData"]);
        var name = $"Guard stream {Guid.NewGuid():N}"[..30];
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream(name)), app);
        var streamEntryId = created.GetProperty("stream").GetProperty("id").GetInt64();

        using var delete = await editor.DeleteAsync(new Uri($"/api/v1/registries/STREAM/entries/{streamEntryId}", UriKind.Relative));
        await AssertProblemAsync(delete, HttpStatusCode.Conflict, "err.ECR-REG-0409.managedByGasComposition");

        await OkAsync(await editor.DeleteAsync(Url($"streams/{streamEntryId}")), app);
    }

    /// <summary>
    /// H06: a sheet whose formula reads the composition is being approved: the approval holds the sheet and is not committed yet. A change of
    /// the composition of that month at this moment waits for it and is refused like one that comes a second later; the approved number keeps
    /// the composition it was calculated with.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_composition_changed_while_a_month_that_reads_it_is_being_approved_is_refused()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream($"Approved stream {Guid.NewGuid():N}"[..30])), app);
        var streamEntryId = created.GetProperty("stream").GetProperty("id").GetInt64();
        var first = await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Winter", "2026-01-01", ("Methane", 97m))), app);
        var versionId = Assert.Single(Versions(first, "Winter")).GetProperty("id").GetInt64();

        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        var formulaId = await SubmittedReaderAsync(doc);
        try
        {
            await using var approving = Context();
            await using var transaction = await approving.Database.BeginTransactionAsync();
            await new SheetEditGate(approving).EnterSubmitAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey, CancellationToken.None);
            var sheet = await approving.ApprovalStates.SingleAsync(s => s.DocumentId == doc.DocumentId);
            sheet.Approve(1, DateTime.UtcNow);
            await approving.SaveChangesAsync();

            var change = editor.PutAsJsonAsync(Url($"versions/{versionId}"), Update("2026-01-01", ("Methane", 90m)));
            await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(3)));
            await transaction.CommitAsync();

            using var answer = await change;
            await AssertProblemAsync(answer, HttpStatusCode.Conflict, GasCompositionRules.LockedKey);
            var now = await OkAsync(await editor.GetAsync(Url($"streams/{streamEntryId}")), app);
            var version = Assert.Single(Assert.Single(now.GetProperty("cases").EnumerateArray()).GetProperty("versions").EnumerateArray());
            var component = Assert.Single(version.GetProperty("components").EnumerateArray());
            Assert.Equal(97m, Dec(component.GetProperty("molPct")));
        }
        finally
        {
            // The database is shared: an approved month that reads the composition would refuse the changes of the other tests.
            await using var db = Context();
            await db.RegistryUses.Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.SourceId == formulaId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// While a change of the composition waits for one approval, which is taken back in the end, another sheet that reads it is submitted and
    /// its approval begins. The change waits for that one too and is refused: the number was approved with the composition as it was.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_sheet_submitted_while_a_change_of_the_composition_waits_is_waited_for_too()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream($"Second stream {Guid.NewGuid():N}"[..30])), app);
        var streamEntryId = created.GetProperty("stream").GetProperty("id").GetInt64();
        var first = await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Winter", "2026-01-01", ("Methane", 97m))), app);
        var versionId = Assert.Single(Versions(first, "Winter")).GetProperty("id").GetInt64();

        var one = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        var other = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        var registry = await CompositionIdAsync();
        int[] formulas =
        [
            await ReaderAsync(one, registry, "MOL_PCT", submit: true),
            await ReaderAsync(other, registry, "MOL_PCT", submit: false),
        ];
        try
        {
            await using var approvingOne = Context();
            await using var takenBack = await approvingOne.Database.BeginTransactionAsync();
            await new SheetEditGate(approvingOne).EnterSubmitAsync(one.DocumentId, one.SheetDefId, one.PeriodKey, CancellationToken.None);

            var change = editor.PutAsJsonAsync(Url($"versions/{versionId}"), Update("2026-01-01", ("Methane", 90m)));
            await SheetIsWaitedForAsync(change);

            await using var approvingOther = Context();
            var sheet = new ApprovalState(other.DocumentId, other.SheetDefId, other.PeriodKey.Value);
            sheet.Submit(1, DateTime.UtcNow);
            approvingOther.ApprovalStates.Add(sheet);
            await approvingOther.SaveChangesAsync();
            await using var approval = await approvingOther.Database.BeginTransactionAsync();
            await new SheetEditGate(approvingOther)
                .EnterSubmitAsync(other.DocumentId, other.SheetDefId, other.PeriodKey, CancellationToken.None);
            sheet.Approve(1, DateTime.UtcNow);
            await approvingOther.SaveChangesAsync();

            await takenBack.RollbackAsync();
            await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(3)));
            await approval.CommitAsync();

            using var answer = await change;
            await AssertProblemAsync(answer, HttpStatusCode.Conflict, GasCompositionRules.LockedKey);
        }
        finally
        {
            // The database is shared: an approved month that reads the composition would refuse the changes of the other tests.
            await using var db = Context();
            await db.RegistryUses.Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && formulas.Contains(u.SourceId)).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The change has found no month in its way and is about to write; at this moment a sheet that reads the composition is submitted and
    /// approved. The change is asked about once more before its commit and is refused.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_month_approved_after_the_change_was_allowed_refuses_it_before_the_commit()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream($"Late stream {Guid.NewGuid():N}"[..30])), app);
        var streamEntryId = created.GetProperty("stream").GetProperty("id").GetInt64();
        var first = await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Winter", "2026-01-01", ("Methane", 97m))), app);
        var versionId = Assert.Single(Versions(first, "Winter")).GetProperty("id").GetInt64();

        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        var formulaId = await ReaderAsync(doc, await CompositionIdAsync(), "MOL_PCT", submit: false);
        try
        {
            await using var holding = Context();
            await using var lists = await HoldListsAsync(holding);
            var change = editor.PutAsJsonAsync(Url($"versions/{versionId}"), Update("2026-01-01", ("Methane", 90m)));
            await StopsAtItsFirstWriteAsync(holding, change);
            await using (var approving = Context())
            {
                var sheet = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
                sheet.Submit(1, DateTime.UtcNow);
                sheet.Approve(1, DateTime.UtcNow);
                approving.ApprovalStates.Add(sheet);
                await approving.SaveChangesAsync();
            }

            await lists.RollbackAsync();

            using var answer = await change;
            await AssertProblemAsync(answer, HttpStatusCode.Conflict, GasCompositionRules.LockedKey);
            var now = await OkAsync(await editor.GetAsync(Url($"streams/{streamEntryId}")), app);
            var version = Assert.Single(Assert.Single(now.GetProperty("cases").EnumerateArray()).GetProperty("versions").EnumerateArray());
            Assert.Equal(97m, Dec(Assert.Single(version.GetProperty("components").EnumerateArray()).GetProperty("molPct")));
        }
        finally
        {
            // The database is shared: an approved month that reads the composition would refuse the changes of the other tests.
            await using var db = Context();
            await db.RegistryUses.Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.SourceId == formulaId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// A long save of a list of the flares (an import) is under way. Whoever approves a month that reads the list does not wait for it; the
    /// save is refused in the end, because the month was approved with the list as it was.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task An_approval_does_not_wait_for_a_long_save_of_a_flare_list()
        => await OnFlareListAsync(async (editor, list, entry) =>
        {
            var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
            await ReaderAsync(doc, list.Id, "AF_NAME", submit: true);

            await using var holding = Context();
            await using var lists = await HoldListsAsync(holding);
            var change = RenameAsync(editor, list, entry);
            await StopsAtItsFirstWriteAsync(holding, change);

            await using (var approving = Context())
            {
                await using var approval = await approving.Database.BeginTransactionAsync();
                var waited = await Record.ExceptionAsync(() => new SheetEditGate(approving, new SheetEditGatePolicy(TimeSpan.FromSeconds(2)))
                    .EnterSubmitAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey, CancellationToken.None));
                Assert.True(waited is null, $"The approval waits for the save of the list: {waited?.Message}");
                var sheet = await approving.ApprovalStates.SingleAsync(s => s.DocumentId == doc.DocumentId);
                sheet.Approve(1, DateTime.UtcNow);
                await approving.SaveChangesAsync();
                await approval.CommitAsync();
            }

            await lists.RollbackAsync();

            using var answer = await change;
            await AssertProblemAsync(answer, HttpStatusCode.Conflict, GasCompositionRules.LockedKey);
        });

    /// <summary>The check of the grid while somebody types writes nothing: it answers at once, also while a month is being approved.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_check_of_the_grid_does_not_wait_for_an_approval()
        => await OnFlareListAsync(async (editor, list, entry) =>
        {
            var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
            await ReaderAsync(doc, list.Id, "AF_NAME", submit: true);
            await using var approving = Context();
            await using var approval = await approving.Database.BeginTransactionAsync();
            await new SheetEditGate(approving).EnterSubmitAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey, CancellationToken.None);

            var check = editor.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{list.Code}/entries/batch?dryRun=true", UriKind.Relative),
                new { items = new[] { new { clientRowId = "n", op = "upsert", code = "NEW", values = new Dictionary<string, object?>() } } });
            var waited = await SheetIsWaitedForAsync(check);
            await approval.RollbackAsync();

            using var answer = await check;
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            Assert.False(waited, "A check that writes nothing waits for the approval.");
        });

    /// <summary>A list with the role of the locations of the flares, for one test: one registry holds a role, and it is given back.</summary>
    private async Task OnFlareListAsync(Func<HttpClient, RegistryDef, RegistryEntry, Task> test)
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["Registry.View", "Registry.EditData", "GasComposition.Edit"]);
        await using var arrange = Context();
        var list = new RegistryDef(
            EcrCode.Create($"FLR_{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"), Text("Flares"), isTemporal: false);
        arrange.RegistryDefs.Add(list);
        await arrange.SaveChangesAsync();
        var entry = new RegistryEntry(list.Id, EcrCode.Create("HP"), Text("Before"), 1, DateTime.UtcNow);
        arrange.RegistryEntries.Add(entry);
        await arrange.SaveChangesAsync();

        const string role = FlaringRegistryLock.LocationRole;
        var previous = await arrange.RegistryDefs.Where(d => d.SystemRole == role).Select(d => (int?)d.Id).SingleOrDefaultAsync();
        await SetRoleAsync(arrange, previous, null);
        await SetRoleAsync(arrange, list.Id, role);
        try
        {
            await test(editor, list, entry);
        }
        finally
        {
            await SetRoleAsync(arrange, list.Id, null);
            await SetRoleAsync(arrange, previous, role);
        }
    }

    private static Task<HttpResponseMessage> RenameAsync(HttpClient editor, RegistryDef list, RegistryEntry entry)
        => editor.PostAsJsonAsync(
            new Uri($"/api/v1/registries/{list.Code}/entries", UriKind.Relative),
            new
            {
                id = entry.Id,
                registryDefId = list.Id,
                code = "HP",
                display = new { values = new Dictionary<string, string> { ["en"] = "After" } },
                parentEntryId = (long?)null,
                values = new Dictionary<string, object?>(),
            });

    /// <summary>
    /// Holds the rows of the lists with a role: a save reads and checks, and stops at its first write. The rows themselves (index 1), as the
    /// save takes them by their id: left to choose, the server may read the index of the roles, lock only its keys and stop nobody.
    /// </summary>
    private static async Task<IDbContextTransaction> HoldListsAsync(EcrDbContext holding)
    {
        var transaction = await holding.Database.BeginTransactionAsync();
        await holding.Database.ExecuteSqlRawAsync(
            "DECLARE @id int; SELECT @id = Id FROM cfg.RegistryDef WITH (UPDLOCK, ROWLOCK, INDEX(1)) WHERE SystemRole IS NOT NULL;");
        return transaction;
    }

    /// <summary>The change waits for the rows that <paramref name="holding"/> has; red with the answer when it ended without that.</summary>
    private static async Task StopsAtItsFirstWriteAsync(EcrDbContext holding, Task<HttpResponseMessage> change)
    {
        for (var attempt = 0; attempt < 200 && !change.IsCompleted; attempt++)
        {
            var stopped = await holding.Database
                .SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = @@SPID").SingleAsync();
            if (stopped > 0)
            {
                return;
            }

            await Task.Delay(50);
        }

        if (!change.IsCompleted)
        {
            Assert.Fail("The change has not ended after 10 s, and nobody waits for the lists held here.");
        }

        using var answer = await change;
        Assert.Fail($"The change ended before its first write was stopped: {(int)answer.StatusCode} {await answer.Content.ReadAsStringAsync()}");
    }

    /// <summary><c>true</c> - somebody waits for the lock of a sheet; <c>false</c> - the change ended without that.</summary>
    private async Task<bool> SheetIsWaitedForAsync(Task change)
    {
        await using var db = Context();
        for (var attempt = 0; attempt < 200 && !change.IsCompleted; attempt++)
        {
            var waiting = await db.Database.SqlQueryRaw<int>(
                """
                SELECT COUNT(*) AS Value FROM sys.dm_tran_locks
                 WHERE resource_type = 'APPLICATION' AND request_status = 'WAIT' AND resource_database_id = DB_ID()
                   AND resource_description LIKE '%sheet-edit%'
                """).SingleAsync();
            if (waiting > 0)
            {
                return true;
            }

            await Task.Delay(50);
        }

        return false;
    }

    /// <summary>
    /// The month is being closed: its state is written and not committed yet. A change of the composition of that month at this moment waits
    /// and is refused like one that comes a second later.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_composition_changed_while_a_month_that_reads_it_is_being_closed_is_refused()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["GasComposition.View", "GasComposition.Edit"]);
        var created = await OkAsync(await editor.PostAsJsonAsync(Url("streams"), Stream($"Closed stream {Guid.NewGuid():N}"[..30])), app);
        var streamEntryId = created.GetProperty("stream").GetProperty("id").GetInt64();
        var first = await OkAsync(await editor.PostAsJsonAsync(Url($"streams/{streamEntryId}/versions"),
            Version("Winter", "2026-01-01", ("Methane", 97m))), app);
        var versionId = Assert.Single(Versions(first, "Winter")).GetProperty("id").GetInt64();

        var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
        var formulaId = await ReaderAsync(doc, await CompositionIdAsync(), "MOL_PCT", submit: false);
        try
        {
            await using var closing = Context();
            await using var transaction = await closing.Database.BeginTransactionAsync();
            Assert.Equal(1, await closing.Periods
                .Where(p => p.ProjectId == doc.ProjectId && p.PeriodKeyValue == doc.PeriodKey.Value)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.State, PeriodState.Closed)));

            var change = editor.PutAsJsonAsync(Url($"versions/{versionId}"), Update("2026-01-01", ("Methane", 90m)));
            await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(3)));
            await transaction.CommitAsync();

            using var answer = await change;
            await AssertProblemAsync(answer, HttpStatusCode.Conflict, GasCompositionRules.LockedKey);
        }
        finally
        {
            // The database is shared: a closed month that reads the composition would refuse the changes of the other tests.
            await using var db = Context();
            await db.RegistryUses.Where(u => u.SourceKind == RegistryUse.TemplateFormulaSource && u.SourceId == formulaId).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The same moment for a list of the flares (locations, splits, columns): it is changed in the common editor of registries, and the
    /// approved number was calculated with the old entry. While it waits, it does not keep the list from the others.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "H06")]
    public async Task A_flare_list_changed_while_a_month_that_reads_it_is_being_approved_is_refused()
    {
        using var app = new EcrApiFactory(sql);
        using var editor = await SignedInAsync(app, ["Registry.View", "Registry.EditData", "GasComposition.Edit"]);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await using var arrange = Context();
        var list = new RegistryDef(EcrCode.Create($"FLR_{tag}"), Text("Flares"), isTemporal: false);
        arrange.RegistryDefs.Add(list);
        await arrange.SaveChangesAsync();
        var entry = new RegistryEntry(list.Id, EcrCode.Create("HP"), Text("Before"), 1, DateTime.UtcNow);
        arrange.RegistryEntries.Add(entry);
        await arrange.SaveChangesAsync();

        // One registry holds a role: the test takes it over and gives it back.
        const string role = FlaringRegistryLock.LocationRole;
        var previous = await arrange.RegistryDefs.Where(d => d.SystemRole == role).Select(d => (int?)d.Id).SingleOrDefaultAsync();
        await SetRoleAsync(arrange, previous, null);
        await SetRoleAsync(arrange, list.Id, role);
        try
        {
            var doc = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(rowCount: 1);
            await ReaderAsync(doc, list.Id, "AF_NAME", submit: true);

            await using var approving = Context();
            await using var transaction = await approving.Database.BeginTransactionAsync();
            await new SheetEditGate(approving).EnterSubmitAsync(doc.DocumentId, doc.SheetDefId, doc.PeriodKey, CancellationToken.None);
            var sheet = await approving.ApprovalStates.SingleAsync(s => s.DocumentId == doc.DocumentId);
            sheet.Approve(1, DateTime.UtcNow);
            await approving.SaveChangesAsync();

            var change = editor.PostAsJsonAsync(
                new Uri($"/api/v1/registries/{list.Code}/entries", UriKind.Relative),
                new
                {
                    id = entry.Id,
                    registryDefId = list.Id,
                    code = "HP",
                    display = new { values = new Dictionary<string, string> { ["en"] = "After" } },
                    parentEntryId = (long?)null,
                    values = new Dictionary<string, object?>(),
                });
            if (await SheetIsWaitedForAsync(change))
            {
                await using var others = Context();
                var held = await Record.ExceptionAsync(() => others.Database.ExecuteSqlAsync(
                    $"SET LOCK_TIMEOUT 1000; DECLARE @id int; SELECT @id = Id FROM cfg.RegistryDef WITH (UPDLOCK, ROWLOCK) WHERE Id = {list.Id};"));
                Assert.True(held is null, $"The save that waits for an approval keeps the list from the others: {held?.Message}");
            }

            await transaction.CommitAsync();

            using var answer = await change;
            await AssertProblemAsync(answer, HttpStatusCode.Conflict, GasCompositionRules.LockedKey);
            await using var db = Context();
            Assert.Equal("Before", (await db.RegistryEntries.AsNoTracking().SingleAsync(e => e.Id == entry.Id)).DisplayL10n.Get("en"));
        }
        finally
        {
            await SetRoleAsync(arrange, list.Id, null);
            await SetRoleAsync(arrange, previous, role);
        }
    }

    private static Task<int> SetRoleAsync(EcrDbContext db, int? registryId, string? role)
        => db.RegistryDefs.Where(d => d.Id == registryId).ExecuteUpdateAsync(set => set.SetProperty(d => d.SystemRole, role));

    private static LocalizedText Text(string value) => new(new Dictionary<string, string> { ["en"] = value });

    /// <summary>The sheet of the document has a formula that reads the composition, and is submitted.</summary>
    private async Task<int> SubmittedReaderAsync(TestDocument doc) => await ReaderAsync(doc, await CompositionIdAsync(), "MOL_PCT", submit: true);

    private async Task<int> CompositionIdAsync()
    {
        await using var db = Context();
        return await db.RegistryDefs.Where(d => d.SystemRole == FlertCompositionSchema.CompositionRole).Select(d => d.Id).SingleAsync();
    }

    /// <summary>The sheet of the document has a formula that reads a field of the registry.</summary>
    private async Task<int> ReaderAsync(TestDocument doc, int registryDefId, string field, bool submit)
    {
        await using var db = Context();
        var formula = new FormulaDef(doc.TableDefId, FormulaScope.Column, "1", ExpressionDialect.Template);
        formula.AssignColumn(doc.ColumnDefIds[1]);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync();
        db.RegistryUses.Add(RegistryUse.ForTemplateFormula(formula.Id, registryDefId, field));
        if (submit)
        {
            var sheet = new ApprovalState(doc.DocumentId, doc.SheetDefId, doc.PeriodKey.Value);
            sheet.Submit(1, DateTime.UtcNow);
            db.ApprovalStates.Add(sheet);
        }

        await db.SaveChangesAsync();
        return formula.Id;
    }

    /// <summary>`decimal` на дроті — рядок (`DecimalAsStringJsonConverter`), повної точності.</summary>
    private static decimal Dec(JsonElement value)
        => value.ValueKind == JsonValueKind.String
            ? decimal.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            : value.GetDecimal();

    private static Uri Url(string path) => new($"/api/v1/gas-composition/{path}", UriKind.Relative);

    private static object Stream(string name)
        => new { name, number = "T-1", isOnshore = true, isSour = false, isHmb = false, hmbDoc = (string?)null, group = 1, hidden = false };

    private static object Version(string caseName, string from, params (string Code, decimal Value)[] components)
        => new
        {
            caseName,
            validFrom = from,
            temperatureC = 20m,
            densityOp = (decimal?)null,
            mwHysys = (decimal?)null,
            z = (decimal?)null,
            components = components.Select(c => new { code = c.Code, molPct = c.Value }),
        };

    private static object Update(string from, params (string Code, decimal Value)[] components)
        => new
        {
            validFrom = from,
            temperatureC = 21m,
            densityOp = (decimal?)null,
            mwHysys = (decimal?)null,
            z = (decimal?)null,
            components = components.Select(c => new { code = c.Code, molPct = c.Value }),
        };

    private static List<JsonElement> Versions(JsonElement result, string caseName)
        => [.. result.GetProperty("stream").GetProperty("cases").EnumerateArray()
            .Single(c => c.GetProperty("name").GetString() == caseName)
            .GetProperty("versions").EnumerateArray()];

    private static async Task<JsonElement> OkAsync(HttpResponseMessage response, EcrApiFactory app)
    {
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {text} | {app.ErrorsText}");
            return JsonDocument.Parse(text).RootElement.Clone();
        }
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string messageKey)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{response.StatusCode}: {text}");
        Assert.Contains(messageKey, text, StringComparison.Ordinal);
    }

    private async Task<HttpClient> SignedInAsync(EcrApiFactory app, string[] permissions)
    {
        var name = $"gasc_{Guid.NewGuid():N}"[..20];
        await using (var db = Context())
        {
            var user = new User(name, name, AuthProvider.Local);
            user.SetPassword(new PasswordHasher().Hash(Password));
            db.Users.Add(user);
            await db.SaveChangesAsync();
            var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12]), new LocalizedText(new Dictionary<string, string> { ["en"] = "Gas composition test" }));
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            foreach (var permission in permissions)
            {
                db.RolePermissions.Add(new RolePermission(role.Id, permission));
            }

            db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, principalSid: null));
            await db.SaveChangesAsync();
        }

        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(new Uri("/api/v1/login/local", UriKind.Relative), new { userName = name, password = Password });
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    private EcrDbContext Context()
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).Options);
}
