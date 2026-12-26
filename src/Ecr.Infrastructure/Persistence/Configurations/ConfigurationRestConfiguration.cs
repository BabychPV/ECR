using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Units;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="FormulaDef"/>.</summary>
/// <remarks>
/// ⚠ Таблиця має тригер незмінності — <c>HasTrigger</c> обов'язковий.
/// <c>EvaluationOrder</c> заповнюється при <c>Publish</c>, а не в рантаймі
/// (ФВ-9.4): це результат топологічного сортування, а не поле, яке хтось
/// виставляє руками.
/// </remarks>
public sealed class FormulaDefConfiguration : IEntityTypeConfiguration<FormulaDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<FormulaDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("FormulaDef", "cfg", t =>
        {
            t.HasTrigger("TR_FormulaDef_Immutable");
            t.HasCheckConstraint(
                "CK_Formula_Scope",
                "(Scope = 0 AND ColumnDefId IS NOT NULL) OR " +
                "(Scope = 1 AND RowDefId IS NOT NULL) OR " +
                "(Scope = 2 AND ColumnDefId IS NOT NULL AND RowDefId IS NOT NULL)");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Scope).HasConversion<byte>();
        builder.Property(x => x.Dialect).HasConversion<byte>();
        builder.Property(x => x.Expression).HasMaxLength(FormulaDef.MaxExpressionLength).IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        // ⚠ `ValueGeneratedNever`: значення ЗАВЖДИ надсилається з коду, а
        // DEFAULT лишається лише для вставок повз EF. Без цього EF (20601) не
        // надсилав би CLR-замовчування (0) і підставляв би DEFAULT схеми;
        // тут вони збігаються (0), тож втрати не було — але правило одне для
        // всіх переліків із DEFAULT, щоб наступна зміна DEFAULT не відкрила її.
        builder.Property(x => x.Dialect).HasDefaultValueSql("0", "DF_Formula_Dialect").ValueGeneratedNever();
        builder.Property(x => x.EvaluationOrder).HasDefaultValue(0, "DF_Formula_Order");
        builder.Property(x => x.IsCrossSheet).HasDefaultValue(false, "DF_Formula_Cross");
        builder.Property(x => x.IsSnapshot).HasDefaultValue(false, "DF_Formula_Snap");
        builder.Property(x => x.IsDeleted).HasDefaultValue(false, "DF_Formula_Del");

        // ✎ D-461: «Дозволити ручне значення». ADD з DEFAULT на наявній таблиці — лише метадані.
        builder.Property(x => x.AllowManualOverride).HasDefaultValue(false, "DF_Formula_AllowOverride");

        // ⛔ `.WithMany(t => t.Formulas)` обов'язково: інакше `TableDef.Formulas`
        // лишається неоголошеною навігацією, і EF заводить ДРУГИЙ, тіньовий
        // зовнішній ключ (`TableDefId1`) саме під неї — з ним публікація
        // (яка читає структуру через цю навігацію) і кеш метаданих (який читає
        // напряму за `TableDefId`) бачать різні формули за однакового запису
        // (`Q-163`). Той самий прийом уже застосований нижче для
        // `RegistryDef.Fields`.
        builder.HasOne<TableDef>().WithMany(t => t.Formulas).HasForeignKey(x => x.TableDefId)
               .HasConstraintName("FK_Formula_Table");

        // Which table a formula belongs to, without its text: the staleness marks ask it for every formula that reads a registry
        // (StaleFormulaRegistries). 107,000 formulas: 250 pages instead of 8,190.
        builder.HasIndex(x => x.TableDefId)
               .HasDatabaseName("IX_FormulaDef_Table")
               .IncludeProperties(x => new { x.IsDeleted });

        // The formula of a row: a report asks for each cell whether its row is a total (rpt.fn_TotalRows). Without the index every question
        // went through all formulas.
        builder.HasIndex(x => x.RowDefId)
               .HasDatabaseName("IX_FormulaDef_Row")
               .IncludeProperties(x => new { x.TableDefId, x.IsDeleted })
               .HasFilter("[RowDefId] IS NOT NULL");
    }
}

