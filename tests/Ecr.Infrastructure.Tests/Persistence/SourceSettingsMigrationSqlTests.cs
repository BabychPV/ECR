// tests/Ecr.Infrastructure.Tests/Persistence/SourceSettingsMigrationSqlTests.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ hse400-direct-ref P2 (AC-12, DESIGN §2b): налаштування зв'язки B80 (стан, політика, перерахунок залежних) переходять у
/// <c>cfg.Template</c> шаблону-джерела — крок даних міграції P2 (рівно той текст, що виконує міграція) і дзеркало перемикачів
/// зв'язки до P4 (<see cref="DocumentSourceBindingStore.SaveAsync"/>).
/// </summary>
/// <remarks>
/// Мутації (локально, build OK): у <see cref="SourceSettingsMigrationSql.CopyBindingSettings"/> не переносити політику →
/// <see cref="Крок_даних_міграції_переносить_налаштування_зв_язки_в_шаблон_і_повтор_нічого_не_змінює"/> червоний; прибрати
/// дзеркало з <c>DocumentSourceBindingStore.SaveAsync</c> → <see cref="Перемикач_зв_язки_дзеркалиться_в_шаблон"/> червоний.
/// </remarks>
[Collection("SqlServer")]
[Trait(TestCategories.Stage, TestCategories.Stage8)]
[Trait(TestCategories.Category, TestCategories.Integration)]
[Trait("Finding", "hse400-direct-ref")]
public sealed class SourceSettingsMigrationSqlTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = new(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-12")]
    public async Task Крок_даних_міграції_переносить_налаштування_зв_язки_в_шаблон_і_повтор_нічого_не_змінює()
    {
        var (templateId, bindingId) = await ArrangeAsync();
        await using var db = sql.CreateContext();
        await db.DocumentSourceBindings.Where(b => b.Id == bindingId).ExecuteUpdateAsync(x => x
            .SetProperty(b => b.SourceState, DocumentSourceState.ApprovedOnly)
            .SetProperty(b => b.Policy, DocumentSourcePolicy.Block)
            .SetProperty(b => b.RecalculateDependents, false));

        Assert.True(await db.Database.ExecuteSqlRawAsync(SourceSettingsMigrationSql.CopyBindingSettings) >= 1);

        var template = await db.Templates.AsNoTracking().SingleAsync(t => t.Id == templateId);
        Assert.Equal(DocumentSourceState.ApprovedOnly, template.SourceState);
        Assert.Equal(DocumentSourcePolicy.Block, template.SourcePolicy);
        Assert.False(template.SourceRecalculateDependents);

        // Ідемпотентно: другий прогін скрипта міграцій нічого не змінює.
        Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(SourceSettingsMigrationSql.CopyBindingSettings));
    }

    [Fact]
    [Trait("Requirement", "hse400-direct-ref-AC-12")]
    public async Task Перемикач_зв_язки_дзеркалиться_в_шаблон()
    {
        var (templateId, bindingId) = await ArrangeAsync();
        await using (var db = sql.CreateContext())
        {
            var store = new DocumentSourceBindingStore(db, Substitute.For<IDependencyGraphProvider>());
            await using var tx = await db.Database.BeginTransactionAsync();
            var binding = await store.LockAsync(bindingId, CancellationToken.None);
            Assert.NotNull(binding);
            Assert.True(binding.SwitchState(DocumentSourceState.ApprovedOnly, 1, Now));
            Assert.True(binding.SetFlags(readFromDocument: null, recalculateDependents: false, 1, Now));
            await store.SaveAsync(CancellationToken.None);
            await tx.CommitAsync();
        }

        await using var check = sql.CreateContext();
        var template = await check.Templates.AsNoTracking().SingleAsync(t => t.Id == templateId);
        Assert.Equal(DocumentSourceState.ApprovedOnly, template.SourceState);
        Assert.False(template.SourceRecalculateDependents);
        Assert.Equal(DocumentSourcePolicy.ConfirmWithReason, template.SourcePolicy);
    }

    private async Task<(int TemplateId, int BindingId)> ArrangeAsync()
    {
        var document = await new TestDocumentBuilder(sql.ConnectionString).BuildAsync(209501);
        await using var db = sql.CreateContext();
        var registry = new RegistryDef(
            EcrCode.Create($"SSM{Guid.NewGuid().ToString("N")[..8].ToUpperInvariant()}"),
            new LocalizedText(new Dictionary<string, string> { ["en"] = "r" }),
            isTemporal: false);
        db.RegistryDefs.Add(registry);
        await db.SaveChangesAsync();
        var binding = new DocumentSourceBinding($"SSM_{registry.Code}", document.TemplateId, registry.Id);
        db.DocumentSourceBindings.Add(binding);
        await db.SaveChangesAsync();
        return (document.TemplateId, binding.Id);
    }
}
