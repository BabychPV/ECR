using Ecr.Domain.Entities.ReportDatasets;
using Ecr.Domain.Entities.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="ReportDataset"/> (<c>cfg.ReportDataset</c>).</summary>
public sealed class ReportDatasetConfiguration : IEntityTypeConfiguration<ReportDataset>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReportDataset> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ⛔ Код потрапляє в імʼя вʼюхи rpt.ds_<Код>: набір символів закритий і на рівні бази.
        builder.ToTable("ReportDataset", "cfg", t => t.HasCheckConstraint(
            "CK_ReportDataset_Code", "[Code] NOT LIKE '%[^A-Za-z0-9_]%' AND LEN([Code]) > 0"));
        builder.HasKey(x => x.Id).HasName("PK_ReportDataset");
        builder.Property(x => x.Code).HasMaxLength(ReportDataset.MaxCodeLength).IsRequired();
        builder.Property(x => x.Consumer).HasMaxLength(400);
        builder.Property(x => x.IsActive).HasDefaultValue(true);
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_ReportDataset_Code");
    }
}

/// <summary>Конфігурація <see cref="ReportDatasetRevision"/> (<c>cfg.ReportDatasetRevision</c>).</summary>
/// <remarks>⚠ Таблиця має тригер незмінності опублікованої редакції — <c>HasTrigger</c> обовʼязковий.</remarks>
public sealed class ReportDatasetRevisionConfiguration : IEntityTypeConfiguration<ReportDatasetRevision>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReportDatasetRevision> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ReportDatasetRevision", "cfg", t =>
        {
            t.HasCheckConstraint("CK_ReportDatasetRevision_Status", "[Status] BETWEEN 0 AND 2");
            t.HasCheckConstraint(
                "CK_ReportDatasetRevision_Published",
                "[Status] = 0 OR ([PublishedAt] IS NOT NULL AND [PublishedByUserId] IS NOT NULL AND [PublishReason] IS NOT NULL)");
            t.HasTrigger("TR_ReportDatasetRevision_Immutable");
        });
        builder.HasKey(x => x.Id).HasName("PK_ReportDatasetRevision");
        builder.Property(x => x.PublishedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.DraftSavedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.PublishReason).HasMaxLength(1000);
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.HasIndex(x => new { x.DatasetId, x.Revision }).IsUnique().HasDatabaseName("UQ_ReportDatasetRevision_Number");

        // ⛔ Гонка двох створень чернетки й двох публікацій закрита базою: чернетка одна, діюча одна.
        builder.HasIndex(x => x.DatasetId).IsUnique().HasFilter("[Status] = 0")
               .HasDatabaseName("UQ_ReportDatasetRevision_Draft");
        builder.HasIndex(x => x.DatasetId).IsUnique().HasFilter("[Status] = 1")
               .HasDatabaseName("UQ_ReportDatasetRevision_Published");

        builder.HasOne<ReportDataset>().WithMany().HasForeignKey(x => x.DatasetId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetRevision_Dataset");
        builder.HasOne<User>().WithMany().HasForeignKey(x => x.PublishedByUserId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetRevision_User");
    }
}

/// <summary>Конфігурація <see cref="ReportDatasetColumn"/> (<c>cfg.ReportDatasetColumn</c>).</summary>
public sealed class ReportDatasetColumnConfiguration : IEntityTypeConfiguration<ReportDatasetColumn>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReportDatasetColumn> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ReportDatasetColumn", "cfg", t =>
        {
            t.HasCheckConstraint("CK_ReportDatasetColumn_Kind", "[Kind] BETWEEN 0 AND 5");
            t.HasCheckConstraint("CK_ReportDatasetColumn_Code", "[Code] NOT LIKE '%[^A-Za-z0-9_]%' AND LEN([Code]) > 0");
            t.HasTrigger("TR_ReportDatasetColumn_Immutable");
        });
        builder.HasKey(x => x.Id).HasName("PK_ReportDatasetColumn");
        builder.Property(x => x.Code).HasMaxLength(ReportDataset.MaxCodeLength).IsRequired();
        builder.Property(x => x.Note).HasMaxLength(1000);
        builder.HasIndex(x => new { x.RevisionId, x.Code }).IsUnique().HasDatabaseName("UQ_ReportDatasetColumn_Code");
        builder.HasIndex(x => new { x.RevisionId, x.Ordinal }).IsUnique().HasDatabaseName("UQ_ReportDatasetColumn_Ordinal");

        builder.HasOne<ReportDatasetRevision>().WithMany().HasForeignKey(x => x.RevisionId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetColumn_Revision");
    }
}

