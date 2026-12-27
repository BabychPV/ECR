// tests/Ecr.Infrastructure.Tests/Persistence/PermitTypeRaceTests.cs
using Ecr.Application.Errors;
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// Гонка двох запитів на тип дозволу (Permits, PM-03, дозавдання «Аудиту»): другий не лишається голим 500, а дає 409
/// <c>ECR-PRM-4091</c> (заведення) чи <c>ECR-PRM-4093</c> (публікація).
/// </summary>
/// <remarks>
/// Мутаційний доказ: прибрати обидва арми <c>UQ_PermitTypeDef</c>/<c>UQ_RegistryDef</c> у <c>UnitOfWork.TryMapDuplicateKey</c> -
/// червоніє «Два_одночасні_POST…» (<c>DbUpdateException</c> замість 4091).
/// </remarks>
[Collection("SqlServer")]
public sealed class PermitTypeRaceTests(SqlServerFixture sql)
{
    private const int Rounds = 20;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Два_одночасні_POST_з_тим_самим_кодом_дають_один_тип_і_409_4091()
    {
        await using var seed = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var tag = Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();

        for (var round = 0; round < Rounds; round++)
        {
            var code = $"RC{tag}{round}";
            await using var a = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
            await using var b = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
            var start = new TaskCompletionSource();

            async Task<Exception?> TryAsync(PermitHarness h)
            {
                await start.Task;
                try
                {
                    await h.Create.HandleAsync(new CreatePermitTypeRequest(code, PermitFixtures.Name(code), "Air"), default);
                    return null;
                }
                catch (BusinessRuleException ex)
                {
                    return ex;
                }
            }

            var first = TryAsync(a);
            var second = TryAsync(b);
            start.SetResult();
            var results = await Task.WhenAll(first, second);

            Assert.Single(results, r => r is null);
            var failure = Assert.IsType<BusinessRuleException>(Assert.Single(results, r => r is not null));
            Assert.Equal(("ECR-PRM-4091", "err.ECR-PRM-4091.code"), (failure.ErrorCode, failure.Details!["messageKey"]));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Дві_одночасні_публікації_одного_токена_дають_одну_публікацію_і_409_4093()
    {
        var tag = Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();

        for (var round = 0; round < Rounds; round++)
        {
            await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
            var code = $"RP{tag}{round}";
            var created = await h.Create.HandleAsync(new CreatePermitTypeRequest(code, PermitFixtures.Name(code), "Air"), default);
            var table = new PermitTypeTableDto(
                "T", PermitFixtures.Name("T"), 1,
                [new PermitTypeColumnDto("K", PermitFixtures.Name("K"), "String", null, true, true, null, null, null, null, null, null, null, 1)], []);
            await using var put = await h.NextRequestAsync();
            var draft = await put.Replace.HandleAsync(code, new ReplacePermitTypeRequest(created.RowVersion, PermitFixtures.Name(code), "Air", [table], []), default);

            await using var a = await h.NextRequestAsync();
            await using var b = await h.NextRequestAsync();
            var start = new TaskCompletionSource();

            async Task<Exception?> TryAsync(PermitHarness x)
            {
                await start.Task;
                try
                {
                    await x.Publish.HandleAsync(code, new PublishPermitTypeRequest("одночасна публікація", draft.RowVersion), default);
                    return null;
                }
                catch (ConcurrencyConflictException ex)
                {
                    return ex;
                }
            }

            var first = TryAsync(a);
            var second = TryAsync(b);
            start.SetResult();
            var results = await Task.WhenAll(first, second);

            Assert.Single(results, r => r is null);
            var failure = Assert.IsType<ConcurrencyConflictException>(Assert.Single(results, r => r is not null));
            Assert.Equal("ECR-PRM-4093", failure.ErrorCode);
        }
    }

    /// <summary>The other publication ends between the read of the type and the check of the registry codes: the type has changed, no code is taken.</summary>
    /// <remarks>Mutation: the check of the version under the lock taken out of the publication - another code instead of 4093.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_publication_that_ended_after_the_read_is_a_changed_type_and_not_a_taken_code()
    {
        var code = $"RQ{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var created = await h.Create.HandleAsync(new CreatePermitTypeRequest(code, PermitFixtures.Name(code), "Air"), default);
        var table = new PermitTypeTableDto(
            "T", PermitFixtures.Name("T"), 1,
            [new PermitTypeColumnDto("K", PermitFixtures.Name("K"), "String", null, true, true, null, null, null, null, null, null, null, 1)], []);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(code, new ReplacePermitTypeRequest(created.RowVersion, PermitFixtures.Name(code), "Air", [table], []), default);

        await using var first = await h.NextRequestAsync();
        await using var second = await h.NextRequestAsync();
        Assert.NotNull(await second.Permits.FindByCodeAsync(code, default)); // tracked: the second request goes on with what it has read here
        await first.Publish.HandleAsync(code, new PublishPermitTypeRequest("the first publication", draft.RowVersion), default);

        var failure = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => second.Publish.HandleAsync(code, new PublishPermitTypeRequest("the second publication", draft.RowVersion), default));
        Assert.Equal("ECR-PRM-4093", failure.ErrorCode);
    }

    /// <summary>
    /// The other publication ends after everything was read and before the transaction begins: its tables are found, only the header
    /// that was read is old. That is a changed type too, not a changed registry, and the refusal carries the version that is stored now.
    /// </summary>
    /// <remarks>Mutation: read the version without comparing it - ECR-REG-0409 about the header registry.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_publication_that_ended_before_the_transaction_is_a_changed_type(bool newVersion)
    {
        var code = NewCode("RT");
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var token = await DraftAsync(h, code, newVersion);

        PermitTypeDto? winner = null;
        var hook = new BeforeTransaction(async () =>
        {
            await using var other = await h.NextRequestAsync();
            winner = await other.Publish.HandleAsync(code, new PublishPermitTypeRequest("the first publication", token), default);
        });
        await using var late = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, hook);

        var failure = await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => late.Publish.HandleAsync(code, new PublishPermitTypeRequest("the second publication", token), default));

