// tests/Ecr.Infrastructure.Tests/Jobs/LegacyMapConversionSyncTests.cs
using Ecr.Application;
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources.CellBindings;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Tests.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// ✎ D-603 крок 10: «Перевести на прив'язку» наскрізно з синком — legacy-мапінг заповнив комірки, людина змінила одну,
/// перевод: значення не змінюються, людське лишається ручним (позначка PI), повторний синк без нових точок нічого не
/// пише, а нові точки приходять у комірку вже через прив'язку (не через мапінг).
/// </summary>
/// <remarks>
/// Справжній контейнер (застосунок + інфраструктура), справжній патчер і запис. Річний проєкт 2026 (Asia/Atyrau, +05:00):
/// M1 — січень (31 × 24 = 744 щогодинних точки по 1), M2 — лютий (28 × 24 = 672).
/// ⛔ МУТАЦІЇ: (а) не знімати адресат мапінгу (<c>SetMaterialization(null, null)</c>) — після нових точок M1 пише
/// legacy-шлях (мапінг лишився адресатом), і в мапінгу <c>TargetRowKey</c> не <c>null</c>;
/// (б) не ставити позначки людських значень — нові точки переписують M2 з 5 на 672.
/// </remarks>
[Collection("SqlServer")]
public sealed class LegacyMapConversionSyncTests(SqlServerFixture sql)
{
    private static readonly DateTime AfterAll = new(2027, 3, 15, 9, 0, 0, DateTimeKind.Utc);

    /// <summary>Місцева північ 1 січня 2026 (Asia/Atyrau) в UTC.</summary>
    private static readonly DateTime Local2026 = new(2025, 12, 31, 19, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Decision", "D-603")]
    public async Task Перевод_не_змінює_значень_людське_лишається_ручним_наступний_синк_пише_через_прив_язку()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var chain = await builder.BuildAsync(202601, columnCount: 2, rowCount: 1, monthColumns: 12);
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Period SET PeriodEnd = {new DateOnly(2026, 12, 31)} WHERE ProjectId = {chain.ProjectId} AND PeriodKey = {chain.PeriodKey.Value}");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Project SET PeriodKind = {(byte)PeriodKind.Yearly} WHERE Id = {chain.ProjectId}");
        var period = await db.Periods.SingleAsync(p => p.ProjectId == chain.ProjectId && p.PeriodKeyValue == chain.PeriodKey.Value);
        period.TransitionTo(PeriodState.Open, AfterAll);
        await db.SaveChangesAsync();

        var (m1, m2) = (chain.MonthColumnDefIds[0], chain.MonthColumnDefIds[1]);
        var rowKey = await CellSourceBindingTestKit.RowKeyAsync(db, chain, 0);
        var anchorId = await CellSourceBindingTestKit.RawFieldMapAsync(db, chain.ColumnDefIds[1]);
        var entityId = await db.EntityFieldMaps.Where(m => m.Id == anchorId).Select(m => m.SourceEntityId).SingleAsync();

        var tag = Guid.NewGuid().ToString("N")[..8];
        var (fieldJan, fieldFeb) = ($"Jan_{tag}", $"Feb_{tag}");
        var janMap = EntityFieldMap.ToColumn(entityId, fieldJan, m1);
        janMap.SetMaterialization(rowKey, AggregationKind.Sum);
        var febMap = EntityFieldMap.ToColumn(entityId, fieldFeb, m2);
        febMap.SetMaterialization(rowKey, AggregationKind.Sum);
        db.EntityFieldMaps.AddRange(janMap, febMap);
        await db.SaveChangesAsync();

