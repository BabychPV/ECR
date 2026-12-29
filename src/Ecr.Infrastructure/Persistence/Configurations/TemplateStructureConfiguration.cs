using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="Template"/>.</summary>
public sealed class TemplateConfiguration : IEntityTypeConfiguration<Template>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Template> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ✎ P-1129-ACCESS-QZ (AC-7): ліміт документів на проєкт — щонайменше 1; NULL — без ліміту.
        builder.ToTable("Template", "cfg", t => t.HasCheckConstraint(
            "CK_Template_MaxDocumentsPerProject", "MaxDocumentsPerProject IS NULL OR MaxDocumentsPerProject >= 1"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Template_Code");
        builder.Property(x => x.TagsJson).HasMaxLength(1000);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_Template_Active");

        // ✎ B151: типово — скільки завгодно документів на проєкт (поведінка до B151; Land).
        builder.Property(x => x.SingleDocumentPerProject).HasDefaultValue(false, "DF_Template_SingleDocumentPerProject");

        // ✎ b14 (D-579): типово — стан періоду, як доти (Land, HSE400); HSE401 вмикає міграція B14.
        builder.Property(x => x.YearEditWindow).HasDefaultValue(false, "DF_Template_YearEditWindow");

        // ✎ hse400-direct-ref P2 (DESIGN §3, AC-12): налаштування шаблону як джерела DOCVALUE — умовчання зв'язки B80 (Any,
        // запит із причиною, перераховувати залежних); дані наявної зв'язки переносить міграція P2. ⚠ ValueGeneratedNever:
        // EF завжди пише значення сутності (умовчання схеми — лише для рядків, вставлених поза EF).
        builder.Property(x => x.SourceState).HasConversion<byte>()
               .HasDefaultValue(DocumentSourceState.Any, "DF_Template_SourceState").ValueGeneratedNever();
        builder.Property(x => x.SourcePolicy).HasConversion<byte>()
               .HasDefaultValue(DocumentSourcePolicy.ConfirmWithReason, "DF_Template_SourcePolicy").ValueGeneratedNever();
        builder.Property(x => x.SourceRecalculateDependents)
               .HasDefaultValue(true, "DF_Template_SourceRecalculateDependents").ValueGeneratedNever();
        builder.Property(x => x.SourceStateChangedAt).HasColumnType("datetime2(3)"); // P4
        builder.ToTable(t =>
        {
            t.HasCheckConstraint("CK_Template_SourceState", "[SourceState] IN (0, 1)");
            t.HasCheckConstraint("CK_Template_SourcePolicy", "[SourcePolicy] BETWEEN 0 AND 3");
        });
        builder.LocalizedText(x => x.NameL10n);
        builder.Property(x => x.ArchivedAt).HasColumnType("datetime2(3)");
        builder.Navigation(x => x.Versions).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>Конфігурація <see cref="SheetDef"/>.</summary>
public sealed class SheetDefConfiguration : IEntityTypeConfiguration<SheetDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SheetDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SheetDef", "cfg", t => t.HasTrigger("TR_SheetDef_Immutable"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.SheetGroup).HasMaxLength(64);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsMandatory).HasDefaultValue(false, "DF_SheetDef_Mand");
        builder.Property(x => x.IsCopyable).HasDefaultValue(false, "DF_SheetDef_Copy");
        builder.Property(x => x.IsVisible).HasDefaultValue(true, "DF_SheetDef_Vis");
        builder.Property(x => x.IsDeleted).HasDefaultValue(false, "DF_SheetDef_Del");
        builder.LocalizedText(x => x.NameL10n);

        builder.HasIndex(x => new { x.TemplateVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_SheetDef");

        builder.HasMany(x => x.Tables)
               .WithOne()
               .HasForeignKey(t => t.SheetDefId)
               .HasConstraintName("FK_TableDef_Sheet");
        builder.Navigation(x => x.Tables).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>Конфігурація <see cref="TableDef"/>.</summary>
public sealed class TableDefConfiguration : IEntityTypeConfiguration<TableDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TableDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TableDef", "cfg", t => t.HasTrigger("TR_TableDef_Immutable"));
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_TableDef_MaxRows",
            "RowMode = 0 OR MaxDynamicRows IS NULL OR MaxDynamicRows > 0"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.LayoutKind).HasConversion<byte>();
        builder.Property(x => x.RowMode).HasConversion<byte>();
        builder.Property(x => x.StorageMode).HasConversion<byte>();

        // ✎ R3 row-active-condition F2 (AC-1): правило «рядок не рахується» — JSON у версії шаблону.
        builder.Property(x => x.RowExclusionJson).HasColumnName("RowExclusionJson");
        builder.Ignore(x => x.RowExclusion);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        // ⚠ `ValueGeneratedNever`: значення ЗАВЖДИ надсилається з коду, а
        // DEFAULT лишається лише для вставок повз EF. Без цього EF (20601) не
        // надсилав би CLR-замовчування (0) і підставляв би DEFAULT схеми;
        // тут вони збігаються (0), тож втрати не було — але правило одне для
        // всіх переліків із DEFAULT, щоб наступна зміна DEFAULT не відкрила її.
        builder.Property(x => x.StorageMode).HasDefaultValueSql("0", "DF_TableDef_Storage").ValueGeneratedNever();
        builder.Property(x => x.IsDeleted).HasDefaultValue(false, "DF_TableDef_Del");
        builder.Property(x => x.ZeroInputMonthGivesZeroResults)
               .HasDefaultValue(false, "DF_TableDef_ZeroMonth").ValueGeneratedNever();
        builder.LocalizedText(x => x.NameL10n);

        builder.HasIndex(x => new { x.SheetDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_TableDef");

        builder.HasMany(x => x.Columns)
               .WithOne()
               .HasForeignKey(c => c.TableDefId)
               .HasConstraintName("FK_ColumnDef_Table");
        builder.Navigation(x => x.Columns).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasMany(x => x.HeaderGroups)
               .WithOne()
               .HasForeignKey(g => g.TableDefId)
               .HasConstraintName("FK_ColumnHeaderGroupDef_Table")
               .OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(x => x.HeaderGroups).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasMany(x => x.Rows)
               .WithOne()
               .HasForeignKey(r => r.TableDefId)
               .HasConstraintName("FK_RowDef_Table");
        builder.Navigation(x => x.Rows).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>Конфігурація <see cref="ColumnDef"/>.</summary>
/// <remarks>
/// ⚠ Тут оголошений <b>альтернативний ключ</b> <c>(TableDefId, Id)</c>. Без
/// нього EF не побудує складений FK із <c>doc.CellValue</c>, який і не дає
/// комірці потрапити в колонку чужої таблиці (ТЗ §13.5 п.3).
///
/// ⚠ Таблиця має тригер незмінності, тому <c>HasTrigger</c> обов'язковий: EF
/// Core 7+ використовує <c>OUTPUT</c> при <c>SaveChanges</c> і на таблиці з
/// тригером без цього оголошення падає в рантаймі.
/// </remarks>
public sealed class ColumnDefConfiguration : IEntityTypeConfiguration<ColumnDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ColumnDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ColumnDef", "cfg", t =>
        {
            t.HasTrigger("TR_ColumnDef_Immutable");
            t.HasCheckConstraint("CK_ColumnDef_Month", "IsMonthColumn = 0 OR MonthNumber BETWEEN 1 AND 12");
            t.HasCheckConstraint("CK_ColumnDef_Lookup", "DataType <> 5 OR LookupRegistryDefId IS NOT NULL");
            t.HasCheckConstraint("CK_ColumnDef_WidthPx", "WidthPx IS NULL OR WidthPx BETWEEN 40 AND 800");
        });
        builder.HasKey(x => x.Id);
        builder.HasAlternateKey(x => new { x.TableDefId, x.Id }).HasName("UQ_ColumnDef_ForFk");

        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.DataType).HasConversion<byte>();
        builder.Property(x => x.DefaultValue).HasMaxLength(400);
        builder.Property(x => x.DisplayFormat).HasMaxLength(50);
        builder.Property(x => x.LookupFilter).HasMaxLength(500);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsReadOnly).HasDefaultValue(false, "DF_ColumnDef_RO");
        builder.Property(x => x.IsRequired).HasDefaultValue(false, "DF_ColumnDef_Req");
        builder.Property(x => x.IsHidden).HasDefaultValue(false, "DF_ColumnDef_Hid");
        builder.Property(x => x.IsMonthColumn).HasDefaultValue(false, "DF_ColumnDef_Mon");
        builder.Property(x => x.IsBusinessKey).HasDefaultValue(false, "DF_ColumnDef_BK");
        builder.Property(x => x.IsScopeField).HasDefaultValue(false, "DF_ColumnDef_Sc");
        builder.Property(x => x.IsIndexed).HasDefaultValue(false, "DF_ColumnDef_Ix");
        builder.Property(x => x.IsDeleted).HasDefaultValue(false, "DF_ColumnDef_Del");
        builder.LocalizedText(x => x.HeaderL10n);
        builder.Ignore(x => x.IsComputed);
        builder.Ignore(x => x.ShowsTotal);

        builder.HasIndex(x => new { x.TableDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_ColumnDef");

        // B-18: «Where used» довідника й одиниці шукає колонки за посиланням —
        // без індексу скан усього cfg.ColumnDef (6000 рядків на стенді, 74
        // читання → 6). Без фільтра навмисно: таблиця мала, а фільтрований
        // індекс вимагав би QUOTED_IDENTIFIER ON від кожного запису в неї.
        builder.HasIndex(x => x.LookupRegistryDefId).HasDatabaseName("IX_ColumnDef_LookupRegistryDefId");
        builder.HasIndex(x => x.UnitId).HasDatabaseName("IX_ColumnDef_UnitId");

        // H08: a deleted column asks for those filled from it (the key below); without the index once through all columns for each of them.
        builder.HasIndex(x => x.CascadeFromColumnId).HasDatabaseName("IX_ColumnDef_CascadeFromColumnId");

        // F171: the columns of a table that are looked up in a registry, all that rpt.fn_PermitOfRow asks of them beside each result. ⛔ The function names
        // this index in a hint: without it the views of results do not answer (308).
        builder.HasIndex(x => new { x.TableDefId, x.DataType, x.IsDeleted, x.Ordinal })
               .IncludeProperties(x => new { x.Code, x.LookupRegistryDefId, x.IsMonthColumn, x.MonthNumber })
               .HasDatabaseName("IX_ColumnDef_TableLookup");

        // ⛔ Q-222: був у 02a-db-schema.md (FK_ColumnDef_Cascade), ніколи не
        // потрапив у цю конфігурацію.
        builder.HasOne<ColumnDef>()
               .WithMany()
               .HasForeignKey(x => x.CascadeFromColumnId)
               .HasConstraintName("FK_ColumnDef_Cascade");

        // ⛔ HSE301 U1 (аудит C6 п.1): одиниця колонки — зовнішній ключ. Без нього
        // видалена одиниця лишала колонку з висячим UnitId, і першим це бачив
        // перерахунок, а не адміністратор. Видалення одиниці — NO ACTION, як у
        // решти FK на uom.Unit: перелік «де використовується» дає 409 раніше.
        // Індекс під ключ — IX_ColumnDef_UnitId вище.
        builder.HasOne<Ecr.Domain.Entities.Units.Unit>()
               .WithMany()
               .HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_ColumnDef_Unit");

        // Група заголовків колонки (презентація). NO ACTION: заміна дерева спершу зісковзує колонки з груп.
        builder.HasOne<ColumnHeaderGroupDef>()
               .WithMany()
               .HasForeignKey(x => x.HeaderGroupId)
               .HasConstraintName("FK_ColumnDef_HeaderGroup")
               .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.HeaderGroupId).HasDatabaseName("IX_ColumnDef_HeaderGroupId");
    }
}

/// <summary>Конфігурація <see cref="ColumnHeaderGroupDef"/>.</summary>
public sealed class ColumnHeaderGroupDefConfiguration : IEntityTypeConfiguration<ColumnHeaderGroupDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ColumnHeaderGroupDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ColumnHeaderGroupDef", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.LocalizedText(x => x.HeaderL10n);

        builder.HasIndex(x => new { x.TableDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_ColumnHeaderGroupDef");

        builder.HasOne<ColumnHeaderGroupDef>()
               .WithMany()
               .HasForeignKey(x => x.ParentGroupId)
               .HasConstraintName("FK_ColumnHeaderGroupDef_Parent")
               .OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(x => x.ParentGroupId).HasDatabaseName("IX_ColumnHeaderGroupDef_ParentGroupId");
    }
}

/// <summary>Конфігурація <see cref="RowDef"/>.</summary>
public sealed class RowDefConfiguration : IEntityTypeConfiguration<RowDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RowDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RowDef", "cfg", t =>
        {
            t.HasTrigger("TR_RowDef_Immutable");
            t.HasCheckConstraint("CK_RowDef_Month", "MonthNumber BETWEEN 1 AND 12");
        });
        builder.HasKey(x => x.Id);

        // RowKeyValue ↔ колонка RowKey: властивість несе обгортку значеннєвого
        // типу, колонка — саме значення.
        builder.Property(x => x.RowKeyValue).HasColumnName("RowKey").HasMaxLength(100).IsRequired();
        builder.Property(x => x.RowKind).HasConversion<byte>();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsReadOnly).HasDefaultValue(false, "DF_RowDef_RO");
        builder.Property(x => x.CalculationRole).HasConversion<byte>()
               .HasDefaultValue(Domain.Enums.RowCalculationRole.None, "DF_RowDef_CalcRole").ValueGeneratedNever();
        builder.Property(x => x.CalculationTarget).HasMaxLength(RowDef.MaxCalculationTargetLength);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false, "DF_RowDef_Del");
        builder.LocalizedText(x => x.LabelL10n);

        // ✎ B175: дефолти комірок рядка — JSON без індексу й ключів (читає лише знімок версії).
        builder.Property(x => x.CellDefaultsJson).HasColumnName("CellDefaultsJson");
        builder.Ignore(x => x.CellDefaults);

        // ✎ no-hardcode-templates (квіз 14.12 п. 1): «назва для розрахунків» і запасні імена рядка-джерела.
        builder.Property(x => x.ExportName).HasMaxLength(128);
        builder.Property(x => x.ExportAliasesJson).HasMaxLength(1000);
        builder.Ignore(x => x.ExportAliases);

        builder.HasIndex(x => new { x.TableDefId, x.RowKeyValue })
               .IsUnique().HasDatabaseName("UQ_RowDef");

        // ⛔ Q-222: був у 02a-db-schema.md (FK_RowDef_Parent), ніколи не
        // потрапив у цю конфігурацію.
        builder.HasOne<RowDef>()
               .WithMany()
               .HasForeignKey(x => x.ParentRowDefId)
               .HasConstraintName("FK_RowDef_Parent");

        // The unit of a row, as FK_ColumnDef_Unit: no action, the list "where used" refuses the deletion of the unit before.
        builder.HasOne<Ecr.Domain.Entities.Units.Unit>()
               .WithMany()
               .HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_RowDef_Unit");
        builder.HasIndex(x => x.UnitId).HasDatabaseName("IX_RowDef_UnitId");
    }
}

/// <summary>Конфігурація <see cref="StyleDef"/>.</summary>
public sealed class StyleDefConfiguration : IEntityTypeConfiguration<StyleDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<StyleDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("StyleDef", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.FontName).HasMaxLength(64);
        builder.Property(x => x.FontSize).HasPrecision(4, 1);
        builder.Property(x => x.NumberFormat).HasMaxLength(50);
        builder.Property(x => x.BorderJson).HasMaxLength(500);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsBold).HasDefaultValue(false, "DF_Style_Bold");
        builder.Property(x => x.IsItalic).HasDefaultValue(false, "DF_Style_Ital");
        builder.Property(x => x.WrapText).HasDefaultValue(false, "DF_Style_Wrap");
        builder.HasIndex(x => new { x.TemplateVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_StyleDef");

        // ⛔ Q-222: був у 02a-db-schema.md (FK_StyleDef_TV), ніколи не
        // потрапив у цю конфігурацію.
        builder.HasOne<Domain.Entities.Configuration.TemplateVersion>()
               .WithMany()
               .HasForeignKey(x => x.TemplateVersionId)
               .HasConstraintName("FK_StyleDef_TV");
    }
}
