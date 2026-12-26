using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Security;
using Ecr.Scripting;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;
using Xunit.Abstractions;

namespace Ecr.Api.Tests;

/// <summary>
/// The number itself, for every change whose recalculation is queued after its commit: the change is saved, its recalculation cannot be
/// queued, and somebody approves a submitted sheet that depends on it. When the queue works again, the approved number is compared with
/// the one of a full recalculation.
/// </summary>
/// <remarks>
/// Two shapes. A template formula: the approved sheet reads another sheet, which reads the changed data (the approval calculates the
/// formulas of its own sheet only, so a direct reader is always right). A methodology: template formulas do not see its results, so
/// the approved sheet is the one that shows them (the approval calculates no methodology).
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Card", "integ-recalc-self-heal")]
public sealed partial class PendingChangeNumberTests(PendingChangeNumberTests.OwnDatabase database, ITestOutputHelper output)
    : IClassFixture<PendingChangeNumberTests.OwnDatabase>
{
    private const string Password = "Pending-Change-Number-1!";
    private static readonly string[] Permissions = ["Document.View", "GasComposition.View", "GasComposition.Edit"];
    private const string OutputCode = "OUT";
    private const int PeriodKeyValue = 202601;
    private static readonly PeriodKey January = new(PeriodKeyValue);
    private static readonly DateTime Before = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(120);
    private readonly SqlServerFixture sql = database.Sql;

    /// <summary>What stands between the changed data and the approved number.</summary>
    public enum Middle
    {
        /// <summary>A template formula of another sheet.</summary>
        Formula,

        /// <summary>A methodology; the document is recalculated by itself after an edit.</summary>
        Methodology,

        /// <summary>A methodology of a document above the row limit of the automatic recalculation after an edit.</summary>
        MethodologyOfHeavyDocument,
    }

    /// <summary>A database of its own: intents and jobs of other classes would be waited for here.</summary>
    public sealed class OwnDatabase : IAsyncLifetime
    {
        public SqlServerFixture Sql { get; } = SqlServerFixture.WithOwnDatabase("_pendnum");

        public Task InitializeAsync() => Sql.InitializeAsync();

        public Task DisposeAsync() => Sql.DisposeAsync();
    }

    /// <summary>A formula cell, the only row of its sheet.</summary>
    private sealed record Cell(int SheetDefId, int ColumnDefId, long RowId);

    /// <param name="Doc">Document; its first sheet holds the changed data.</param>
    /// <param name="Kind">What stands in between.</param>
    /// <param name="Read">The sheet that reads the changed data (template formula only).</param>
    /// <param name="Approved">The sheet that reads that sheet (template formula only).</param>
    /// <param name="UserName">Who approves.</param>
    private sealed record World(TestDocument Doc, Middle Kind, Cell? Read, Cell? Approved, string UserName)
    {
        public int ApprovedSheetId => Approved?.SheetDefId ?? Doc.SheetDefId;
    }

    private EcrDbContext Context() => new TestDocumentBuilder(sql.ConnectionString).CreateContext();

    // -- flow -------------------------------------------------------------

    /// <summary>
    /// Change with a failed enqueue - approval - the queue works, everything that waits is done - approval again if it was refused -
    /// full recalculation.
    /// </summary>
    /// <param name="w">World.</param>
    /// <param name="failing">Job whose first enqueue fails; <c>null</c> - the queue works.</param>
    /// <param name="change">The change, in an application whose queue only stores.</param>
    /// <param name="expected">The number of a full recalculation after the change.</param>
    /// <param name="refusalKey">Message key of the refusal while the recalculation is not queued; <c>null</c> - not checked.</param>
    /// <param name="approveAfterJobs">The first approval comes only when the queue has run empty, as when nobody is in a hurry.</param>
    /// <param name="submitAfter">The sheet is submitted after the change (a submitted sheet gets no new rows).</param>
    private async Task AssertApprovedNumberAsync(
        World w, Type? failing, Func<EcrApiFactory, Task> change, decimal expected, bool submitAfter = false, string? refusalKey = null,
        bool approveAfterJobs = false)
    {
        if (!submitAfter)
        {
            await SubmitAsync(w).ConfigureAwait(false);
        }

        await using var db = Context();
        var old = await NumberAsync(db, w).ConfigureAwait(false);

        var plan = failing is null ? null : new FailFirstEnqueue.Plan(failing);
        using (var changing = FailFirstEnqueue.StoppedQueueHost(sql, plan))
        {
            try
            {
                await change(changing).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("injected:", StringComparison.Ordinal))
            {
                output.WriteLine("the change reported the failed enqueue");
            }
        }

        var intents = await db.RecalcOutbox.CountAsync(i => i.DispatchedAt == null).ConfigureAwait(false);
        if (submitAfter)
        {
            await SubmitAsync(w).ConfigureAwait(false);
        }

        // What the change left in the queue, and what became of it.
        var jobs = await JobsAsync(db).ConfigureAwait(false);
        output.WriteLine($"queued by the change: {string.Join("; ", jobs.Select(j => $"{j.TargetKey} {j.State}"))}");
        if (approveAfterJobs)
        {
            using var worker = WorkingHost(w.Kind);
            using var started = worker.CreateClient();
            await SettledAsync(db).ConfigureAwait(false);
            var done = await JobsAsync(db, [.. jobs.Select(j => j.JobId)]).ConfigureAwait(false);
            output.WriteLine($"after the queue ran: {string.Join("; ", done.Select(j => $"{j.TargetKey} {j.State}"))}");
            Assert.All(
                done.Where(j => j.TargetKey?.Contains("RecalculationJob~", StringComparison.Ordinal) == true),
                j => Assert.Equal("Succeeded", j.State));
        }

        HttpStatusCode early;
        string refusal;
        using (var waiting = FailFirstEnqueue.StoppedQueueHost(sql, plan: null))
        using (var approver = await SignInAsync(waiting, w.UserName).ConfigureAwait(false))
        using (var response = await ApproveAsync(approver, w).ConfigureAwait(false))
        {
            early = response.StatusCode;
            refusal = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        using var healed = WorkingHost(w.Kind);
        using var client = await SignInAsync(healed, w.UserName).ConfigureAwait(false);
        await DispatchAsync(healed, db).ConfigureAwait(false);
        await SettledAsync(db).ConfigureAwait(false);
        var late = early;
        if (early != HttpStatusCode.NoContent)
        {
            using var response = await ApproveAsync(client, w).ConfigureAwait(false);
            late = response.StatusCode;
            refusal += "\n" + await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        await RecalculateAsync(healed, w).ConfigureAwait(false);
        await SettledAsync(db).ConfigureAwait(false);

        var approved = await NumberAsync(db, w).ConfigureAwait(false);
        var read = w.Read is { } cell ? await CellAsync(db, cell).ConfigureAwait(false) : null;
        var status = await db.ApprovalStates.AsNoTracking()
            .Where(a => a.DocumentId == w.Doc.DocumentId && a.SheetDefId == w.ApprovedSheetId)
            .Select(a => a.Status).SingleAsync().ConfigureAwait(false);
        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"failed enqueues {plan?.Failures}, waiting intents {intents}; early approval {early}, late {late}; sheet {status}; before {old}; approved {approved}; the sheet it reads {read}; full recalculation {expected}");
        output.WriteLine(summary);
        output.WriteLine(refusal);
        Assert.True(status == DocumentStatus.Approved, $"{summary}\n{refusal}\n{healed.ErrorsText}");
        Assert.True(approved == expected && (w.Read is null || read == expected), $"{summary}\n{refusal}");
        Assert.True(plan is null || plan.Failures == 1 || intents > 0, $"The change queued nothing, so nothing is proven. {summary}");
        if (refusalKey is not null)
        {
            Assert.True(early == HttpStatusCode.UnprocessableEntity, summary);
            Assert.Contains(refusalKey, refusal, StringComparison.Ordinal);
        }
    }

    /// <summary>The real queue in the database with its worker, as in production.</summary>
    private EcrApiFactory WorkingHost(Middle kind) => new(sql)
    {
        Settings = new Dictionary<string, string>
        {
            ["Jobs:Queue:Mode"] = "Database",
            [EditAutoRecalculation.MaxRowsKey] = kind == Middle.MethodologyOfHeavyDocument ? "1" : "0",
        },
    };

    /// <summary>The live jobs, or those with the given ids.</summary>
    private static async Task<IReadOnlyList<(string JobId, string? TargetKey, string State)>> JobsAsync(EcrDbContext db, string[]? ids = null)
    {
        var rows = await db.JobProgresses.AsNoTracking()
            .Where(j => ids == null ? j.State == "Queued" || j.State == "Running" : ids.Contains(j.JobId))
            .Select(j => new { j.JobId, j.TargetKey, j.State }).ToListAsync().ConfigureAwait(false);
        return [.. rows.Select(j => (j.JobId, j.TargetKey, j.State))];
    }

    /// <summary>Targets of the live jobs that name the document, and of those that name documents of its project.</summary>
    private static async Task<IReadOnlyList<string>> JobsOfAsync(EcrDbContext db, TestDocument doc)
        => [.. (await JobsAsync(db).ConfigureAwait(false)).Select(j => j.TargetKey ?? "?")
            .Where(k => k.Contains(FormattableString.Invariant($"~doc{doc.DocumentId}"), StringComparison.Ordinal)
                        || k.Contains(FormattableString.Invariant($"~project{doc.ProjectId}-"), StringComparison.Ordinal))];

    private static async Task DispatchAsync(EcrApiFactory app, EcrDbContext db)
    {
        foreach (var id in await db.RecalcOutbox.AsNoTracking().Where(i => i.DispatchedAt == null).Select(i => i.Id).ToListAsync().ConfigureAwait(false))
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IRecalcOutbox>()
                .DispatchNowAsync(new RecalcIntentRef(id), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task RecalculateAsync(EcrApiFactory app, World w)
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICalculationTrigger>()
            .RequestAsync(w.Doc.DocumentId, w.Doc.PeriodKey, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Waits until no recalculation is queued or runs for two seconds.</summary>
    private static async Task SettledAsync(EcrDbContext db)
    {
        var until = DateTime.UtcNow + Deadline;
        for (var quiet = 0; quiet < 8;)
        {
            Assert.True(DateTime.UtcNow < until, "The recalculations have not ended.");
            await Task.Delay(250).ConfigureAwait(false);
            var live = await db.Database.SqlQuery<int>($"""
                SELECT COUNT(*) AS Value FROM itg.JobProgress WHERE [State] IN (N'Queued', N'Running') AND JobCode LIKE N'%RecalculationJob'
                """).SingleAsync().ConfigureAwait(false);
            quiet = live == 0 ? quiet + 1 : 0;
        }
    }

    private static Task<HttpResponseMessage> ApproveAsync(HttpClient client, World w)
        => client.PostAsJsonAsync(
            new Uri(FormattableString.Invariant($"/api/v1/documents/{w.Doc.DocumentId}/approve"), UriKind.Relative),
            new { sheetDefId = w.ApprovedSheetId, periodKey = PeriodKeyValue, approved = true, reason = (string?)null });

    private static async Task<HttpClient> SignInAsync(EcrApiFactory app, string userName)
    {
        var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync(
            new Uri("/api/v1/login/local", UriKind.Relative), new { userName, password = Password }).ConfigureAwait(false);
        Assert.True(login.IsSuccessStatusCode, $"{login.StatusCode}: {app.ErrorsText}");
        return client;
    }

    // -- reads ------------------------------------------------------------

    /// <summary>The number of the approved sheet: its formula cell, or the current results of the methodology.</summary>
    private static async Task<decimal?> NumberAsync(EcrDbContext db, World w)
    {
        if (w.Approved is { } cell)
        {
            return await CellAsync(db, cell).ConfigureAwait(false);
        }

        var rows = await new CalculationResultStore(db, new TestClock(DateTime.UtcNow))
            .ReadCurrentAsync(w.Doc.DocumentId, PeriodKeyValue, CancellationToken.None).ConfigureAwait(false);
        return rows.Where(r => r.OutputCode == OutputCode).Sum(r => (decimal?)r.Value);
    }

    private static Task<decimal?> CellAsync(EcrDbContext db, Cell cell)
        => db.CellValues.AsNoTracking()
            .Where(c => c.PeriodKeyValue == PeriodKeyValue && c.TableRowId == cell.RowId && c.ColumnDefId == cell.ColumnDefId)
            .Select(c => c.ValueNumeric)
            .SingleOrDefaultAsync();

    // -- world ------------------------------------------------------------

    /// <summary>
    /// The sheets or the methodology that depend on <paramref name="doc"/>, the published version, the open month and the user.
    /// </summary>
    /// <param name="doc">Document with the table of the changed data.</param>
    /// <param name="kind">What stands in between.</param>
    /// <param name="formula">Template formula over the changed data, given the address prefix of its table.</param>
    /// <param name="script">Script expression of a row over the changed data.</param>
    /// <param name="old">The number before the change.</param>
    /// <param name="registries">Registries the formula and the script read.</param>
    private async Task<World> FinishAsync(
        TestDocument doc, Middle kind, Func<string, string> formula, string script, decimal old, params int[] registries)
    {
        await using var db = Context();
        var table = await db.TableDefs.Where(t => t.Id == doc.TableDefId).Select(t => t.Code).SingleAsync().ConfigureAwait(false);
        if (!await db.DocumentSheets.AnyAsync(s => s.DocumentId == doc.DocumentId && s.SheetDefId == doc.SheetDefId).ConfigureAwait(false))
        {
            db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, doc.SheetDefId));
        }

        Cell? read = null;
        Cell? approved = null;
        if (kind == Middle.Formula)
        {
            read = await AddFormulaSheetAsync(db, doc, "MID", formula($"[{doc.SheetCode}].[{table}]"), old, registries).ConfigureAwait(false);
            approved = await AddFormulaSheetAsync(db, doc, "RDR", "[MID].[T_MID].[R1].[F_MID]", old).ConfigureAwait(false);
        }
        else
        {
            await AddMethodologyAsync(db, doc, table, script, registries).ConfigureAwait(false);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        var store = new TemplateVersionStore(db);
        var version = await store.GetWithStructureAsync(doc.TemplateVersionId, CancellationToken.None).ConfigureAwait(false);
        await store.ReplaceFormulaDependenciesAsync(
                doc.TemplateVersionId,
                Ecr.Application.Templates.PublishChecks.Dependencies(version, new RealFormulaEngine()),
                CancellationToken.None)
            .ConfigureAwait(false);
        version.Publish(1, Before);

        // January was closed and is open again for a correction, whatever the date of the run is.
        var now = DateTime.UtcNow;
        var project = await db.Projects.Include(p => p.Periods).SingleAsync(p => p.Id == doc.ProjectId).ConfigureAwait(false);
        project.Activate(Before);
        foreach (var period in project.Periods)
        {
            period.AdvanceTo(PeriodState.Closed, Before);
            period.Reopen(now.AddDays(1), "correction", now);
        }

        await db.SaveChangesAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE doc.Project SET WindowOffsetDays = {Project.MaxWindowOffsetDays} WHERE Id = {doc.ProjectId}").ConfigureAwait(false);
        var world = new World(doc, kind, read, approved, await NewUserAsync(db, doc.ProjectId).ConfigureAwait(false));
        await db.Database.ExecuteSqlAsync($"DELETE FROM itg.RecalcOutbox").ConfigureAwait(false);

        // The results of a methodology before the change come from a real run.
        if (kind != Middle.Formula)
        {
            using var app = WorkingHost(Middle.Methodology);
            using var client = app.CreateClient();
            await RecalculateAsync(app, world).ConfigureAwait(false);
            await SettledAsync(db).ConfigureAwait(false);
            Assert.True((await NumberAsync(db, world).ConfigureAwait(false) ?? 0m) == old, app.ErrorsText);
        }

        return world;
    }

    private async Task SubmitAsync(World w)
    {
        await using var db = Context();
        var state = new ApprovalState(w.Doc.DocumentId, w.ApprovedSheetId, PeriodKeyValue);
        state.Submit(1, DateTime.UtcNow);
        db.ApprovalStates.Add(state);
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private async Task<Cell> AddFormulaSheetAsync(
        EcrDbContext db, TestDocument doc, string code, string expression, decimal old, params int[] registries)
    {
        var sheet = new SheetDef(doc.TemplateVersionId, EcrCode.Create(code), Name(code), 90);
        db.SheetDefs.Add(sheet);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var table = new TableDef(sheet.Id, EcrCode.Create($"T_{code}"), Name(code), 1, TableLayoutKind.PerPeriodInstance, TableRowMode.Fixed);
        db.TableDefs.Add(table);
        await db.SaveChangesAsync().ConfigureAwait(false);
        var column = new ColumnDef(table.Id, EcrCode.Create($"F_{code}"), Name(code), 1, CellDataType.Formula);
        db.ColumnDefs.Add(column);
        db.RowDefs.Add(new RowDef(table.Id, RowKey.Create("R1"), 1, Name("R1"), RowKind.Item));
        await db.SaveChangesAsync().ConfigureAwait(false);
        var formula = new FormulaDef(table.Id, FormulaScope.Column, expression, ExpressionDialect.Template);
        formula.AssignColumn(column.Id);
        db.FormulaDefs.Add(formula);
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.RegistryUses.AddRange(registries.Select(r => RegistryUse.ForTemplateFormula(formula.Id, r, null)));

        var loader = new BulkCellLoader(sql.ConnectionString, 1000);
        var instance = await loader.ReserveIdsAsync("doc.TableInstanceSeq", 1, CancellationToken.None).ConfigureAwait(false);
        var row = await loader.ReserveIdsAsync("doc.TableRowSeq", 1, CancellationToken.None).ConfigureAwait(false);
        db.TableInstances.Add(new TableInstance(January, instance, doc.DocumentId, table.Id, Before));
        db.TableRows.Add(new TableRow(January, row, instance, RowKey.Create("R1"), 1, Before));
        db.DocumentSheets.Add(new DocumentSheet(doc.DocumentId, sheet.Id));
        await db.SaveChangesAsync().ConfigureAwait(false);
        db.CellValues.Add(new CellValue(
            new CellAddress(January, row, column.Id), table.Id, new CellValueData { ValueNumeric = old, IsCalculated = true }));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return new Cell(sheet.Id, column.Id, row);
    }

    /// <summary>A published script methodology over the rows of the table, bound to a column of it.</summary>
    private static async Task AddMethodologyAsync(EcrDbContext db, TestDocument doc, string table, string script, int[] registries)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var column = new ColumnDef(doc.TableDefId, EcrCode.Create($"X_{tag}"), Name("X"), 60, CellDataType.Calculated);
        var methodology = new Methodology(EcrCode.Create($"PCN_{tag}"), Name("script"));
        db.ColumnDefs.Add(column);
        db.Methodologies.Add(methodology);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var text = $"rows from {table};\noutput {OutputCode}: kg = {script};";
        var compiled = ScriptCompiler.Compile(text, new ScriptCompileOptions(NumericMode.Strict, IsLibrary: false));
        Assert.True(compiled.IsSuccess, string.Join("; ", compiled.Diagnostics.Select(d => d.Message)));
        var version = new MethodologyVersion(methodology.Id, "1.0", CalculationLevel.Configuration, 1, Before, MethodologyEngine.Script);
        version.SetModes(NumericMode.Strict, CalendarMode.Actual, Ecr.Domain.Enums.TraceLevel.Full);
        version.SetScript(text, ScriptCompiler.Hash(text));
        version.Publish(2, "test", new DateOnly(2026, 1, 1), testsPassed: true, Before);
        db.MethodologyVersions.Add(version);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var unitId = await db.Units.AsNoTracking().OrderBy(u => u.Id).Select(u => u.Id).FirstAsync().ConfigureAwait(false);
        var result = new MethodologyOutput(version.Id, EcrCode.Create(OutputCode), unitId, 1);
        result.SetPerSubstance(false);
        db.MethodologyOutputs.Add(result);
        db.CalculationBindings.Add(new CalculationBinding(doc.TableDefId, column.Id, methodology.Id, OutputCode, "{}"));
        db.MethodologyReadTables.AddRange(compiled.Script!.ReadTables.Select(code => new MethodologyReadTable(version.Id, code)));
        db.RegistryUses.AddRange(registries.Select(r => RegistryUse.ForMethodologyFormula(version.Id, "script", r, null)));
        await db.SaveChangesAsync().ConfigureAwait(false);
    }

    private static async Task<string> NewUserAsync(EcrDbContext db, int projectId, params string[] permissions)
    {
        var name = $"pcn_{Guid.NewGuid():N}"[..20];
        var user = new User(name, name, AuthProvider.Local);
        user.SetPassword(new PasswordHasher().Hash(Password));
        db.Users.Add(user);
        var role = new Role(EcrCode.Create($"R{Guid.NewGuid():N}"[..12].ToUpperInvariant()), Name("Approver"));
        db.Roles.Add(role);
        await db.SaveChangesAsync().ConfigureAwait(false);

        db.RolePermissions.AddRange(
            (permissions.Length == 0 ? Permissions : permissions).Select(p => new RolePermission(role.Id, p)));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, user.Id, null));
        db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, projectId, GrantLevel.Manage));
        await db.SaveChangesAsync().ConfigureAwait(false);
        return name;
    }

    private static async Task<string> ColumnCodeAsync(EcrDbContext db, int columnId)
        => await db.ColumnDefs.Where(c => c.Id == columnId).Select(c => c.Code).SingleAsync().ConfigureAwait(false);

    private static async Task RunJobAsync<TJob>(EcrApiFactory app, object payload)
        where TJob : notnull, IBackgroundJob
    {
        await using var scope = app.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TJob>()
            .ExecuteAsync(payload, Substitute.For<IJobProgress>(), CancellationToken.None).ConfigureAwait(false);
    }

    private static LocalizedText Name(string value) => new(new Dictionary<string, string> { ["en"] = value });
}
