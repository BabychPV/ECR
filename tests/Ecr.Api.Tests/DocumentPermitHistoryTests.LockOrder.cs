// tests/Ecr.Api.Tests/DocumentPermitHistoryTests.LockOrder.cs
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Ecr.Api.Tests;

/// <summary>
/// ✎ b28 (огляд R3 0cdf21a9c, MED): змішаний пакет поділу — колонка вересня БЕЗ суми (повторна перевірка під замком
/// вересня) і колонка січня З сумою (PATCH, замок січня-якоря) — бере замки аркуша в одному порядку за зростанням періоду.
/// Інакше власник, що бере місяці року за зростанням (дзеркальне створення рядка — X на кожен місяць, <c>RowWriteLock</c>),
/// тримає січень–серпень і чекає вересень, а поділ тримає вересень і чекає січень — дедлок.
/// </summary>
/// <remarks>
/// <para>
/// ⚠ Справжній HTTP-шлях і справжні <c>sp_getapplock</c>. «Інший власник» — окрема транзакція з виняткими замками
/// 209901…209912 за зростанням (<c>SheetEditGate.EnterSubmitAsync</c>, <c>DEADLOCK_PRIORITY HIGH</c> — жертвою дедлоку
/// стає поділ, і червоне детерміноване: 409 замість 200). Вклинюється обгортка замка аркушів: одразу ПІСЛЯ першого
/// спільного замка поділу запускає власника і чекає, доки той візьме січень (до 1,5 с; з фіксом — не візьме, бо січень
/// поділ уже тримає).
/// </para>
/// <para>
/// ⛔ ДОКАЗ ДО ФІКСУ (локально, збірка OK): без попереднього проходу <c>SplitBatchLocks.EnterAsync</c> у
/// <c>SaveCellSplitsHandler</c> поділ падає 409 <c>ECR-DOC-4091</c> на 209901 (жертва дедлоку) — 20/20 червоних; з фіксом —
/// 20/20 зелених. МУТАЦІЯ: у <c>SplitBatchLocks.Plan</c> упорядкувати за спаданням періоду → той самий 409.
/// </para>
/// </remarks>
public sealed partial class DocumentPermitHistoryTests
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "integ-split-lock-order")]
    public async Task Змішаний_пакет_вересень_без_суми_і_січень_із_сумою_не_дає_дедлоку_з_власником_місяців_за_зростанням()
    {
        var s = await ArrangeYearAsync().ConfigureAwait(true);
        try
        {
            var (sheetDefId, _) = await YearSheetAndUserAsync(s).ConfigureAwait(true);
            var (permitCId, janColumnCode) = await AddJanuaryPermitAsync(s).ConfigureAwait(true);
            var race = new GateRace();
            using var app = new EcrApiFactory(sql);
            using var racing = RacingGate(app, race);
            using var client = await SignedInAsync(racing, s.UserName).ConfigureAwait(true);

            // Шкала: A до 14.01, C з 15.01, B з 15.09 — січень і вересень діляться між двома дозволами.
            await AddPermitAsync(client, app, s, permitCId, "2099-01-15").ConfigureAwait(true);
            await AddSeptemberPermitAsync(client, app, s).ConfigureAwait(true);
            var row = await SliceRowAsync(app, client, s, s.AnchorInstanceId).ConfigureAwait(true);

            var owner = new MonthOwner();
            race.AfterFirstSharedLock = async () =>
            {
                owner.Run = Task.Run(() => HoldYearExclusivelyAsync(s.DocumentId, sheetDefId, owner));
                await Task.WhenAny(owner.FirstTaken.Task, Task.Delay(TimeSpan.FromSeconds(1.5))).ConfigureAwait(false);
            };

            var split = await client.PutAsJsonAsync(
                new Uri($"{Base(s.DocumentId)}/splits", UriKind.Relative),
                new
                {
                    periodKey = YearAnchor,
                    items = new[]
                    {
                        new
                        {
                            tableInstanceId = s.AnchorInstanceId,
                            rowKey = s.RowKey,
                            columnCode = s.SepColumnCode,
                            baseVersion = row.GetProperty("rowVersion").GetString(),
                            parts = new decimal?[] { 5m, null },
                            expectedParts = new decimal?[] { null, null },
                        },
                        new
                        {
                            tableInstanceId = s.AnchorInstanceId,
                            rowKey = s.RowKey,
                            columnCode = janColumnCode,
                            baseVersion = row.GetProperty("rowVersion").GetString(),
                            parts = new decimal?[] { 1m, 2m },
                            expectedParts = new decimal?[] { null, null },
                        },
                    },
                }).ConfigureAwait(true);
            var body = await split.Content.ReadAsStringAsync().ConfigureAwait(true);

            Assert.True(race.Fired, "обгортка замка аркушів не вклинилась");
            Assert.NotNull(owner.Run);
            var ownerError = await Record.ExceptionAsync(() => owner.Run!).ConfigureAwait(true);

            Assert.True(split.StatusCode == HttpStatusCode.OK, $"{split.StatusCode}: {body}\n{app.ErrorsText}");
            Assert.Null(ownerError);
            Assert.Equal(12, owner.Taken);
            Assert.Equal(4, await YearPartsAsync(s).ConfigureAwait(true));
        }
        finally
        {
            await ResetYearAsync(s).ConfigureAwait(true);
        }
    }

    /// <summary>Дозвіл C (з 15.01.2099) у реєстрі сценарію і код колонки січня M1.</summary>
    private async Task<(long PermitCId, string JanColumnCode)> AddJanuaryPermitAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var registryId = await db.RegistryEntries.AsNoTracking()
            .Where(e => e.Id == s.PermitBId).Select(e => e.RegistryDefId).SingleAsync().ConfigureAwait(false);
        var permitC = new RegistryEntry(registryId, EcrCode.Create("YLC"), Text("KZ-YL-C"));
        permitC.SetValidity(new DateOnly(2099, 1, 15), new DateOnly(2100, 1, 1));
        db.RegistryEntries.Add(permitC);
        await db.SaveChangesAsync().ConfigureAwait(false);

        var tableDefId = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.Id == s.SepColumnId).Select(c => c.TableDefId).SingleAsync().ConfigureAwait(false);
        var jan = await db.ColumnDefs.AsNoTracking()
            .Where(c => c.TableDefId == tableDefId && c.MonthNumber == 1).Select(c => c.Code).SingleAsync().ConfigureAwait(false);
        return (permitC.Id, jan.ToString());
    }

    private static async Task AddPermitAsync(HttpClient client, EcrApiFactory app, YearScenario s, long permitId, string validFrom)
    {
        var add = await client.PostAsJsonAsync(
            new Uri($"{Base(s.DocumentId)}/rows", UriKind.Relative),
            new
            {
                tableInstanceId = s.AnchorInstanceId,
                rowKey = s.RowKey,
                columnCode = s.PermitColumnCode,
                registryEntryId = permitId,
                validFrom,
            }).ConfigureAwait(false);
        Assert.True(
            add.StatusCode == HttpStatusCode.OK,
            $"add {validFrom}: {add.StatusCode}: {await add.Content.ReadAsStringAsync().ConfigureAwait(false)}\n{app.ErrorsText}");
    }

    private async Task<int> YearPartsAsync(YearScenario s)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        return await db.CellPermitParts.AsNoTracking().CountAsync(p => p.DocumentId == s.DocumentId).ConfigureAwait(false);
    }

    /// <summary>«Інший власник»: виняткові замки аркуша за 12 місяців 2099 за зростанням, в окремій транзакції.</summary>
    private async Task HoldYearExclusivelyAsync(long documentId, int sheetDefId, MonthOwner owner)
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await using var tx = await db.Database.BeginTransactionAsync().ConfigureAwait(false);
        await db.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY HIGH;").ConfigureAwait(false);
        var gate = new SheetEditGate(db, new SheetEditGatePolicy(TimeSpan.FromSeconds(20)));
        for (var m = 1; m <= 12; m++)
        {
            await gate.EnterSubmitAsync(documentId, sheetDefId, new PeriodKey((2099 * 100) + m), CancellationToken.None)
                .ConfigureAwait(false);
            owner.Taken = m;
            owner.FirstTaken.TrySetResult();
        }

        await tx.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>Хост, у якому замок аркушів загорнутий: після першого спільного замка спрацьовує <paramref name="race"/>.</summary>
    private static WebApplicationFactory<Program> RacingGate(EcrApiFactory app, GateRace race)
        => app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            // ⚠ Лише в запиті поділу: фонові прогони (перерахунок після додавання дозволу) беруть той самий замок у
            // власних областях і інакше «запускали» б власника місяців не там.
            services.RemoveAll<ISheetEditGate>();
            services.AddScoped(sp =>
            {
                var http = sp.GetService<IHttpContextAccessor>();
                return RacingSheetGate.Wrap(
                    ActivatorUtilities.CreateInstance<SheetEditGate>(sp),
                    race,
                    () => http?.HttpContext?.Request.Path.Value?.EndsWith("/splits", StringComparison.Ordinal) == true);
            });
        }));

    private sealed class MonthOwner
    {
        public TaskCompletionSource FirstTaken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task? Run { get; set; }

        public int Taken { get; set; }
    }

    /// <summary>Одноразова дія одразу після першого спільного замка аркуша.</summary>
    private sealed class GateRace
    {
        private int _fired;

        public Func<Task>? AfterFirstSharedLock { get; set; }

        public bool Fired => Volatile.Read(ref _fired) > 0;

        public async Task FireAsync()
        {
            if (AfterFirstSharedLock is { } action)
            {
                AfterFirstSharedLock = null;
                Interlocked.Increment(ref _fired);
                await action().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Прозора обгортка замка аркушів: усе — справжньому; після спільного замка аркуша — гонка.</summary>
    public class RacingSheetGate : DispatchProxy
    {
        private ISheetEditGate _inner = null!;
        private GateRace _race = null!;
        private Func<bool> _armed = null!;

        internal static ISheetEditGate Wrap(ISheetEditGate inner, object race, Func<bool> armed)
        {
            var proxy = Create<ISheetEditGate, RacingSheetGate>();
            var self = (RacingSheetGate)(object)proxy;
            self._inner = inner;
            self._race = (GateRace)race;
            self._armed = armed;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            object? result;
            try
            {
                result = targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                throw e.InnerException;
            }

            return targetMethod.Name is nameof(ISheetEditGate.EnterEditAsync) or nameof(ISheetEditGate.EnterCopyEditAsync)
                   && result is Task<Domain.Enums.DocumentStatus> status
                   && _armed()
                ? ThenRaceAsync(status)
                : result;
        }

        private async Task<Domain.Enums.DocumentStatus> ThenRaceAsync(Task<Domain.Enums.DocumentStatus> status)
        {
            var value = await status.ConfigureAwait(false);
            await _race.FireAsync().ConfigureAwait(false);
            return value;
        }
    }
}
