using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="CalcSubject"/> — розрахунку без документа (DESIGN-pi-composition-methodology §4.1).</summary>
public sealed class CalcSubjectConfiguration : IEntityTypeConfiguration<CalcSubject>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubject> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalcSubject", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubject_Grain", "[Grain] IN (1, 2, 3)"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(CalcSubject.MaxCodeLength).IsRequired();
        builder.Property(x => x.Name).HasMaxLength(CalcSubject.MaxNameLength).IsRequired();
        builder.Property(x => x.SourceQuery).HasColumnType("nvarchar(max)").IsRequired();
        builder.Property(x => x.RowKeyColumns).HasMaxLength(CalcSubject.MaxRowKeyColumnsLength).IsRequired();
        builder.Property(x => x.DateColumn).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.Grain).HasConversion<byte>().IsRequired();
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_CalcSubject_IsActive").ValueGeneratedNever();

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UX_CalcSubject_Code");

        builder.HasOne<DataSource>().WithMany().HasForeignKey(x => x.DataSourceId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_DataSource");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.MethodologyId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_Methodology");
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.SourceProjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_SourceProject");
    }
}

/// <summary>Конфігурація <see cref="CalcSubjectPeriod"/> — стану суб'єкта за період (DESIGN §4.3).</summary>
public sealed class CalcSubjectPeriodConfiguration : IEntityTypeConfiguration<CalcSubjectPeriod>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectPeriod> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalcSubjectPeriod", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectPeriod_Status", "[Status] IN (0, 1)"));
        builder.HasKey(x => new { x.CalcSubjectId, x.PeriodKey }).HasName("PK_CalcSubjectPeriod");
        builder.Property(x => x.Status).HasConversion<byte>().IsRequired();
        builder.Property(x => x.CompositionStamp).HasMaxLength(CalcSubjectPeriod.MaxStampLength);
        builder.Property(x => x.CalculatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.ApprovedAt).HasColumnType("datetime2(3)");
        builder.Ignore(x => x.IsApproved);

        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectPeriod_Subject");

        // ⚠ FK на прогін (NO ACTION): прибиральник неактуальних прогонів (SupersededResultsPurger) видаляє лише Superseded,
        // а LastRunId завжди вказує на Current прогін суб'єкта.
        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.LastRunId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectPeriod_Run");
        builder.HasIndex(x => x.LastRunId).HasDatabaseName("IX_CalcSubjectPeriod_LastRun");
    }
}