        try
        {
            await PointsAsync(db, entityId, fieldJan, Local2026, 31 * 24);
            await PointsAsync(db, entityId, fieldFeb, Local2026.AddDays(31), 28 * 24);

            await using var provider = BuildProvider();

            // (1) Legacy-синк: обидві комірки — значення PI від інтеграції.
            await RunAsync(provider, entityId, chain);
            Assert.Equal(744m, await CellAsync(chain, m1));
            Assert.Equal(672m, await CellAsync(chain, m2));

            // (2) Людина замінила M2 (журнал — з сітки).
            var userId = await CellSourceBindingTestKit.AnyUserIdAsync(db);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE doc.CellValue SET ValueNumeric = 5
                 WHERE PeriodKey = {chain.PeriodKey.Value} AND TableRowId = {chain.RowIds[0]} AND ColumnDefId = {m2};
                INSERT INTO aud.CellChange
                    (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId,
                     OldValue, NewValue, ChangedByUserId, Origin, IsLateEdit)
                VALUES (SYSUTCDATETIME(), {chain.PeriodKey.Value}, {chain.DocumentId}, {chain.RowIds[0]}, {rowKey},
                        {m2}, N'672', N'5', {userId}, {CellChangeOrigins.UserEdit}, 0);
                """);

            // (3) Перевод сутності.
            ConvertLegacyMapsResult result;
            await using (var scope = provider.CreateAsyncScope())
            {
                result = await Handler(scope.ServiceProvider, chain.ProjectId, userId)
                    .HandleAsync(new ConvertLegacyMapsCommand(entityId, null, null, null, DryRun: false), CancellationToken.None);
            }

            Assert.Equal((2, 2, 1), (result.Convertible, result.Converted, result.ManualCellsKept));
            var febBinding = result.Rows.Single(r => r.FieldMapId == febMap.Id).BindingId!.Value;

            db.ChangeTracker.Clear();
            Assert.All(
                await db.EntityFieldMaps.AsNoTracking().Where(m => m.Id == janMap.Id || m.Id == febMap.Id).ToListAsync(),
                m => Assert.Null(m.TargetRowKey));
            Assert.Equal(744m, await CellAsync(chain, m1));
            Assert.Equal(5m, await CellAsync(chain, m2));
            var mark = await db.CellFormulaOverrides.AsNoTracking()
                .SingleAsync(o => o.PeriodKeyValue == chain.PeriodKey.Value && o.TableRowId == chain.RowIds[0]);
            Assert.Equal((m2, CellOverrideSourceKind.Pi, (int?)febBinding), (mark.ColumnDefId, mark.SourceKind, mark.BindingId));
            Assert.Equal(ConvertLegacyMapsHandler.ManualReason, mark.Reason);

            // (4) Синк без нових точок: значення ті самі — жодного запису в комірки (ні аудиту, ні перерахунку).
            var audit = await AuditCountAsync(chain);
            await RunAsync(provider, entityId, chain);
            Assert.Equal(audit, await AuditCountAsync(chain));
            Assert.Equal(5m, await CellAsync(chain, m2));

            // (5) Нові точки січня — M1 пише прив'язка; M2 — ручне значення, PI лише зберігається.
            await PointsAsync(db, entityId, fieldJan, Local2026.AddMinutes(30), 10);
            await RunAsync(provider, entityId, chain);
            Assert.Equal(754m, await CellAsync(chain, m1));
            Assert.Equal(5m, await CellAsync(chain, m2));
            var values = await db.CellSourceValues.AsNoTracking()
                .Where(v => v.TableInstanceId == chain.TableInstanceId)
                .ToDictionaryAsync(v => v.BindingId, v => v.Value);
            Assert.Equal(672m, values[febBinding]);
            Assert.Contains(754m, values.Values);
        }
        finally
        {
            await db.RawDataPoints.Where(p => p.SourceEntityId == entityId).ExecuteDeleteAsync();
        }
    }

    private static ConvertLegacyMapsHandler Handler(IServiceProvider services, int projectId, int userId)
    {
        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(userId, Arg.Any<CancellationToken>())
            .Returns(new AccessBuilder { UserId = userId }
                .Permission("Integration.Manage")
                .Grant(ResourceKind.Project, projectId, GrantLevel.Manage)
                .Build());
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(userId);
        user.CorrelationId.Returns("d603-step10");

        return new ConvertLegacyMapsHandler(
            services.GetRequiredService<IFieldMapConversionStore>(),
            services.GetRequiredService<ICellSourceBindingStore>(),
            services.GetRequiredService<ICollectionStore>(),
            access,
            user,
            services.GetRequiredService<IUnitOfWork>(),
            services.GetRequiredService<IAuditWriter>(),
            new TestClock(AfterAll),
            services.GetRequiredService<IMonthColumnRouter>());
    }

    private static async Task PointsAsync(EcrDbContext db, int entityId, string field, DateTime firstUtc, int hours)
    {
        var points = Enumerable.Range(0, hours)
            .Select(h => new SourceDataPoint(field, firstUtc.AddHours(h), 1m, null, null, "Good"))
            .ToList();
        var store = new CollectionStore(db, new TestClock(AfterAll));
        var run = await store.StartRunAsync(entityId, firstUtc, firstUtc.AddHours(hours), false, null, CancellationToken.None);
        await store.UpsertRawPointsAsync(run, entityId, points, CancellationToken.None);
    }

    private static async Task RunAsync(ServiceProvider provider, int entityId, TestDocument chain)
    {
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMaterializeCollectedDataJob>().ExecuteAsync(
            new MaterializeTask(
                entityId, chain.ProjectId, chain.DocumentId, chain.TableInstanceId,
                chain.PeriodKey.Value, Local2026, Local2026.AddYears(1)),
            Substitute.For<IJobProgress>(),
            CancellationToken.None);
    }

    /// <summary>Контейнер як у проді (див. <c>MaterializeCellBindingTests</c>): застосунок + інфраструктура + автор задачі.</summary>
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
        services.AddScoped(_ => Substitute.For<IBackgroundJobScheduler>());
        return services.BuildServiceProvider();
    }

    private async Task<decimal?> CellAsync(TestDocument chain, int columnDefId)
        => await ScalarAsync(
            $"SELECT ValueNumeric FROM doc.CellValue WHERE PeriodKey = {chain.PeriodKey.Value} "
            + $"AND TableRowId = {chain.RowIds[0]} AND ColumnDefId = {columnDefId}") is decimal d ? d : null;

    private async Task<int> AuditCountAsync(TestDocument chain)
        => Convert.ToInt32(
            await ScalarAsync($"SELECT COUNT(*) FROM aud.CellChange WHERE DocumentId = {chain.DocumentId}"),
            System.Globalization.CultureInfo.InvariantCulture);

    private async Task<object?> ScalarAsync(string query)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var result = await command.ExecuteScalarAsync();
        return result is DBNull ? null : result;
    }

    /// <summary><c>Ecr.Api.Auth.CurrentUser</c> поза HTTP-запитом.</summary>
    private sealed class NoHttpRequestUser : ICurrentUser
    {
        public int? UserId => null;

        public string? UserName => null;

        public string CorrelationId => throw new InvalidOperationException("ICurrentUser поза запитом.");

        public string Language => "en";

        public IReadOnlyList<string> GroupSids => [];
    }
}
