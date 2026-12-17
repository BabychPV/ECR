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
        {
            t.HasCheckConstraint("CK_CalcSubject_Grain", "[Grain] IN (1, 2, 3)");

            // ✎ integ-calc-pi-1: потік — сутність джерела разом із колонкою ID події.
            t.HasCheckConstraint("CK_CalcSubject_Stream", "[SourceEntityId] IS NULL OR [EventIdColumn] IS NOT NULL");
            t.HasCheckConstraint("CK_CalcSubject_UnpackKind", "[UnpackKind] IN (0, 1)");

            // ✎ calc-pi-2b (AC-L): без методології — лише потік (довідковий: рядки без розрахунку).
            t.HasCheckConstraint("CK_CalcSubject_Methodology", "[MethodologyId] IS NOT NULL OR [SourceEntityId] IS NOT NULL");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(CalcSubject.MaxCodeLength).IsRequired();
        builder.Property(x => x.Name).HasMaxLength(CalcSubject.MaxNameLength).IsRequired();
        builder.Property(x => x.SourceQuery).HasColumnType("nvarchar(max)").IsRequired();
        builder.Property(x => x.RowKeyColumns).HasMaxLength(CalcSubject.MaxRowKeyColumnsLength).IsRequired();
        builder.Property(x => x.DateColumn).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.Grain).HasConversion<byte>().IsRequired();
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_CalcSubject_IsActive").ValueGeneratedNever();
        builder.Property(x => x.DeletedAt).HasColumnType("datetime2(3)"); // ✎ integ-source-delete-cascade

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UX_CalcSubject_Code");

        builder.HasOne<DataSource>().WithMany().HasForeignKey(x => x.DataSourceId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_DataSource");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.MethodologyId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_Methodology");
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.SourceProjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_SourceProject");

        // ✎ integ-calc-pi-1: потік — уся конфігурація як дані (DESIGN calc-universal-pi §2; людина 10.12 — проєкт + зміщення).
        builder.Property(x => x.EventIdColumn).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.ModifiedColumn).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.RangeColumn).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.ScheduleCron).HasMaxLength(CalcSubject.MaxCronLength);
        builder.Property(x => x.PermitFormColumn).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.PermitTypeCode).HasMaxLength(64);
        builder.Property(x => x.UnpackKind).HasConversion<byte>()
               .HasDefaultValue(CalcSubjectUnpackKind.None, "DF_CalcSubject_UnpackKind").ValueGeneratedNever();
        builder.Property(x => x.UnpackColumnPattern).HasMaxLength(CalcSubject.MaxColumnLength);
        builder.Property(x => x.UnpackSeparator).HasMaxLength(4);
        builder.Property(x => x.UnpackDropWithoutSeparator).HasDefaultValue(false, "DF_CalcSubject_UnpackDrop").ValueGeneratedNever();
        builder.Property(x => x.UnpackKeySlots).HasMaxLength(200);
        builder.Ignore(x => x.IsStream);

        builder.HasOne<SourceEntity>().WithMany().HasForeignKey(x => x.SourceEntityId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubject_SourceEntity");
        builder.HasIndex(x => x.SourceEntityId).HasDatabaseName("IX_CalcSubject_SourceEntity").HasFilter("[SourceEntityId] IS NOT NULL");
    }
}

/// <summary>✎ integ-calc-pi-1: слоти розпакування потоку.</summary>
public sealed class CalcSubjectSlotConfiguration : IEntityTypeConfiguration<CalcSubjectSlot>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectSlot> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectSlot", "calc");
        builder.HasKey(x => new { x.CalcSubjectId, x.Ordinal }).HasName("PK_CalcSubjectSlot");
        builder.Property(x => x.Name).HasMaxLength(CalcSubjectSlot.MaxNameLength).IsRequired();
        builder.Property(x => x.DataType).HasMaxLength(16).IsRequired();
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectSlot_Subject");
    }
}

/// <summary>✎ integ-calc-pi-1: правила методології рядка.</summary>
public sealed class CalcSubjectMethodologyRuleConfiguration : IEntityTypeConfiguration<CalcSubjectMethodologyRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectMethodologyRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectMethodologyRule", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectMethodologyRule_Op", "[Op] BETWEEN 1 AND 5"));
        builder.HasKey(x => new { x.CalcSubjectId, x.Ordinal }).HasName("PK_CalcSubjectMethodologyRule");
        builder.Property(x => x.Column).HasMaxLength(CalcSubject.MaxColumnLength).IsRequired();
        builder.Property(x => x.Op).HasConversion<byte>().IsRequired();
        builder.Property(x => x.Value).HasMaxLength(CalcSubjectRules.MaxValueLength);
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectMethodologyRule_Subject");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.MethodologyId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectMethodologyRule_Methodology");
        builder.HasIndex(x => x.MethodologyId).HasDatabaseName("IX_CalcSubjectMethodologyRule_Methodology");
    }
}