/// <summary>Конфігурація <see cref="ReportDatasetSource"/> (<c>cfg.ReportDatasetSource</c>).</summary>
public sealed class ReportDatasetSourceConfiguration : IEntityTypeConfiguration<ReportDatasetSource>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReportDatasetSource> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ReportDatasetSource", "cfg", t =>
        {
            t.HasCheckConstraint("CK_ReportDatasetSource_Shape", "[Shape] IN (0, 1, 2, 3, 4, 5, 6, 7)");

            // integ-calc-pi-3: «зовнішній розрахунок» (3) — лише код потоку, без таблиці шаблону; решта форм — навпаки.
            t.HasCheckConstraint(
                "CK_ReportDatasetSource_CalcSubject",
                "([Shape] = 3 AND [CalcSubjectCode] IS NOT NULL AND LEN([CalcSubjectCode]) > 0"
                + " AND [TemplateCode] = N'' AND [SheetCode] = N'' AND [TableCode] = N'')"
                + " OR ([Shape] <> 3 AND [CalcSubjectCode] IS NULL)");

            // F399: a permit, a table of a permit, a registry and the gas composition (4 to 7) are described in BaseJson, without a template table.
            t.HasCheckConstraint(
                "CK_ReportDatasetSource_Base",
                "([Shape] BETWEEN 4 AND 7 AND [BaseJson] IS NOT NULL AND ISJSON([BaseJson]) = 1"
                + " AND [TemplateCode] = N'' AND [SheetCode] = N'' AND [TableCode] = N'')"
                + " OR ([Shape] NOT BETWEEN 4 AND 7 AND [BaseJson] IS NULL)");
            t.HasCheckConstraint("CK_ReportDatasetSource_Ordinal", "[Ordinal] >= 1");

            // yyyymm: місяць 1–12; межа «від» не пізніша за «до».
            t.HasCheckConstraint(
                "CK_ReportDatasetSource_Bounds",
                "([FromYearMonth] IS NULL OR ([FromYearMonth] BETWEEN 190001 AND 999912 AND [FromYearMonth] % 100 BETWEEN 1 AND 12))"
                + " AND ([ToYearMonth] IS NULL OR ([ToYearMonth] BETWEEN 190001 AND 999912 AND [ToYearMonth] % 100 BETWEEN 1 AND 12))"
                + " AND ([FromYearMonth] IS NULL OR [ToYearMonth] IS NULL OR [FromYearMonth] <= [ToYearMonth])");
            t.HasTrigger("TR_ReportDatasetSource_Immutable");
        });
        builder.HasKey(x => x.Id).HasName("PK_ReportDatasetSource");
        builder.Property(x => x.Label).HasMaxLength(200);
        builder.Property(x => x.TemplateCode).HasMaxLength(100).IsRequired();
        builder.Property(x => x.SheetCode).HasMaxLength(100).IsRequired();
        builder.Property(x => x.TableCode).HasMaxLength(100).IsRequired();
        builder.Property(x => x.CalcSubjectCode).HasMaxLength(ReportDatasetSource.MaxCalcSubjectCodeLength);
        builder.Property(x => x.TemplateVersionsJson).HasMaxLength(400);
        builder.HasIndex(x => new { x.RevisionId, x.Ordinal }).IsUnique().HasDatabaseName("UQ_ReportDatasetSource_Ordinal");

        // «Які набори читають цю таблицю» — для покриття при публікації версії шаблону.
        builder.HasIndex(x => new { x.TemplateCode, x.SheetCode, x.TableCode }).HasDatabaseName("IX_ReportDatasetSource_Table");

        builder.HasOne<ReportDatasetRevision>().WithMany().HasForeignKey(x => x.RevisionId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetSource_Revision");
    }
}

/// <summary>Конфігурація <see cref="ReportDatasetMap"/> (<c>cfg.ReportDatasetMap</c>).</summary>
public sealed class ReportDatasetMapConfiguration : IEntityTypeConfiguration<ReportDatasetMap>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ReportDatasetMap> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ReportDatasetMap", "cfg", t =>
        {
            t.HasCheckConstraint("CK_ReportDatasetMap_Kind", "[Kind] BETWEEN 0 AND 4");
            t.HasTrigger("TR_ReportDatasetMap_Immutable");
        });
        builder.HasKey(x => new { x.SourceId, x.ColumnId }).HasName("PK_ReportDatasetMap");
        builder.Property(x => x.ArgsJson).HasMaxLength(2000);
        builder.HasIndex(x => x.RevisionId).HasDatabaseName("IX_ReportDatasetMap_Revision");
        builder.HasIndex(x => x.ColumnId).HasDatabaseName("IX_ReportDatasetMap_Column");

        builder.HasOne(x => x.Source).WithMany(x => x.Maps).HasForeignKey(x => x.SourceId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetMap_Source");
        builder.HasOne(x => x.Column).WithMany(x => x.Maps).HasForeignKey(x => x.ColumnId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetMap_Column");
        builder.HasOne<ReportDatasetRevision>().WithMany().HasForeignKey(x => x.RevisionId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_ReportDatasetMap_Revision");
    }
}