/// <summary>Конфігурація <see cref="FormulaDependency"/>.</summary>
/// <remarks>
/// Зворотний індекс по цій таблиці — основа інкрементного перерахунку.
/// <c>RowKey</c> тут завжди <b>конкретний</b>: діапазони розкриваються при
/// <c>Publish</c>, у рантаймі їх не існує (B03 §4).
/// </remarks>
public sealed class FormulaDependencyConfiguration : IEntityTypeConfiguration<FormulaDependency>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<FormulaDependency> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("FormulaDependency", "cfg", t =>
        {
            t.HasTrigger("TR_FormulaDependency_Immutable");
            t.HasCheckConstraint(
                "CK_FDep_Source",
                "(SourceKind = 0 AND FormulaDefId IS NOT NULL) OR (SourceKind = 1 AND BindingId IS NOT NULL)"
                + " OR (SourceKind = 2 AND MethodologyVersionId IS NOT NULL AND DependsOnKind = 6 AND SourceTableKind IS NOT NULL)");

            // ✎ hse400-direct-ref P2: ребро DOCVALUE (вид 6) завжди названо шаблоном-джерелом, і лише воно.
            t.HasCheckConstraint(
                "CK_FDep_SourceDocument",
                "(DependsOnKind = 6 AND SourceTemplateId IS NOT NULL) OR (DependsOnKind <> 6 AND SourceTemplateId IS NULL)");

            // ✎ no-hardcode PR3: опис таблиці джерела — лише на ребрі DOCVALUE, і рівно та посилка, яку названо видом.
            t.HasCheckConstraint(
                "CK_FDep_SourceRead",
                "(SourceTableKind IS NULL AND SourceTableDefId IS NULL AND SourceRegistryDefId IS NULL AND SourceRegistryField IS NULL)"
                + " OR (DependsOnKind = 6 AND ("
                + "(SourceTableKind = 0 AND SourceTableDefId IS NULL AND SourceRegistryDefId IS NULL AND SourceRegistryField IS NULL)"
                + " OR (SourceTableKind = 1 AND SourceTableDefId IS NOT NULL AND SourceRegistryDefId IS NULL AND SourceRegistryField IS NULL)"
                + " OR (SourceTableKind = 2 AND SourceTableDefId IS NULL AND SourceRegistryDefId IS NOT NULL AND SourceRegistryField IS NOT NULL)))");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.RowKey).HasMaxLength(100);
        builder.Property(x => x.FilterJson).HasColumnType("nvarchar(max)");

        // ✎ no-hardcode PR3: посилки DOCVALUE — похідні дані публікації (як cfg.RegistryUse): без FK, переписуються
        // публікацією; читач, що не знайшов таблицю/довідник за id, бере всі таблиці шаблону-джерела.
        builder.Property(x => x.SourceRegistryField).HasMaxLength(128);
        builder.Ignore(x => x.SourceTableCode);
        builder.Ignore(x => x.SourceRegistryCode);
        builder.HasIndex(x => x.MethodologyVersionId)
               .HasDatabaseName("IX_FormulaDependency_MethodologyVersion")
               .HasFilter("[MethodologyVersionId] IS NOT NULL");

        builder.HasOne<FormulaDef>().WithMany().HasForeignKey(x => x.FormulaDefId)
               .HasConstraintName("FK_FDep_Formula");

        // ✎ hse400-direct-ref P2: шаблон-джерело ребра DOCVALUE (граф залежностей документів читає за ним) — фільтрований
        // індекс: ребер виду 6 одиниці на тисячі.
        builder.HasOne<Template>().WithMany().HasForeignKey(x => x.SourceTemplateId)
               .HasConstraintName("FK_FDep_SourceTemplate");
        builder.HasIndex(x => x.SourceTemplateId)
               .HasDatabaseName("IX_FormulaDependency_SourceTemplate")
               .HasFilter("[SourceTemplateId] IS NOT NULL");

        // Індекс під зворотний пошук «які формули залежать від цієї комірки».
        builder.HasIndex(x => new { x.TableDefId, x.RowKey, x.ColumnDefId })
               .HasDatabaseName("IX_FormulaDependency_Reverse");

        // ⛔ F4-02 (audit-9): граф версії (`ListFormulaDependenciesAsync`) з'єднується за FormulaDefId,
        // а `ForeignKeyIndexConvention` вимкнено (`EcrDbContext`) — під `FK_FDep_Formula` індексу не було.
        // Кожен прогін формул (≈ кожне автозбереження) переглядав таблицю графів УСІХ опублікованих
        // версій, і вона лише росте. `TableDefId` у `_Reverse` — таблиця-ДЖЕРЕЛО, для вибірки за
        // версією він не придатний.
        // ⚠ Покривний (INCLUDE усіх стовпців), бо запит бере рядок цілком: без INCLUDE кожен рядок
        // платив би key lookup, і на кількох версіях оптимізатор однаково обрав би скан. Нефільтрований:
        // предикат `IS NOT NULL` з'єднання не зіставляється з фільтром індексу надійно. Ключ збігається
        // з `ORDER BY FormulaDefId, SortOrder` запиту. Таблиця довідникова й вузька — подвоєння дешеве.
        builder.HasIndex(x => new { x.FormulaDefId, x.SortOrder })
               .HasDatabaseName("IX_FormulaDependency_Formula")
               .IncludeProperties(x => new
               {
                   x.SourceKind, x.BindingId, x.DependsOnKind, x.TableDefId, x.RowKey,
                   x.ColumnDefId, x.FilterJson, x.PeriodOffset, x.SourceTemplateId,
                   x.MethodologyVersionId, x.SourceTableKind, x.SourceTableDefId, x.SourceRegistryDefId, x.SourceRegistryField,
               });
    }
}