/// <summary>✎ integ-calc-pi-1: правила дозволу.</summary>
public sealed class CalcSubjectPermitRuleConfiguration : IEntityTypeConfiguration<CalcSubjectPermitRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectPermitRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectPermitRule", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectPermitRule_Op", "[Op] BETWEEN 1 AND 5"));
        builder.HasKey(x => new { x.CalcSubjectId, x.Ordinal }).HasName("PK_CalcSubjectPermitRule");
        builder.Property(x => x.Op).HasConversion<byte>().IsRequired();
        builder.Property(x => x.Value).HasMaxLength(CalcSubjectRules.MaxValueLength);
        builder.Property(x => x.PermitFlagField).HasMaxLength(CalcSubject.MaxColumnLength).IsRequired();
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectPermitRule_Subject");
    }
}

/// <summary>✎ integ-calc-pi-1: колонки широкого вигляду потоку.</summary>
public sealed class CalcSubjectViewColumnConfiguration : IEntityTypeConfiguration<CalcSubjectViewColumn>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectViewColumn> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectViewColumn", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectViewColumn_Kind", "[Kind] BETWEEN 1 AND 4"));
        builder.HasKey(x => new { x.CalcSubjectId, x.Ordinal }).HasName("PK_CalcSubjectViewColumn");
        builder.Property(x => x.Kind).HasConversion<byte>().IsRequired();
        builder.Property(x => x.SourceName).HasMaxLength(CalcSubject.MaxColumnLength).IsRequired();
        builder.Property(x => x.ColumnName).HasMaxLength(CalcSubject.MaxColumnLength).IsRequired();
        builder.Property(x => x.DataType).HasMaxLength(16).IsRequired();
        builder.HasIndex(x => new { x.CalcSubjectId, x.ColumnName }).IsUnique().HasDatabaseName("UX_CalcSubjectViewColumn_Name");
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectViewColumn_Subject");
    }
}

/// <summary>✎ integ-calc-pi-1: вхідні рядки потоку (поточний стан джерела).</summary>
public sealed class CalcSubjectSourceRowConfiguration : IEntityTypeConfiguration<CalcSubjectSourceRow>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectSourceRow> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectSourceRow", "calc");
        builder.HasKey(x => new { x.CalcSubjectId, x.RowKey }).HasName("PK_CalcSubjectSourceRow");
        builder.Property(x => x.RowKey).HasMaxLength(CalcSubjectSourceRow.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.EventId).HasMaxLength(CalcSubjectSourceRow.MaxEventIdLength).IsRequired();
        builder.Property(x => x.SourceTime).HasColumnType("datetime2(3)");
        builder.Property(x => x.RowDate).HasColumnType("datetime2(3)");
        builder.Property(x => x.ModifiedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.SyncedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.LocalDate).HasColumnType("date");
        builder.Property(x => x.ValuesJson).HasColumnType("nvarchar(max)").IsRequired();
        builder.Property(x => x.ValuesHash).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.HasIndex(x => new { x.CalcSubjectId, x.PeriodKey }).HasDatabaseName("IX_CalcSubjectSourceRow_Period");
        builder.HasIndex(x => new { x.CalcSubjectId, x.SourceTime }).HasDatabaseName("IX_CalcSubjectSourceRow_Range");

        // ✎ PERF-2 (аудит calc-perf): «станом на» довідкових потоків — умова COALESCE(RowDate, SourceTime) < межа. Як вираз вона
        // не шукається індексом, і кожне читання рядків довідкового потоку (прогін, прохід штампів кожні 10 хв) читало всі рядки
        // потоку разом із ValuesJson. Обчислювана колонка (НЕ збережена: додавання — лише метадані) + індекс: умова шукається,
        // а штамп (хеш, час синку) береться з самого індексу, без сторінок ValuesJson. Вираз той самий, що EF давав для
        // «RowDate ?? SourceTime», — результати й штампи не змінюються. Індекс створює міграція CSP01CalcSubjectPerf (ONLINE, де є).
        builder.Property(x => x.AsOfTime).HasColumnType("datetime2(3)").HasComputedColumnSql("COALESCE([RowDate], [SourceTime])", stored: false);
        builder.HasIndex(x => new { x.CalcSubjectId, x.AsOfTime }).HasDatabaseName("IX_CalcSubjectSourceRow_AsOf")
               .IncludeProperties(x => new { x.SourceTime, x.RowDate, x.ValuesHash, x.SyncedAt });
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectSourceRow_Subject");
    }
}

/// <summary>✎ integ-calc-pi-1: стан синку потоку за проєктом.</summary>
public sealed class CalcSubjectSyncStateConfiguration : IEntityTypeConfiguration<CalcSubjectSyncState>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectSyncState> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectSyncState", "calc");
        builder.HasKey(x => x.CalcSubjectId).HasName("PK_CalcSubjectSyncState");
        builder.Property(x => x.CalcSubjectId).ValueGeneratedNever();
        builder.Property(x => x.RangeSignature).HasMaxLength(CalcSubjectSyncState.MaxRangeSignatureLength).IsUnicode(false);
        builder.Property(x => x.WatermarkModified).HasColumnType("datetime2(3)");
        builder.Property(x => x.LastReconcileAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.LastSyncAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.LastStatus).HasMaxLength(16).IsRequired();
        builder.Property(x => x.Message).HasMaxLength(CalcSubjectSyncState.MaxMessageLength);
        builder.Property(x => x.DirtyPeriods).HasMaxLength(CalcSubjectSyncState.MaxPeriodsLength).IsUnicode(false);
        builder.Property(x => x.DeferredPeriods).HasMaxLength(CalcSubjectSyncState.MaxPeriodsLength).IsUnicode(false);
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectSyncState_Subject");
    }
}

