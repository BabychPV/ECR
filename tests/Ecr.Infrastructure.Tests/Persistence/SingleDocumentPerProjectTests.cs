// tests/Ecr.Infrastructure.Tests/Persistence/SingleDocumentPerProjectTests.cs
using Ecr.Application.Common;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// B151 (рішення людини 16.11): шаблон з прапорцем «один документ на проєкт» (HSE400, HSE401) не дає завести другий
/// документ у тому самому проєкті — ні послідовно, ні двома одночасними запитами; увімкнути прапорець, коли дублікати
/// вже є, не можна. Справжні база, <see cref="DocumentStore"/>, <see cref="TemplateVersionStore"/> і
/// <see cref="UnitOfWork"/>; підроблені лише метадані, права й журнал.
/// </summary>
/// <remarks>
/// ⛔ Мутації: прибрати перевірку в <c>CreateDocumentHandler</c> — червоні перший і паралельний тести; прибрати
/// <c>HOLDLOCK</c> із читання прапорця в <c>DocumentStore.FindDocumentBlockingSingleTemplateAsync</c> — червоний тест
/// «увімкнення чекає на створення»; прибрати перевірку дублікатів у <c>SetTemplateDocumentPolicyHandler</c> — червоний
/// тест увімкнення з дублікатами. Паралельний тест — запускати 20 разів.
/// </remarks>
[Collection("SqlServer")]
public sealed class SingleDocumentPerProjectTests(SqlServerFixture sql)
{
    private const int UserId = 9;

    private static readonly DateTime Now = new(2099, 1, 15, 9, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Прапорець_увімкнено_другий_документ_у_проєкті_не_створюється_409()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);
        await SetFlagAsync(builder, doc.TemplateId, true);

        await using var db = builder.CreateContext();
        var error = await Assert.ThrowsAsync<DomainException>(
            async () => await (await CreateHandlerAsync(builder, db, doc, doc.ProjectId)).HandleAsync(
                doc.ProjectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None));