/// <summary>Конфігурація <see cref="ValidationRule"/>.</summary>
public sealed class ValidationRuleConfiguration : IEntityTypeConfiguration<ValidationRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ValidationRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ValidationRule", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Severity).HasConversion<byte>();
        builder.Property(x => x.Expression).HasMaxLength(ValidationRule.MaxExpressionLength).IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_VRule_Active");
        builder.HasIndex(x => new { x.TableDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_ValidationRule");
    }
}

/// <summary>Конфігурація <see cref="TableRelationDef"/>.</summary>
public sealed class TableRelationDefConfiguration : IEntityTypeConfiguration<TableRelationDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TableRelationDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TableRelationDef", "cfg", t => t.HasCheckConstraint(
            "CK_Rel_NotSelf", "SourceTableDefId <> TargetTableDefId"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.RelationKind).HasConversion<byte>();
        builder.Property(x => x.MatchJson).HasColumnType("nvarchar(max)").IsRequired();
        builder.Property(x => x.MapJson).HasColumnType("nvarchar(max)");

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.OnSourceChange).HasDefaultValueSql("0", "DF_Rel_OnChange");
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_Rel_Active");
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_TableRelationDef");

        // ⛔ Q-222: були в 02a-db-schema.md (FK_Rel_Source/_Target), ніколи не
        // потрапили в цю конфігурацію.
        builder.HasOne<TableDef>()
               .WithMany()
               .HasForeignKey(x => x.SourceTableDefId)
               .HasConstraintName("FK_Rel_Source");

        builder.HasOne<TableDef>()
               .WithMany()
               .HasForeignKey(x => x.TargetTableDefId)
               .HasConstraintName("FK_Rel_Target");
    }
}

