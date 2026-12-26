using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація версії шаблону.</summary>
public sealed class TemplateVersionConfiguration : IEntityTypeConfiguration<TemplateVersion>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TemplateVersion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TemplateVersion", "cfg", t => t.HasCheckConstraint(
            "CK_TV_Published",
            "Status <> 1 OR (PublishedAt IS NOT NULL AND PublishedByUserId IS NOT NULL)"));
        builder.HasKey(x => x.Id);

        // ✎ B74 PT01: ціль складених FK «версія належить шаблону» (doc.ProjectTemplate, doc.ProjectTemplateVersion).
        builder.HasAlternateKey(x => new { x.Id, x.TemplateId }).HasName("AK_TemplateVersion_Id_Template");

        builder.Property(x => x.Version).HasMaxLength(20).IsRequired();
        builder.Property(x => x.Status).HasConversion<byte>();

        // D-474: розкладка версії; наявні версії — PerMonthCopies (0) іменованим DEFAULT.
        builder.Property(x => x.Layout).HasConversion<byte>().HasDefaultValue(TemplateLayout.PerMonthCopies, "DF_TV_Layout");
        // ✎ B75: режим погодження; наявні версії — SubmitApprove (0) іменованим DEFAULT.
        builder.Property(x => x.WorkflowMode).HasConversion<byte>().HasDefaultValue(WorkflowMode.SubmitApprove, "DF_TV_WorkflowMode");
        // Versions that were published before the limits of units existed keep 0: a warning, not an error.
        builder.Property(x => x.EnforcesUnitLimits).HasDefaultValue(false, "DF_TV_EnforcesUnitLimits");
        builder.Property(x => x.SourceWorkbookHash).HasColumnType("varbinary(32)");

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.PresentationRevision).HasDefaultValue(0, "DF_TV_PresRev");
        builder.Property(x => x.UpdatedAt).HasColumnType("datetime2(3)");

        // Версія унікальна в межах шаблону: «1.0.0.0» двічі означало б, що
        // посилання на версію перестало бути однозначним.
        builder.HasIndex(x => new { x.TemplateId, x.Version })
               .IsUnique()
               .HasDatabaseName("UQ_TemplateVersion");

        // ⚠ .WithMany(t => t.Versions), а НЕ .WithMany(). Без явної
        // навігації EF бачить Template.Versions як окремий зв'язок і додає
        // до таблиці тіньову колонку TemplateId1 разом з індексом на неї.
        builder.HasOne<Template>()
               .WithMany(t => t.Versions)
               .HasForeignKey(x => x.TemplateId)
               .HasConstraintName("FK_TemplateVersion_Template");

        // Навігація на аркуші — через приватне поле: колекція не має
        // редагуватися ззовні агрегата.
        builder.HasMany(x => x.Sheets)
               .WithOne()
               .HasForeignKey(s => s.TemplateVersionId)
               .HasConstraintName("FK_SheetDef_Version");
        builder.Navigation(x => x.Sheets).UsePropertyAccessMode(PropertyAccessMode.Field);

        // Поля шапки — рівень версії, не таблиці (та сама навігація через
        // приватне поле, що й Sheets вище).
        builder.HasMany(x => x.HeaderFields)
               .WithOne()
               .HasForeignKey(f => f.TemplateVersionId)
               .HasConstraintName("FK_HeaderFieldDef_Version");
        builder.Navigation(x => x.HeaderFields).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(x => x.IsStructurallyFrozen);
        builder.Ignore(x => x.CacheKey);

        // ⛔ Q-222: був у 02a-db-schema.md (FK_TV_ClonedFrom), ніколи не
        // потрапив у цю конфігурацію.
        builder.HasOne<TemplateVersion>()
               .WithMany()
               .HasForeignKey(x => x.ClonedFromVersionId)
               .HasConstraintName("FK_TV_ClonedFrom");
    }
}