/// <summary>✎ integ-calc-pi-1 (людина 10.12): звʼязок потоку з проєктом.</summary>
public sealed class CalcSubjectProjectConfiguration : IEntityTypeConfiguration<CalcSubjectProject>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectProject> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectProject", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectProject_Offsets", "[OffsetBeforeDays] BETWEEN 0 AND 366 AND [OffsetAfterDays] BETWEEN 0 AND 366"));
        builder.HasKey(x => new { x.CalcSubjectId, x.ProjectId }).HasName("PK_CalcSubjectProject");
        builder.HasIndex(x => x.ProjectId).HasDatabaseName("IX_CalcSubjectProject_Project");
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectProject_Subject");
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectProject_Project");
    }
}

/// <summary>✎ integ-calc-pi-1: фільтр обʼєкта звʼязку потоку з проєктом.</summary>
public sealed class CalcSubjectProjectFilterConfiguration : IEntityTypeConfiguration<CalcSubjectProjectFilter>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectProjectFilter> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectProjectFilter", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectProjectFilter_Op", "[Op] BETWEEN 1 AND 5"));
        builder.HasKey(x => new { x.CalcSubjectId, x.ProjectId, x.Ordinal }).HasName("PK_CalcSubjectProjectFilter");
        builder.Property(x => x.Column).HasMaxLength(CalcSubject.MaxColumnLength).IsRequired();
        builder.Property(x => x.Op).HasConversion<byte>().IsRequired();
        builder.Property(x => x.Value).HasMaxLength(CalcSubjectRules.MaxValueLength);
        builder.HasOne<CalcSubjectProject>().WithMany().HasForeignKey(x => new { x.CalcSubjectId, x.ProjectId })
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectProjectFilter_Link");
    }
}

/// <summary>✎ project-window (M2, рішення 15-A): проєкт-джерело документів суб'єкта на рік.</summary>
public sealed class CalcSubjectSourceProjectConfiguration : IEntityTypeConfiguration<CalcSubjectSourceProject>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectSourceProject> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectSourceProject", "calc", t =>
            t.HasCheckConstraint("CK_CalcSubjectSourceProject_Year", "[Year] BETWEEN 1900 AND 9999"));
        builder.HasKey(x => new { x.CalcSubjectId, x.Year }).HasName("PK_CalcSubjectSourceProject");
        builder.HasIndex(x => x.ProjectId).HasDatabaseName("IX_CalcSubjectSourceProject_Project");
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectSourceProject_Subject");
        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectSourceProject_Project");
    }
}

/// <summary>✎ project-window (M2, §7.4): розбіжності потоку за місяці без запуску.</summary>
public sealed class CalcSubjectIssueConfiguration : IEntityTypeConfiguration<CalcSubjectIssue>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalcSubjectIssue> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("CalcSubjectIssue", "calc");
        builder.HasKey(x => x.Id).HasName("PK_CalcSubjectIssue");
        builder.Property(x => x.RowKey).HasMaxLength(CalcSubjectSourceRow.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(CalcSubjectIssue.MaxKindLength).IsRequired();
        builder.Property(x => x.DetectedAt).HasColumnType("datetime2(3)").IsRequired();
        builder.Property(x => x.ResolvedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.Details).HasColumnType("nvarchar(max)");

        // Читання стану потоку й зняття розбіжностей місяця — за потоком і місяцем.
        builder.HasIndex(x => new { x.CalcSubjectId, x.PeriodKey }).HasDatabaseName("IX_CalcSubjectIssue_Period");
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectIssue_Subject");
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

        // ✎ project-window (M2, рішення 10-A): журнал останнього повернення погодженого місяця в роботу. Без FK на
        // користувача — як ApprovedByUserId.
        builder.Property(x => x.ReopenedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.ReopenReason).HasMaxLength(CalcSubjectPeriod.MaxReopenReasonLength);

        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CalcSubjectPeriod_Subject");

        // ⚠ LastRunId — вказівник без FK: зовнішній ключ на calc.CalculationRun зробив би таблицю «дочірньою прогону» для
        // перенесення документа (tools/document-move: Reverse видаляє дочірні рядки прогонів), хоча прогін суб'єкта ніколи
        // не належить документу. Пише його лише CalcSubjectStore в транзакції прогону; вказує на Current прогін.
        builder.HasIndex(x => x.LastRunId).HasDatabaseName("IX_CalcSubjectPeriod_LastRun");
    }
}
