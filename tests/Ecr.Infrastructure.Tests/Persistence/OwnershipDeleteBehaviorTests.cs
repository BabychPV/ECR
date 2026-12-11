using Ecr.Domain.Entities.External;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// ✎ integ-pi-source-wizard lane 2: цикл Restrict у <c>EcrDbContext.OnModelCreating</c> оминає FK власності. Ця зміна
/// зачіпає лише власні типи; тест фіксує, що такий тип один (<see cref="SourceEntityColumn"/>), що кожен інший FK моделі
/// лишився <c>Restrict</c>, і що поведінка видалення кожного FK у моделі збігається зі знімком міграцій (знімок перечитує FK
/// власності як <c>Cascade</c> — розбіжність тут давала б вічну «нову міграцію»).
/// </summary>
[Collection("SqlServer")]
public sealed class OwnershipDeleteBehaviorTests(SqlServerFixture sql)
{
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    public async Task Лише_колонки_сутності_збору_власні_решта_FK_Restrict_і_знімок_збігається()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var model = db.GetService<IDesignTimeModel>().Model;
        var snapshot = ((IInfrastructure<IServiceProvider>)db).Instance
            .GetService(typeof(IMigrationsAssembly)) is IMigrationsAssembly assembly
            ? assembly.ModelSnapshot!.Model
            : throw new InvalidOperationException("Немає IMigrationsAssembly.");

        var foreignKeys = model.GetEntityTypes().SelectMany(e => e.GetForeignKeys()).ToList();

        var owned = foreignKeys.Where(fk => fk.IsOwnership).Select(fk => fk.DeclaringEntityType.ClrType).Distinct().ToList();
        Assert.Equal([typeof(SourceEntityColumn)], owned);

        var notRestrict = foreignKeys
            .Where(fk => !fk.IsOwnership && fk.DeleteBehavior != DeleteBehavior.Restrict)
            .Select(fk => $"{fk.DeclaringEntityType.DisplayName()}: {fk.DeleteBehavior}")
            .ToList();
        Assert.True(notRestrict.Count == 0, "Не Restrict поза власними типами: " + string.Join("; ", notRestrict));

        var mismatches = new List<string>();
        foreach (var fk in foreignKeys)
        {
            var stored = snapshot.FindEntityType(fk.DeclaringEntityType.Name)?
                .GetForeignKeys()
                .FirstOrDefault(s => s.Properties.Select(p => p.Name).SequenceEqual(fk.Properties.Select(p => p.Name))
                                     && s.PrincipalEntityType.Name == fk.PrincipalEntityType.Name);
            if (stored is not null && stored.DeleteBehavior != fk.DeleteBehavior)
            {
                mismatches.Add($"{fk.DeclaringEntityType.DisplayName()}: модель={fk.DeleteBehavior}, знімок={stored.DeleteBehavior}");
            }
        }

        Assert.True(mismatches.Count == 0, "Поведінка видалення розходиться зі знімком: " + string.Join("; ", mismatches));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage5)]
    public void Міграція_PSW01_лише_додає_нову_таблицю_і_дві_колонки_без_зміни_наявних_FK()
    {
        // Різниця знімка = лише нова таблиця: міграція не змінює жодного наявного FK, колонки чи індексу.
        var ops = new Ecr.Infrastructure.Persistence.Migrations.PSW01SourceEntityColumns().UpOperations;
        var described = ops.Select(op => op switch
        {
            AddColumnOperation a => $"AddColumn {a.Table}.{a.Name}",
            CreateTableOperation t => $"CreateTable {t.Schema}.{t.Name} fk=" + string.Join(",", t.ForeignKeys.Select(f => $"{f.Name}->{f.PrincipalTable}:{f.OnDelete}")),
            AddCheckConstraintOperation c => $"Check {c.Table}.{c.Name}",
            CreateIndexOperation i => $"Index {i.Table}.{i.Name}",
            _ => "UNEXPECTED " + op.GetType().Name,
        }).Order(StringComparer.Ordinal).ToList();

        Assert.Equal(
            [
                "AddColumn SourceEntity.ReadMethod",
                "AddColumn SourceEntity.SourceSql",
                "Check SourceEntity.CK_SE_ReadMethod",
                "CreateTable ext.SourceEntityColumn fk=FK_SEC_SourceEntity->SourceEntity:Cascade",
                "Index SourceEntityColumn.UQ_SEC_Column",
                "Index SourceEntityColumn.UQ_SEC_EcrName",
            ],
            described);
    }
}
