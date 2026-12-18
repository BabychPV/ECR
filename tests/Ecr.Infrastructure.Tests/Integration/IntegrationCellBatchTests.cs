// tests/Ecr.Infrastructure.Tests/Integration/IntegrationCellBatchTests.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Integration;

/// <summary>
/// ✎ D-118 / D-603 (рішення власника 18.12): пакетний режим ЄДИНОГО шляху запису комірок
/// (<see cref="ICellPatcher.ApplyIntegrationBatchAsync"/> → <see cref="PatchCellsHandler.HandleManyAsync"/>).
/// </summary>
/// <remarks>
/// ⛔ Що доводить: (1) пакет зі змішаних екземплярів (відкритий, закритий період, правка людини, поданий аркуш,
/// значення, яке колонка не приймає) дає ТІ САМІ наслідки (записано / лишено людині / відмова з тим самим кодом), той
/// самий стан комірок і той самий журнал <c>aud.CellChange</c> (походження <c>Integration</c>), що й N поштучних викликів
/// на двійниках; відмова одного екземпляра не зупиняє решту. (2) Запис пакета — множинний: значення (MERGE), журнал,
/// «дотик» документів, захоплення рядків, читання рядків і чинних значень — по ОДНІЙ команді на пакет незалежно від N.
/// Усе справжнє й зібране контейнером, як у <c>IntegrationRowUpsertTests</c>.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage5)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Decision", "D-603")]
public sealed class IntegrationCellBatchTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private static readonly AsyncLocal<StrongBox<bool>?> Measuring = new();

    private enum Case
    {
        Open,
        ClosedPeriod,
        ManualEdit,
        SubmittedSheet,
        InvalidValue,
        OpenSecond,
    }

    [Fact]
    public async Task Пакет_змішаних_екземплярів_дає_ті_самі_наслідки_й_стан_що_й_поштучні_виклики()
    {
        Case[] cases = [Case.Open, Case.ClosedPeriod, Case.ManualEdit, Case.SubmittedSheet, Case.InvalidValue, Case.OpenSecond];

        var singles = await ArrangeAsync(cases);
        var batched = await ArrangeAsync(cases);
        try
        {
            await using var provider = BuildProvider();

            var one = new List<(int Applied, string Kept, string? Refusal)>();
            await using (var scope = provider.CreateAsyncScope())
            {
                using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
                var patcher = scope.ServiceProvider.GetRequiredService<ICellPatcher>();
                foreach (var stand in singles.Stands)
                {
                    try
                    {
                        var written = await patcher.ApplyIntegrationAsync(
                            stand.Chain.DocumentId, stand.Chain.TableInstanceId, stand.Chain.PeriodKey, Cells(stand), CancellationToken.None);
                        one.Add(Outcome(written, null));
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        one.Add(Outcome(null, ex));
                    }
                }
            }

            List<(int Applied, string Kept, string? Refusal)> many;
            await using (var scope = provider.CreateAsyncScope())
            {
                using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
                var outcomes = await scope.ServiceProvider.GetRequiredService<ICellPatcher>().ApplyIntegrationBatchAsync(
                    [.. batched.Stands.Select(s => new IntegrationInstanceWrite(
                        s.Chain.DocumentId, s.Chain.TableInstanceId, s.Chain.PeriodKey, Cells(s)))],
                    CancellationToken.None);
                many = [.. outcomes.Select(o => Outcome(o.Written, o.Refusal))];
            }

            Assert.Equal(one, many);

            // Наслідки — ті, яких чекає кожен випадок (інакше рівність двох однаково зламаних шляхів нічого не доводить).
            var seen = string.Join(" | ", many);
            Assert.True(many[0].Applied == 2, seen);
            Assert.True(many[1].Refusal is not null, seen);
            Assert.True(many[2] is { Applied: 1, Kept: "1" }, seen);
            Assert.True(many[3].Refusal is not null, seen);
            Assert.True(many[4].Refusal is not null, seen);
            Assert.True(many[5].Applied == 2, seen);

            for (var i = 0; i < cases.Length; i++)
            {
                Assert.Equal(await StateAsync(singles.Stands[i]), await StateAsync(batched.Stands[i]));
            }
        }
        finally
        {
            await RevokeAsync(singles.RoleId);
            await RevokeAsync(batched.RoleId);
        }
    }

    [Fact]
    public async Task Запис_пакета_одна_команда_значень_журналу_й_дотику_на_будь_яке_N()
    {
        var small = await MeasureAsync(2);
        var large = await MeasureAsync(6);

        foreach (var category in new[] { "MERGE doc.CellValue", "INSERT aud.CellChange", "UPDATE d", "UPDATE r" })
        {
            Assert.True(
                small[category] == 1 && large[category] == 1,
                $"{category}: {small[category]} (N=2) / {large[category]} (N=6)\n{large.Format()}");
        }

        // Чинні значення — однаково на будь-якому N (план патчера + попередні значення обробника).
        foreach (var category in new[] { "SELECT doc.CellValue" })
        {
            Assert.True(small[category] == large[category], $"{category}: {small[category]} / {large[category]}\n{large.Format()}");
        }

        // Решта — сталий внесок документа: контексти прав, замки аркуша, видимість, стан пізньої правки; тут кожен документ
        // ще й зі СВОЇМ шаблоном (метадані версії — 8 читань), у синку PI шаблон один.
        var perInstance = (large.Total - small.Total) / 4.0;
        Assert.True(perInstance <= 26, $"на екземпляр {perInstance}:\n{large.Format()}");
    }

    private async Task<CommandTallySnapshot> MeasureAsync(int documents)
    {
        var arranged = await ArrangeAsync([.. Enumerable.Repeat(Case.Open, documents)]);
        try
        {
            await using var provider = BuildProvider();
            await using var scope = provider.CreateAsyncScope();
            using var author = await scope.ServiceProvider.GetRequiredService<IntegrationActor>().EnterAsync(CancellationToken.None);
            var patcher = scope.ServiceProvider.GetRequiredService<ICellPatcher>();

            using var counter = new SqlClientCommandCounter(new CommandTally(), _ => Measuring.Value is { Value: true });
            var flag = new StrongBox<bool>(true);
            Measuring.Value = flag;
            IReadOnlyList<IntegrationBatchOutcome> outcomes;
            try
            {
                outcomes = await patcher.ApplyIntegrationBatchAsync(
                    [.. arranged.Stands.Select(s => new IntegrationInstanceWrite(
                        s.Chain.DocumentId, s.Chain.TableInstanceId, s.Chain.PeriodKey, Cells(s)))],
                    CancellationToken.None);
            }
            finally
            {
                flag.Value = false;
                Measuring.Value = null;
            }

            Assert.All(outcomes, o => Assert.Equal(2, o.Written?.Applied));
            counter.AssertObserved();
            return counter.Tally.Snapshot();
        }
        finally
        {
            await RevokeAsync(arranged.RoleId);
        }
    }

    private static (int Applied, string Kept, string? Refusal) Outcome(IntegrationWriteResult? written, Exception? refusal)
        => (written?.Applied ?? -1,
            (written?.KeptManual.Count ?? -1).ToString(CultureInfo.InvariantCulture),
            refusal is null ? null : $"{refusal.GetType().Name}:{(refusal as Ecr.Application.Errors.EcrException)?.ErrorCode}");

    /// <summary>Два значення в перший рядок (у випадку відмови перше не вміщається в колонку).</summary>
    private static IReadOnlyList<IntegrationCellValue> Cells(Stand stand)
        => [
            new(stand.RowKey, stand.Chain.ColumnDefIds[0], 11m),
            new(stand.RowKey, stand.Chain.ColumnDefIds[1], stand.Case == Case.InvalidValue ? 1234m : 12m),
        ];

    private sealed record Stand(Case Case, TestDocument Chain, string RowKey);

    private sealed record Arranged(IReadOnlyList<Stand> Stands, int RoleId);

    /// <summary>Ланцюг на кожен випадок: відкритий період; далі — відмінність випадку.</summary>
    private async Task<Arranged> ArrangeAsync(IReadOnlyList<Case> cases)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();

        var role = new Role(
            EcrCode.Create($"B603{Guid.NewGuid():N}"[..16]),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "D-603 batch human (test)" }));
        db.Roles.Add(role);
        var human = new User($"h603_{Guid.NewGuid():N}"[..20], "Test human", AuthProvider.Local);
        human.SetPassword("not-a-real-hash");
        db.Users.Add(human);
        await db.SaveChangesAsync(CancellationToken.None);
        db.RolePermissions.Add(new RolePermission(role.Id, "Document.View"));
        db.RoleAssignments.Add(new RoleAssignment(role.Id, human.Id, principalSid: null));
        await db.SaveChangesAsync(CancellationToken.None);

        var stands = new List<Stand>();
        foreach (var @case in cases)
        {
            var chain = await builder.BuildAsync(columnCount: 2, rowCount: 2);
            var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
            period.TransitionTo(PeriodState.Open, Now);
            db.ResourceGrants.Add(new ResourceGrant(role.Id, ResourceKind.Project, chain.ProjectId, GrantLevel.Write));
            await db.SaveChangesAsync(CancellationToken.None);

            var rowKey = (await db.TableRows
                .Where(r => r.PeriodKeyValue == chain.PeriodKey.Value && r.Id == chain.RowIds[0])
                .Select(r => r.RowKey)
                .SingleAsync()).Value;
            var stand = new Stand(@case, chain, rowKey);

            switch (@case)
            {
                case Case.ManualEdit:
                    await HumanWriteAsync(stand, human.Id);
                    break;
                case Case.ClosedPeriod:
                    period.TransitionTo(PeriodState.Closed, Now);
                    await db.SaveChangesAsync(CancellationToken.None);
                    break;
                case Case.SubmittedSheet:
                    var approval = new ApprovalState(chain.DocumentId, chain.SheetDefId, chain.PeriodKey.Value);
                    approval.Submit(userId: human.Id, Now);
                    db.ApprovalStates.Add(approval);
                    await db.SaveChangesAsync(CancellationToken.None);
                    break;
                case Case.InvalidValue:
                    // Колонка на дві цифри: 1234 не вміщається — відмова обробника ECR-CELL-0422 (вердикт про дані).
                    await ExecuteAsync(
                        $"UPDATE cfg.ColumnDef SET Precision = 2, Scale = 0 WHERE Id = {chain.ColumnDefIds[1]};");
                    break;
            }

            stands.Add(stand);
        }

        return new Arranged(stands, role.Id);
    }

    /// <summary>Правка людини (UserEdit) першої колонки першого рядка через той самий обробник.</summary>
    private async Task HumanWriteAsync(Stand stand, int humanId)
    {
        await using var provider = BuildProvider();
        await using var scope = provider.CreateAsyncScope();
        using var author = scope.ServiceProvider.GetRequiredService<JobActorScope>()
            .Enter(new JobActor(humanId, "human", "en", [], Guid.NewGuid().ToString("N")));

        var rows = await scope.ServiceProvider.GetRequiredService<IRowStore>()
            .GetRowsAsync(stand.Chain.TableInstanceId, stand.Chain.PeriodKey, CancellationToken.None);
        var code = await ScalarAsync($"SELECT Code FROM cfg.ColumnDef WHERE Id = {stand.Chain.ColumnDefIds[0]}");

        await scope.ServiceProvider.GetRequiredService<PatchCellsHandler>().HandleAsync(
            new PatchCellsRequest(
                stand.Chain.TableInstanceId, stand.Chain.PeriodKey.Value, CellChangeOrigins.UserEdit,
                [new PatchRow(stand.RowKey, rows.Single(r => r.RowKey == stand.RowKey).RowVersion, [new PatchCell((string)code!, 42m)])]),
            CancellationToken.None);
    }

    /// <summary>Значення комірок екземпляра й журнал документа (без часу й ідентифікаторів).</summary>
    private async Task<string> StateAsync(Stand stand)
    {
        var cells = await ScalarAsync(
            "SELECT STRING_AGG(CONCAT(r.RowDefId, N':', c.Ordinal, N'=', v.ValueNumeric, N'/', v.ValueString), N';') "
            + "WITHIN GROUP (ORDER BY r.RowDefId, c.Ordinal) "
            + "FROM doc.CellValue v JOIN doc.TableRow r ON r.PeriodKey = v.PeriodKey AND r.Id = v.TableRowId "
            + "JOIN cfg.ColumnDef c ON c.Id = v.ColumnDefId "
            + $"WHERE r.PeriodKey = {stand.Chain.PeriodKey.Value} AND r.TableInstanceId = {stand.Chain.TableInstanceId}");
        var audit = await ScalarAsync(
            "SELECT STRING_AGG(CONCAT(Origin, N':', NewValue), N';') WITHIN GROUP (ORDER BY Id) "
            + $"FROM aud.CellChange WHERE DocumentId = {stand.Chain.DocumentId}");
        var touched = await ScalarAsync(
            $"SELECT CASE WHEN ModifiedByUserId = CreatedByUserId THEN 0 ELSE 1 END FROM doc.Document WHERE Id = {stand.Chain.DocumentId}");
        return $"{cells}|{audit}|{Convert.ToString(touched, CultureInfo.InvariantCulture)}";
    }

    /// <summary>Контейнер як у проді: застосунок + інфраструктура + обгортка автора задачі.</summary>
    private ServiceProvider BuildProvider()
    {
        var configuration = Substitute.For<IConfiguration>();
        configuration[Arg.Any<string>()].Returns((string?)null);
        var connectionStrings = Substitute.For<IConfigurationSection>();
        connectionStrings["Ecr"].Returns(sql.ConnectionString);
        configuration.GetSection("ConnectionStrings").Returns(connectionStrings);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddEcrApplication();
        services.AddEcrInfrastructure(configuration);
        services.AddScoped<JobActorScope>();
        services.AddScoped<ICurrentUser>(sp => new JobAwareCurrentUser(new NoHttpRequestUser(), sp.GetRequiredService<JobActorScope>()));

        // ⚠ Черга перерахунку — підробка (див. IntegrationRowUpsertTests).
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        return services.BuildServiceProvider();
    }

    private Task RevokeAsync(int roleId)
        => ExecuteAsync(
            $"DELETE FROM sec.ResourceGrant WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.RolePermission WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.RoleAssignment WHERE RoleId = {roleId}; "
            + $"DELETE FROM sec.Role WHERE Id = {roleId};");

    private async Task<object?> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    private async Task ExecuteAsync(string statement)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = statement;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