        Assert.Equal("ECR-DOC-4092", error.ErrorCode);
        Assert.Equal("err.ECR-DOC-4092.documentExistsForTemplate", error.Details!["messageKey"]);
        Assert.Equal(doc.DocumentId.ToString(System.Globalization.CultureInfo.InvariantCulture), error.Details["existingDocumentId"]);
        Assert.Equal(1, await DocumentCountAsync(builder, doc.ProjectId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Прапорець_вимкнено_другий_документ_створюється()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using var db = builder.CreateContext();
        await (await CreateHandlerAsync(builder, db, doc, doc.ProjectId)).HandleAsync(
            doc.ProjectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None);

        Assert.Equal(2, await DocumentCountAsync(builder, doc.ProjectId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Два_одночасні_створення_в_порожньому_проєкті_один_документ_і_одна_відмова_409()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);
        await SetFlagAsync(builder, doc.TemplateId, true);
        var projectId = await EmptyProjectAsync(builder, doc);

        await using var a = builder.CreateContext();
        await using var b = builder.CreateContext();
        var handlerA = await CreateHandlerAsync(builder, a, doc, projectId);
        var handlerB = await CreateHandlerAsync(builder, b, doc, projectId);
        using var gate = new Barrier(2);

        Task<Exception?> Create(CreateDocumentHandler handler) => Task.Run(async () =>
        {
            gate.SignalAndWait();
            try
            {
                await handler.HandleAsync(projectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None);
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        });

        var outcomes = await Task.WhenAll(Create(handlerA), Create(handlerB));

        Assert.Single(outcomes, o => o is null);
        var refusal = Assert.IsType<DomainException>(Assert.Single(outcomes, o => o is not null));
        Assert.Equal("ECR-DOC-4092", refusal.ErrorCode);
        Assert.Equal(1, await DocumentCountAsync(builder, projectId));
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-7): ліміт шаблону 3 (HSE401) — п'ять одночасних створень у порожньому проєкті дають РІВНО три
    /// документи і дві відмови 409 <c>documentLimitReached</c> (атомарність — той самий блок рядка проєкту).
    /// </summary>
    /// <remarks>
    /// ⛔ Мутації: правило створення без ліміту (лише булеве) — 5 документів, червоний; прибрати блок рядка проєкту
    /// (<c>LockProjectTemplateVersionAsync</c>) — гонка дає понад 3 (локально 20/20 з блоком).
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Ліміт_три_п_ять_одночасних_створень_рівно_три_документи()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);
        await using (var db = builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.Template SET MaxDocumentsPerProject = 3, SingleDocumentPerProject = 0 WHERE Id = {doc.TemplateId}");
        }

        var projectId = await EmptyProjectAsync(builder, doc);
        const int attempts = 5;
        var contexts = Enumerable.Range(0, attempts).Select(_ => builder.CreateContext()).ToList();
        try
        {
            var handlers = new List<CreateDocumentHandler>();
            foreach (var context in contexts)
            {
                handlers.Add(await CreateHandlerAsync(builder, context, doc, projectId));
            }

            using var gate = new Barrier(attempts);
            var outcomes = await Task.WhenAll(handlers.Select(handler => Task.Run(async () =>
            {
                gate.SignalAndWait();
                try
                {
                    await handler.HandleAsync(projectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None);
                    return (Exception?)null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            })));

            Assert.Equal(3, outcomes.Count(o => o is null));
            Assert.All(outcomes.Where(o => o is not null), o =>
            {
                var refusal = Assert.IsType<DomainException>(o);
                Assert.Equal("ECR-DOC-4092", refusal.ErrorCode);
                Assert.Equal("err.ECR-DOC-4092.documentLimitReached", refusal.Details!["messageKey"]);
                Assert.Equal("3", refusal.Details["limit"]);
            });
            Assert.Equal(3, await DocumentCountAsync(builder, projectId));
        }
        finally
        {
            foreach (var context in contexts)
            {
                await context.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-7): Legacy-еквівалентність — без ліміту (NULL) рішення дає саме булеве B151, а перемикач картки
    /// тримає ліміт у ногу (увімкнено → 1, вимкнено → без ліміту): поведінка перемикача та сама, що й доти.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Перемикач_тримає_ліміт_у_ногу_з_прапорцем()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using (var db = builder.CreateContext())
        {
            await PolicyHandler(db, readable: _ => true).HandleAsync(doc.TemplateId, true, CancellationToken.None);
        }

        Assert.Equal(1, await MaxAsync(builder, doc.TemplateId));

        // Перемикач НЕ змінено (вимкнено → вимкнено: картка зберігає лише вікно року) — ліміт 3 лишається.
        await using (var db = builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.Template SET MaxDocumentsPerProject = 3, SingleDocumentPerProject = 0 WHERE Id = {doc.TemplateId}");
            await PolicyHandler(db, readable: _ => true).HandleAsync(doc.TemplateId, false, true, CancellationToken.None);
        }

        Assert.Equal(3, await MaxAsync(builder, doc.TemplateId));
        await SetFlagAsync(builder, doc.TemplateId, true);

        await using (var db = builder.CreateContext())
        {
            await PolicyHandler(db, readable: _ => true).HandleAsync(doc.TemplateId, false, CancellationToken.None);
        }

        Assert.Null(await MaxAsync(builder, doc.TemplateId));

        // Прапорець вимкнено — другий документ створюється, як доти.
        await using var create = builder.CreateContext();
        await (await CreateHandlerAsync(builder, create, doc, doc.ProjectId)).HandleAsync(
            doc.ProjectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None);
        Assert.Equal(2, await DocumentCountAsync(builder, doc.ProjectId));
    }

    /// <summary>
    /// access-med AC-5 (M5): saving only the year-edit window (no limit fields) does not erase the limit. Mutation: in
    /// <c>SetTemplateDocumentPolicyHandler</c> treat <c>Keep</c> like a number (<c>SetMaxDocumentsPerProject(null)</c>) - red.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "access-med")]
    public async Task Збереження_лише_вікна_року_не_стирає_ліміт()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using (var db = builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE cfg.Template SET MaxDocumentsPerProject = 3, SingleDocumentPerProject = 0 WHERE Id = {doc.TemplateId}");
            await PolicyHandler(db, readable: _ => true)
                .HandleAsync(doc.TemplateId, TemplateDocumentLimit.FromRequest(null, null, true), yearEditWindow: true, CancellationToken.None);
        }

        Assert.Equal(3, await MaxAsync(builder, doc.TemplateId));

        // Ліміт очищується запитом без вікна року (поля ліміту порожні).
        await using (var db = builder.CreateContext())
        {
            await PolicyHandler(db, readable: _ => true)
                .HandleAsync(doc.TemplateId, TemplateDocumentLimit.FromRequest(null, null, null), yearEditWindow: null, CancellationToken.None);
        }

        Assert.Null(await MaxAsync(builder, doc.TemplateId));
    }

    /// <summary>
    /// P-1129-ACCESS (portion 4, AC-7): limit as a number - below the existing count 409 with visible documents and nothing saved,
    /// equal - saved; out of range 422. Mutations: L1 no over-limit check; L2 <c>HAVING COUNT(*) &gt; 1</c>; L3 no range check.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "P-1129-ACCESS-QZ")]
    public async Task Ліміт_числом_менший_за_наявне_409_рівний_збережено()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);
        await using (var db = builder.CreateContext())
        {
            for (var i = 0; i < 2; i++)
            {
                db.Documents.Add(new Document(doc.ProjectId, $"LIM{Guid.NewGuid():N}"[..14], UserId, Now, doc.TemplateId));
            }

            await db.SaveChangesAsync();
        }

        async Task SetAsync(int? max)
        {
            await using var db = builder.CreateContext();
            await PolicyHandler(db, readable: id => id == doc.DocumentId)
                .HandleAsync(doc.TemplateId, TemplateDocumentLimit.Of(max), yearEditWindow: null, CancellationToken.None);
        }

        var refused = await Assert.ThrowsAsync<DomainException>(() => SetAsync(2));
        Assert.Equal("ECR-TMPL-0409", refused.ErrorCode);
        // AC-1 (P-1201-LIMITS): видно лише один із трьох — кількості чужих відмова не називає.
        Assert.Equal("err.ECR-TMPL-0409.documentLimitBelowExistingHidden", refused.Details!["messageKey"]);
        Assert.False(refused.Details.ContainsKey("count"));
        Assert.Equal([doc.DocumentId], Assert.IsType<List<long>>(refused.Details["documentIds"]));
        Assert.Null(await MaxAsync(builder, doc.TemplateId));

        await SetAsync(3);
        Assert.Equal(3, await MaxAsync(builder, doc.TemplateId));
        Assert.False(await FlagAsync(builder, doc.TemplateId));

        var range = await Assert.ThrowsAsync<Ecr.Application.Errors.BusinessRuleException>(() => SetAsync(0));
        Assert.Equal("err.ECR-TMPL-0422.documentLimitInvalid", range.Details!["messageKey"]);

        await SetAsync(null);
        Assert.Null(await MaxAsync(builder, doc.TemplateId));

        // B4: проєкт двох років — ліміт числом теж не вмикається.
        await using (var db = builder.CreateContext())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE doc.Project SET PeriodEnd = DATEADD(YEAR, 1, PeriodEnd) WHERE Id = {doc.ProjectId}");
        }