/// <summary>Конфігурація <see cref="PeriodAccessRuleDef"/>.</summary>
public sealed class PeriodAccessRuleDefConfiguration : IEntityTypeConfiguration<PeriodAccessRuleDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PeriodAccessRuleDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("PeriodAccessRuleDef", "cfg", t =>
        {
            t.HasCheckConstraint("CK_PAR_Target", "SheetDefId IS NOT NULL OR TableDefId IS NOT NULL");
            t.HasCheckConstraint(
                "CK_PAR_Range",
                "FromSequence IS NULL OR ToSequence IS NULL OR FromSequence <= ToSequence");

            // ⛔ Обов'язковий параметр на кожен вид правила. Правило
            // `SourceWindow` без колонки-джерела не блокує нічого і
            // виглядає працездатним — саме та мовчазна порожнеча, яку
            // виловлював увесь `A7`.
            t.HasCheckConstraint(
                "CK_PAR_Kind",
                "(RuleKind = 4 AND SourceColumnDefId IS NOT NULL) OR "
                + "(RuleKind = 3 AND RelativeOffset IS NOT NULL) OR "
                + "(RuleKind = 5 AND ConditionExpr IS NOT NULL) OR "
                + "RuleKind IN (0, 1, 2)");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.OnOutOfWindow).HasConversion<byte>();
        builder.Property(x => x.RuleKind).HasConversion<byte>();
        builder.Property(x => x.RowKind).HasConversion<byte>();
        builder.Property(x => x.ConditionExpr).HasMaxLength(1000);

        // ⚠ Зовнішній ключ, а не «просто число»: без нього правило
        // пережило б видалення колонки і мовчки перестало б знаходити
        // вікно — тобто дозволило б усе.
        builder.HasOne<ColumnDef>()
               .WithMany()
               .HasForeignKey(x => x.SourceColumnDefId)
               .HasConstraintName("FK_PAR_SourceColumn")
               .OnDelete(DeleteBehavior.Restrict);

        // ⛔ Q-222: були в 02a-db-schema.md (FK_PAR_TV/_Sheet/_Table), ніколи
        // не потрапили в цю конфігурацію. RoleId навмисно без FK — так само
        // в 02a-db-schema.md, там немає CONSTRAINT для нього.
        builder.HasOne<TemplateVersion>()
               .WithMany()
               .HasForeignKey(x => x.TemplateVersionId)
               .HasConstraintName("FK_PAR_TV");

        builder.HasOne<SheetDef>()
               .WithMany()
               .HasForeignKey(x => x.SheetDefId)
               .HasConstraintName("FK_PAR_Sheet");

        builder.HasOne<TableDef>()
               .WithMany()
               .HasForeignKey(x => x.TableDefId)
               .HasConstraintName("FK_PAR_Table");
    }
}

/// <summary>Конфігурація <see cref="SheetGroupRule"/>.</summary>
public sealed class SheetGroupRuleConfiguration : IEntityTypeConfiguration<SheetGroupRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SheetGroupRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SheetGroupRule", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.SheetGroup).HasMaxLength(64).IsRequired();
        builder.Property(x => x.TargetGroup).HasMaxLength(64);

        // ⛔ Q-222: був у 02a-db-schema.md (FK_SGR_TV), ніколи не потрапив у
        // цю конфігурацію.
        builder.HasOne<TemplateVersion>()
               .WithMany()
               .HasForeignKey(x => x.TemplateVersionId)
               .HasConstraintName("FK_SGR_TV");
    }
}