        Assert.NotNull(winner);
        Assert.Equal(("ECR-PRM-4093", "err.ECR-PRM-4093.changed"), (failure.ErrorCode, failure.Details!["messageKey"]));
        Assert.NotEqual(token, failure.Details["rowVersion"]);
        Assert.Equal(await StoredTokenAsync(code), failure.Details["rowVersion"]);
        Assert.Equal(newVersion ? 2 : 1, winner.Version);
    }

    /// <summary>The publication that began first ends first: the other one waits for the type and is told that it has changed.</summary>
    /// <remarks>Mutation: read the version without <c>UPDLOCK</c> - the other publication overtakes and the first one is refused.</remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_publication_waits_for_the_one_that_began_before_it()
    {
        var code = NewCode("RW");
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var token = await DraftAsync(h, code, newVersion: false);
        await using var other = await h.NextRequestAsync();

        Task<PermitTypeDto>? second = null;
        var hook = new BeforeCommand("FROM [cfg].[RegistryDef]", $"PRM_{code}_T", async session =>
        {
            second = other.Publish.HandleAsync(code, new PublishPermitTypeRequest("the second publication", token), default);
            await UntilItWaitsOrEndsAsync(second, session);
        });
        await using var first = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, hook);

        var refusedFirst = await Record.ExceptionAsync(
            () => first.Publish.HandleAsync(code, new PublishPermitTypeRequest("the first publication", token), default));
        Assert.NotNull(second);
        var refusedSecond = await Record.ExceptionAsync(() => second);

        Assert.Null(refusedFirst);
        var failure = Assert.IsType<ConcurrencyConflictException>(refusedSecond);
        Assert.Equal("ECR-PRM-4093", failure.ErrorCode);
        Assert.Equal(await StoredTokenAsync(code), failure.Details!["rowVersion"]);
    }

    /// <summary>Somebody creates a registry with the code of a table meanwhile. The type is the same, so the code is taken: reading the type again would not help.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_registry_created_meanwhile_with_the_code_of_a_table_is_a_taken_code()
    {
        var code = NewCode("RF");
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var token = await DraftAsync(h, code, newVersion: false);

        var hook = new BeforeCommand("INSERT INTO [cfg].[RegistryDef]", $"PRM_{code}_T", async _ =>
        {
            await using var db = sql.CreateContext();
            db.RegistryDefs.Add(new RegistryDef(EcrCode.Create($"PRM_{code}_T"), PermitHarness.Text("x"), false));
            await db.SaveChangesAsync();
        });
        await using var publish = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, hook);

        var failure = await Assert.ThrowsAsync<BusinessRuleException>(
            () => publish.Publish.HandleAsync(code, new PublishPermitTypeRequest("the code is taken", token), default));

        Assert.True(hook.Ran);
        Assert.Equal(
            ("ECR-PRM-4091", "err.ECR-PRM-4091.registryCode", (object?)$"PRM_{code}_T"),
            (failure.ErrorCode, failure.Details!["messageKey"], failure.Details["registryCode"]));
        Assert.Equal(token, await StoredTokenAsync(code));
    }

    /// <summary>
    /// The same type is created by somebody else after the type was looked for: before its registry is looked for, or before it is
    /// inserted. The refusal names the type and not its registry, which the person never chose.
    /// </summary>
    /// <remarks>Mutation: answer "taken" without asking for the type again - <c>registryCode</c> in the row of that place.</remarks>
    [Theory]
    [InlineData("FROM [cfg].[RegistryDef]")]
    [InlineData("INSERT INTO [cfg].[RegistryDef]")]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task A_type_created_meanwhile_is_named_and_not_its_registry(string before)
    {
        var code = NewCode("RN");
        await using var h = await PermitHarness.CreateAsync(sql, PermitHarness.EverythingWithData);
        var request = new CreatePermitTypeRequest(code, PermitFixtures.Name(code), "Air");
        var hook = new BeforeCommand(before, $"PRM_{code}", _ => h.Create.HandleAsync(request, default));
        await using var late = await PermitHarness.CreateAsync(sql, h.Permissions, h.UserId, hook);

        var failure = await Assert.ThrowsAsync<BusinessRuleException>(() => late.Create.HandleAsync(request, default));

        Assert.True(hook.Ran);
        Assert.Equal(
            ("ECR-PRM-4091", "err.ECR-PRM-4091.code", (object?)code),
            (failure.ErrorCode, failure.Details!["messageKey"], failure.Details["code"]));
    }

    private static string NewCode(string prefix) => prefix + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    /// <summary>A type with a draft that adds a table: its first one, or a second one to the published type.</summary>
    /// <returns>Version of the draft.</returns>
    private static async Task<string> DraftAsync(PermitHarness h, string code, bool newVersion)
    {
        var created = await h.Create.HandleAsync(new CreatePermitTypeRequest(code, PermitFixtures.Name(code), "Air"), default);
        await using var put = await h.NextRequestAsync();
        var draft = await put.Replace.HandleAsync(
            code, new ReplacePermitTypeRequest(created.RowVersion, PermitFixtures.Name(code), "Air", [Table("T", 1)], []), default);
        if (!newVersion)
        {
            return draft.RowVersion;
        }

        await using var publish = await h.NextRequestAsync();
        await publish.Publish.HandleAsync(code, new PublishPermitTypeRequest("the version before", draft.RowVersion), default);
        await using var open = await h.NextRequestAsync();
        var opened = await open.OpenVersion.HandleAsync(code, default);
        await using var again = await h.NextRequestAsync();
        var next = await again.Replace.HandleAsync(
            code,
            new ReplacePermitTypeRequest(
                opened.RowVersion, PermitFixtures.Name(code), "Air", [.. opened.Tables, Table("U", 2)], opened.Rules, opened.HeaderFields),
            default);
        return next.RowVersion;
    }

    private static PermitTypeTableDto Table(string code, int order)
        => new(
            code, PermitFixtures.Name(code), order,
            [new PermitTypeColumnDto("K", PermitFixtures.Name("K"), "String", null, true, true, null, null, null, null, null, null, null, 1)], []);

    private async Task<string> StoredTokenAsync(string code)
    {
        await using var db = sql.CreateContext();
        return Convert.ToBase64String(await db.PermitTypeDefs.AsNoTracking().Where(t => t.Code == code).Select(t => t.RowVersion).SingleAsync());
    }

    /// <summary>Until the request ends or waits for a lock of the session.</summary>
    private async Task UntilItWaitsOrEndsAsync(Task request, int session)
    {
        await using var db = sql.CreateContext();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!request.IsCompleted
               && await db.Database.SqlQuery<int>($"SELECT COUNT(*) AS Value FROM sys.dm_exec_requests WHERE blocking_session_id = {session}").SingleAsync() == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "The other publication neither ended nor waited.");
            await Task.Delay(20);
        }
    }
}