        var years = await Assert.ThrowsAsync<DomainException>(() => SetAsync(5));
        Assert.Equal("err.ECR-TMPL-0409.templateLimitNeedsSingleYearProject", years.Details!["messageKey"]);
        Assert.Null(await MaxAsync(builder, doc.TemplateId));
    }

    private static async Task<int?> MaxAsync(TestDocumentBuilder builder, int templateId)
    {
        await using var db = builder.CreateContext();
        return await db.Templates.AsNoTracking().Where(t => t.Id == templateId).Select(t => t.MaxDocumentsPerProject).SingleAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Увімкнення_прапорця_з_дублікатами_409_і_прапорець_лишається_вимкненим()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        long second;
        await using (var db = builder.CreateContext())
        {
            second = await (await CreateHandlerAsync(builder, db, doc, doc.ProjectId)).HandleAsync(
                doc.ProjectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None);
        }

        await using var policyDb = builder.CreateContext();
        var error = await Assert.ThrowsAsync<DomainException>(
            () => PolicyHandler(policyDb, readable: id => id != second).HandleAsync(doc.TemplateId, true, CancellationToken.None));

        Assert.Equal("ECR-TMPL-0409", error.ErrorCode);
        Assert.Equal("err.ECR-TMPL-0409.singleDocumentDuplicates", error.Details!["messageKey"]);
        Assert.False(error.Details.ContainsKey("duplicateCount"));
        Assert.DoesNotContain("(2)", error.Message, StringComparison.Ordinal);

        // Невидимий дублікат не називається: у переліку лише видимий.
        var ids = Assert.IsAssignableFrom<IEnumerable<long>>(error.Details["documentIds"]);
        Assert.Equal([doc.DocumentId], ids);

        // The sentence names the visible one by the code of its project and its key, and counts only what is visible.
        await using var check = builder.CreateContext();
        var visible = await check.Documents.AsNoTracking().Where(d => d.Id == doc.DocumentId)
            .Join(check.Projects, d => d.ProjectId, p => p.Id, (d, p) => new { p.Code, d.BusinessKey }).SingleAsync();
        Assert.Equal($"{visible.Code} / {visible.BusinessKey}", error.Details["documents"]);
        Assert.Equal("1", error.Details["visibleCount"]);

        Assert.False(await FlagAsync(builder, doc.TemplateId));
    }

    /// <summary>Red before the fix: the refusal had an empty list and the text told the person to keep one of documents they cannot open.</summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Duplicates_the_person_cannot_open_are_neither_named_nor_counted()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using (var db = builder.CreateContext())
        {
            await (await CreateHandlerAsync(builder, db, doc, doc.ProjectId)).HandleAsync(
                doc.ProjectId, templateVersionId: null, [doc.SheetDefId], name: null, CancellationToken.None);
        }

        await using var policyDb = builder.CreateContext();
        var error = await Assert.ThrowsAsync<DomainException>(
            () => PolicyHandler(policyDb, readable: _ => false).HandleAsync(doc.TemplateId, true, CancellationToken.None));

        Assert.Equal("err.ECR-TMPL-0409.singleDocumentDuplicatesHidden", error.Details!["messageKey"]);
        Assert.Equal(["messageKey", "templateId"], error.Details.Keys.Order(StringComparer.Ordinal));
        Assert.False(await FlagAsync(builder, doc.TemplateId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Увімкнення_прапорця_без_дублікатів_проходить_і_вимкнення_теж()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using (var db = builder.CreateContext())
        {
            var card = await PolicyHandler(db, readable: _ => true).HandleAsync(doc.TemplateId, true, CancellationToken.None);
            Assert.True(card.SingleDocumentPerProject);
        }

        Assert.True(await FlagAsync(builder, doc.TemplateId));

        await using (var db = builder.CreateContext())
        {
            var card = await PolicyHandler(db, readable: _ => true).HandleAsync(doc.TemplateId, false, CancellationToken.None);
            Assert.False(card.SingleDocumentPerProject);
        }

        Assert.False(await FlagAsync(builder, doc.TemplateId));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Читання_прапорця_при_створенні_тримає_рядок_шаблону_до_коміту()
    {
        // Увімкнення прапорця (UPDATE рядка шаблону) мусить чекати на відкриту транзакцію створення, яка прочитала
        // прапорець вимкненим: інакше увімкнення не побачить документа, що от-от закомітиться.
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using var holder = builder.CreateContext();
        await using var holderTransaction = await holder.Database.BeginTransactionAsync();
        Assert.Null(await new DocumentStore(holder).FindDocumentBlockingSingleTemplateAsync(
            doc.ProjectId, doc.TemplateId, CancellationToken.None));

        await using (var other = builder.CreateContext())
        await using (var otherTransaction = await other.Database.BeginTransactionAsync())
        {
            await other.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 300");
            var timeout = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(
                () => other.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE cfg.Template SET SingleDocumentPerProject = 1 WHERE Id = {doc.TemplateId}"));
            Assert.Equal(1222, timeout.Number);
        }

        await holderTransaction.RollbackAsync();
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage3)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Finding", "B151")]
    public async Task Перевірка_одного_документа_поза_транзакцією_відмовляє()
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        var doc = await BuildAsync(builder);

        await using var db = builder.CreateContext();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => new DocumentStore(db).FindDocumentBlockingSingleTemplateAsync(doc.ProjectId, doc.TemplateId, CancellationToken.None));
    }

    private static async Task<CreateDocumentHandler> CreateHandlerAsync(
        TestDocumentBuilder builder, EcrDbContext db, TestDocument doc, int projectId)
    {
        SheetDef sheet;
        await using (var read = builder.CreateContext())
        {
            sheet = await read.SheetDefs.AsNoTracking().SingleAsync(s => s.Id == doc.SheetDefId);
        }

        var metadata = Substitute.For<IMetadataCache>();
        metadata.GetAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>()).Returns(
            new TemplateVersionSnapshot(
                doc.TemplateVersionId, 0, [sheet],
                new Dictionary<int, ColumnDef>(),
                new Dictionary<(int, string), RowDef>()));

        var templates = Substitute.For<ITemplateVersionStore>();
        templates.FindTemplateOfVersionAsync(doc.TemplateVersionId, Arg.Any<CancellationToken>())
            .Returns((Template?)new Template(EcrCode.Create("TPL"), Text("Template"), UserId, Now));

        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = UserId }
                .Permission(CreateDocumentHandler.Permission)
                .Grant(ResourceKind.Project, projectId, GrantLevel.Write)
                .Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(EditDecision.Allow());

        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);

        return new CreateDocumentHandler(metadata, new DocumentStore(db), templates, new UnitOfWork(db), access, user, clock);
    }

    private static SetTemplateDocumentPolicyHandler PolicyHandler(EcrDbContext db, Func<long, bool> readable)
    {
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns(UserId);

        var access = Substitute.For<IAccessDecisionService>();
        access.BuildProfileAsync(UserId, Arg.Any<CancellationToken>()).Returns(
            new AccessBuilder { UserId = UserId }.Permission(SetTemplateDocumentPolicyHandler.Permission).Build());
        access.CanReadDocumentAsync(Arg.Any<AccessProfile>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(ci => readable(ci.ArgAt<long>(1)) ? EditDecision.Allow() : EditDecision.Deny(EditDenyReason.NoGrant));

        var clock = Substitute.For<IClock>();
        clock.UtcNow.Returns(Now);

        return new SetTemplateDocumentPolicyHandler(
            new TemplateVersionStore(db), access, new UnitOfWork(db), Substitute.For<IAuditWriter>(), user, clock);
    }

    /// <summary>
    /// Ланцюг будівника, документ якого несе власний шаблон — як кожен документ, створений обробником (будівник
    /// заводить документ без <c>TemplateId</c>, а такі рядки на розгортанні доповнює 99-epilogue).
    /// </summary>
    private static async Task<TestDocument> BuildAsync(TestDocumentBuilder builder)
    {
        var doc = await builder.BuildAsync(ct: CancellationToken.None);
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE doc.Document SET TemplateId = {doc.TemplateId} WHERE Id = {doc.DocumentId}");
        return doc;
    }

    /// <summary>Ще один проєкт на тій самій версії шаблону — без жодного документа.</summary>
    private static async Task<int> EmptyProjectAsync(TestDocumentBuilder builder, TestDocument doc)
    {
        await using var db = builder.CreateContext();
        var source = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == doc.ProjectId);
        var project = new Project(
            EcrCode.Create($"B151P{Random.Shared.Next(100_000, 999_999)}"), Text("B151 empty project"),
            new DateOnly(2099, 1, 1), new DateOnly(2099, 12, 31),
            doc.TemplateVersionId, PeriodKind.Monthly, source.PeriodPolicyId, "Asia/Atyrau");
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project.Id;
    }

    private static async Task SetFlagAsync(TestDocumentBuilder builder, int templateId, bool value)
    {
        await using var db = builder.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE cfg.Template SET SingleDocumentPerProject = {value} WHERE Id = {templateId}");
    }

    private static async Task<bool> FlagAsync(TestDocumentBuilder builder, int templateId)
    {
        await using var db = builder.CreateContext();
        return await db.Templates.AsNoTracking().Where(t => t.Id == templateId).Select(t => t.SingleDocumentPerProject).SingleAsync();
    }

    private static async Task<int> DocumentCountAsync(TestDocumentBuilder builder, int projectId)
    {
        await using var db = builder.CreateContext();
        return await db.Documents.AsNoTracking().CountAsync(d => d.ProjectId == projectId);
    }

    private static LocalizedText Text(string value)
        => new(new Dictionary<string, string> { ["en"] = value });
}