/// <summary>Конфігурація <see cref="RegistryDef"/>.</summary>
/// <remarks>
/// <c>DataRevision</c> і <c>DefinitionVersion</c> — різні осі (ФВ-13.2):
/// перша росте від зміни <b>записів</b>, друга — від зміни <b>складу полів</b>.
/// </remarks>
public sealed class RegistryDefConfiguration : IEntityTypeConfiguration<RegistryDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RegistryDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RegistryDef", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.SourceKind).HasConversion<byte>();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsTemporal).HasDefaultValue(false, "DF_RegDef_Temp");
        // ⛔ `ValueGeneratedNever`: значення ЗАВЖДИ надсилається з коду, а
        // DEFAULT лишається лише для вставок повз EF. Без цього EF (20601)
        // вважав `External` (= 0, CLR-замовчування) «незаданим» і на INSERT
        // мовчки підставляв DEFAULT схеми (`2` = `Local`). Конструктор
        // сутності задає значення явно, тож на DEFAULT схеми код не
        // покладається.
        builder.Property(x => x.SourceKind).HasDefaultValueSql("2", "DF_RegDef_Src").ValueGeneratedNever();
        builder.Property(x => x.DataRevision).HasDefaultValue(0, "DF_RegDef_Rev");
        builder.Property(x => x.DefinitionVersion).HasDefaultValue(1, "DF_RegDef_Ver");
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_RegDef_Act");

        // RK02 (D-157, D-163). `ValueGeneratedNever` — з тієї самої причини, що
        // й `SourceKind` вище: значення завжди йде з коду, DEFAULT лише для
        // вставок повз EF.
        builder.Property(x => x.CodeMode).HasConversion<byte>()
               .HasDefaultValueSql("0", "DF_RegDef_CodeMode").ValueGeneratedNever();
        builder.Property(x => x.IsHierarchical).HasDefaultValue(false, "DF_RegDef_Hier");

        // ✎ no-hardcode-templates (людина 14.12): політика видалення і системна роль — у даних, не переліками кодів у коді.
        builder.ToTable(t => t.HasCheckConstraint("CK_RegistryDef_DeletionPolicy", "DeletionPolicy IN (0, 1, 2)"));
        builder.Property(x => x.DeletionPolicy).HasDefaultValueSql("0", "DF_RegDef_DeletionPolicy").ValueGeneratedNever();
        builder.Property(x => x.SystemRole).HasMaxLength(64);
        builder.HasIndex(x => x.SystemRole).IsUnique().HasFilter("[SystemRole] IS NOT NULL")
               .HasDatabaseName("UX_RegistryDef_SystemRole");
        builder.Property(x => x.DataChangedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.DefinitionUpdatedAt).HasColumnType("datetime2(3)");

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_RegistryDef");
        builder.Navigation(x => x.Fields).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary>Configuration of <see cref="RegistryLevelDef"/> — levels of a hierarchical registry (NAE plan N1).</summary>
public sealed class RegistryLevelDefConfiguration : IEntityTypeConfiguration<RegistryLevelDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RegistryLevelDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RegistryLevelDef", "cfg", t => t.HasCheckConstraint(
            "CK_RegLevel_Ordinal", "Ordinal >= 1"));
        builder.HasKey(x => x.Id).HasName("PK_RegistryLevelDef");
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.LocalizedText(x => x.NameL10n);
        builder.Property(x => x.IsOptional).HasDefaultValue(false, "DF_RegLevel_Opt");
        builder.Property(x => x.AllowsSelfNesting).HasDefaultValue(false, "DF_RegLevel_SelfNest");

        builder.HasIndex(x => new { x.RegistryDefId, x.Ordinal })
               .IsUnique().HasDatabaseName("UQ_RegistryLevelDef_Ordinal");
        builder.HasIndex(x => new { x.RegistryDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_RegistryLevelDef_Code");

        builder.HasOne<RegistryDef>().WithMany().HasForeignKey(x => x.RegistryDefId)
               .HasConstraintName("FK_RegLevel_Registry");
    }
}

/// <summary>Конфігурація <see cref="RegistryFieldDef"/>.</summary>
public sealed class RegistryFieldDefConfiguration : IEntityTypeConfiguration<RegistryFieldDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RegistryFieldDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ⛔ Композиція — лише на полі `Lookup` (`DataType = 5`, D-155): база
        // тримає інваріант і для вставок повз домен (імпорт, скрипти). Без
        // нього «частиною батька» ставало б поле, в якому батька немає, — і
        // каскад видалення та видимість дітей шукали б посилання в порожнечі.
        builder.ToTable("RegistryFieldDef", "cfg", t =>
        {
            t.HasCheckConstraint(
                "CK_RegField_Rel",
                "RelationKind BETWEEN 0 AND 1 AND OnParentDelete BETWEEN 0 AND 1");
            t.HasCheckConstraint("CK_RegField_Composition", "RelationKind = 0 OR DataType = 5");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.DataType).HasConversion<byte>();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsRequired).HasDefaultValue(false, "DF_RegField_Req");
        builder.Property(x => x.IsKey).HasDefaultValue(false, "DF_RegField_Key");
        builder.Property(x => x.RelationKind).HasConversion<byte>()
               .HasDefaultValueSql("0", "DF_RegField_Rel").ValueGeneratedNever();
        builder.Property(x => x.OnParentDelete).HasConversion<byte>()
               .HasDefaultValueSql("0", "DF_RegField_OnDel").ValueGeneratedNever();
        builder.HasIndex(x => new { x.RegistryDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_RegistryFieldDef");
        // .WithMany(r => r.Fields) обов'язково: інакше RegistryDef.Fields стає
        // другим зв'язком і тягне за собою тіньову колонку RegistryDefId1.
        builder.HasOne<RegistryDef>().WithMany(r => r.Fields).HasForeignKey(x => x.RegistryDefId)
               .HasConstraintName("FK_RegField_Registry");

        // ⛔ HSE301 U1 (аудит C6 п.1): одиниця поля — зовнішній ключ, як у
        // ColumnDef (FK_ColumnDef_Unit). Видалення одиниці — NO ACTION.
        // ⚠ Індексу під ключ немає навмисно: таблиця мала (поля описів довідників),
        // і перевірка ключа при видаленні одиниці сканує її за мілісекунди.
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_RegField_Unit");

        // NAE node types (human 03.11): a field belongs to one level of its hierarchical registry (null — all levels).
        // NO ACTION: a level with bound fields is refused by the hierarchy save (409 levelHasFields) before the delete.
        builder.HasOne<RegistryLevelDef>().WithMany().HasForeignKey(x => x.LevelId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_RegField_Level");
        builder.HasIndex(x => x.LevelId).HasDatabaseName("IX_RegistryFieldDef_Level").HasFilter("[LevelId] IS NOT NULL");

        // integ-permit-field-roles: one field per role in a registry.
        builder.Property(x => x.SystemRole).HasMaxLength(64);
        builder.HasIndex(x => new { x.RegistryDefId, x.SystemRole }).IsUnique().HasFilter("[SystemRole] IS NOT NULL")
               .HasDatabaseName("UX_RegistryFieldDef_SystemRole");
    }
}

/// <summary>Конфігурація <see cref="RegistryRuleDef"/> — правил довідника.</summary>
/// <remarks>
/// ⛔ Обмеження <c>CK_RegRule_Kind</c> тримає перелік із <b>чотирьох</b> видів
/// на рівні бази (<c>H-10</c>). Перевірки в конструкторі сутності мало: записи
/// приходять і скриптами міграції, а вид поза переліком дає правило, яке рушій
/// не знає — воно не спрацьовує ніколи і виглядає при цьому налаштованим.
/// </remarks>
public sealed class RegistryRuleDefConfiguration : IEntityTypeConfiguration<RegistryRuleDef>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RegistryRuleDef> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RegistryRuleDef", "cfg", t => t.HasCheckConstraint(
            "CK_RegRule_Kind", "RuleKind BETWEEN 0 AND 3"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.RuleKind).HasConversion<byte>();
        builder.Property(x => x.Severity).HasConversion<byte>();
        builder.Property(x => x.Expression).HasMaxLength(RegistryRuleDef.MaxExpressionLength).IsRequired();
        builder.Property(x => x.ParametersJson).HasColumnType("nvarchar(max)");
        builder.LocalizedText(x => x.MessageL10n).HasColumnName("MessageL10n");
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_RegRule_Act");

        builder.HasIndex(x => new { x.RegistryDefId, x.Code })
               .IsUnique().HasDatabaseName("UQ_RegistryRuleDef");

        builder.HasOne<RegistryDef>().WithMany().HasForeignKey(x => x.RegistryDefId)
               .HasConstraintName("FK_RegRule_Registry");
    }
}

/// <summary>Конфігурація <see cref="CalculationBinding"/>.</summary>
public sealed class CalculationBindingConfiguration : IEntityTypeConfiguration<CalculationBinding>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationBinding> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationBinding", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.OutputCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.MatchJson).HasColumnType("nvarchar(max)").IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_CalcBind_Act");
        builder.HasIndex(x => new { x.ColumnDefId, x.MethodologyId, x.OutputCode })
               .IsUnique().HasDatabaseName("UQ_CalculationBinding");

        // R4: every final approval, grid and run reads the bindings of a few tables; without the index each reads the bindings of
        // all versions. Covering, or the server goes back to the scan for a large sheet.
        builder.HasIndex(x => x.TableDefId)
               .IncludeProperties(x => new { x.IsActive, x.ColumnDefId, x.MethodologyId, x.OutputCode, x.MatchJson })
               .HasDatabaseName("IX_CalculationBinding_Table");

        // ⛔ Q-222: були в 02a-db-schema.md (FK_CalcBind_Table/_Column), ніколи
        // не потрапили в цю конфігурацію. MethodologyId навмисно без FK — так
        // само в 02a-db-schema.md.
        builder.HasOne<TableDef>()
               .WithMany()
               .HasForeignKey(x => x.TableDefId)
               .HasConstraintName("FK_CalcBind_Table");

        builder.HasOne<ColumnDef>()
               .WithMany()
               .HasForeignKey(x => x.ColumnDefId)
               .HasConstraintName("FK_CalcBind_Column");
    }
}

/// <summary>Конфігурація <see cref="Dimension"/>.</summary>
public sealed class DimensionConfiguration : IEntityTypeConfiguration<Dimension>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Dimension> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Dimension", "uom", t => t.HasCheckConstraint(
            "CK_Dim_Derived",
            "IsDerived = 0 OR (NumeratorDimensionId IS NOT NULL AND DenominatorDimensionId IS NOT NULL)"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsDerived).HasDefaultValue(false, "DF_Dim_Derived");
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Dimension_Code");

        // ⛔ Q-222: були в 02a-db-schema.md (FK_Dim_Num/_Den/_BaseUnit), ніколи
        // не потрапили в цю конфігурацію. BaseUnitId — двосторонній зв'язок
        // із uom.Unit (Unit.DimensionId вказує назад) — схема свідомо додає
        // цей FK окремим ALTER TABLE (02a-db-schema.md:846-847) через ту саму
        // циклічність, що doc.Project.CurrentPeriodId/doc.Period.
        builder.HasOne<Dimension>()
               .WithMany()
               .HasForeignKey(x => x.NumeratorDimensionId)
               .HasConstraintName("FK_Dim_Num");

        builder.HasOne<Dimension>()
               .WithMany()
               .HasForeignKey(x => x.DenominatorDimensionId)
               .HasConstraintName("FK_Dim_Den");

        builder.HasOne<Unit>()
               .WithMany()
               .HasForeignKey(x => x.BaseUnitId)
               .HasConstraintName("FK_Dim_BaseUnit");
    }
}

/// <summary>Конфігурація <see cref="Unit"/>.</summary>
/// <remarks>
/// <c>FactorToBase</c> і <c>OffsetToBase</c> — <see cref="decimal"/>, не
/// <c>float</c>: похибка коефіцієнта множиться на кожне значення у звіті
/// (<c>D-30</c>).
/// </remarks>
public sealed class UnitConfiguration : IEntityTypeConfiguration<Unit>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Unit> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Unit", "uom", t =>
        {
            t.HasCheckConstraint("CK_Unit_Factor", "FactorToBase <> 0");
            t.HasCheckConstraint("CK_Unit_Base", "IsBase = 0 OR (FactorToBase = 1 AND OffsetToBase = 0)");
            t.HasCheckConstraint("CK_Unit_Limits", "MinValue < MaxValue");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();

        // decimal(38,18), а не (28,12): коефіцієнт множиться на кожне значення
        // у звіті, і зрізана 13-та цифра стає розбіжністю в тоннах (D-30).
        builder.Property(x => x.FactorToBase).HasPrecision(38, 18);
        builder.Property(x => x.OffsetToBase).HasPrecision(38, 18);

        // As the numbers they are compared with (doc.CellValue.ValueNumeric).
        builder.Property(x => x.MinValue).HasPrecision(34, 16);
        builder.Property(x => x.MaxValue).HasPrecision(34, 16);
        builder.Property(x => x.DisplayFormat).HasMaxLength(50);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsBase).HasDefaultValue(false, "DF_Unit_Base");
        builder.Property(x => x.FactorToBase).HasDefaultValue(1m, "DF_Unit_Factor");
        builder.Property(x => x.OffsetToBase).HasDefaultValue(0m, "DF_Unit_Offset");
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_Unit_Active");
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Unit_Code");

        // Базова одиниця в розмірності може бути лише одна: дві означали б два
        // різні «нулі» для перетворень (ФВ-16.2).
        builder.HasIndex(x => x.DimensionId)
               .IsUnique()
               .HasFilter("[IsBase] = 1")
               .HasDatabaseName("UX_Unit_BasePerDimension");

        builder.HasOne<Dimension>().WithMany().HasForeignKey(x => x.DimensionId)
               .HasConstraintName("FK_Unit_Dim");

        // ⛔ Q-222: були в 02a-db-schema.md (FK_Unit_Num/_Den), ніколи не
        // потрапили в цю конфігурацію.
        builder.HasOne<Unit>()
               .WithMany()
               .HasForeignKey(x => x.NumeratorUnitId)
               .HasConstraintName("FK_Unit_Num");

        builder.HasOne<Unit>()
               .WithMany()
               .HasForeignKey(x => x.DenominatorUnitId)
               .HasConstraintName("FK_Unit_Den");
    }
}

/// <summary>Конфігурація <see cref="UnitConversion"/>.</summary>
/// <remarks>
/// ⚠ Конверсія існує <b>лише в межах однієї розмірності</b>. Перехід
/// «маса ↔ об'єм» сюди не потрапляє ніколи: це контекстний коефіцієнт
/// (щільність), і він живе в константах методології (ФВ-16.5, <c>D-75</c>).
/// </remarks>
public sealed class UnitConversionConfiguration : IEntityTypeConfiguration<UnitConversion>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<UnitConversion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Conversion", "uom", t =>
        {
            t.HasCheckConstraint("CK_Conv_NotSelf", "FromUnitId <> ToUnitId");
            t.HasCheckConstraint("CK_Conv_Note", "Kind <> 1 OR Note IS NOT NULL");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Factor).HasPrecision(38, 18);
        builder.Property(x => x.Offset).HasPrecision(38, 18);
        builder.Property(x => x.Note).HasMaxLength(400);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.Offset).HasDefaultValue(0m, "DF_Conv_Offset");
        builder.HasIndex(x => new { x.FromUnitId, x.ToUnitId })
               .IsUnique().HasDatabaseName("UQ_Conversion");

        // ⛔ Q-222: були в 02a-db-schema.md (FK_Conv_From/_To), ніколи не
        // потрапили в цю конфігурацію. Разом із CK_Conv_SameDimension (нижче
        // за течією в самому запиті — тут лише FK) це те, що не давало
        // конверсії посилатись на видалену чи чужу одиницю.
        builder.HasOne<Unit>()
               .WithMany()
               .HasForeignKey(x => x.FromUnitId)
               .HasConstraintName("FK_Conv_From");

        builder.HasOne<Unit>()
               .WithMany()
               .HasForeignKey(x => x.ToUnitId)
               .HasConstraintName("FK_Conv_To");
    }
}
