using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="Project"/>.</summary>
public sealed class ProjectConfiguration : IEntityTypeConfiguration<Project>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Project> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Project", "doc", t =>
        {
            t.HasCheckConstraint("CK_Project_Period", "PeriodStart <= PeriodEnd");
            t.HasCheckConstraint(
                "CK_Project_Pinned",
                "CurrentPeriodMode <> 1 OR " +
                "(CurrentPeriodId IS NOT NULL AND CurrentPeriodPinnedReason IS NOT NULL)");

            // ⚠ Груба сітка, а не повна перевірка IANA: точне правило живе в
            // `SiteTimeZone`, база — остання лінія. Ловить рівно те, що в цю
            // колонку справді потрапляло: Windows-ідентифікатори
            // (`Central Asia Standard Time`) і зсуви (`+05:00`, `UTC+13`) —
            // усі вони або з пробілом, або зі знаком. Жоден ідентифікатор
            // IANA не має ні пробілу, ні `+`, ні `:` (виміряно на 139 поясах
            // CLDR цієї машини).
            //
            // ⛔ Сітка потрібна тому, що в таблицю пишуть не лише через домен:
            // сідінг, фікстури і руки DBA — теж.
            t.HasCheckConstraint(
                "CK_Project_TzIana",
                "LEN(TimeZoneId) > 0 AND TimeZoneId NOT LIKE N'%[ +:]%'");

            // ✎ project-window (M1): власне зміщення вікна — NULL («як у системі») або 0…3660 (Project.MaxWindowOffsetDays).
            t.HasCheckConstraint(
                "CK_Project_WindowOffset", "WindowOffsetDays IS NULL OR WindowOffsetDays BETWEEN 0 AND 3660");

            // ✎ project-window (M2): рівень правил потоків PI — 0 (старі правила) або 1 (нові).
            t.HasCheckConstraint("CK_Project_StreamEnforcement", "StreamEnforcement IN (0, 1)");

            // ✎ project-window (M3): випередження переходу року — NULL («як у системі») або 1…366.
            t.HasCheckConstraint(
                "CK_Project_RolloverLeadDays", "RolloverLeadDays IS NULL OR RolloverLeadDays BETWEEN 1 AND 366");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Project_Code");
        builder.LocalizedText(x => x.NameL10n);

        builder.Property(x => x.PeriodKind).HasConversion<byte>();
        builder.Property(x => x.CurrentPeriodMode).HasConversion<byte>();
        builder.Property(x => x.Status).HasConversion<byte>();

        // Пояс майданчика — не косметика: межі періодів рахуються в ньому,
        // і після відкриття першого періоду він не змінюється (ECR-PRD-0409).
        // Значення — ідентифікатор IANA (`Asia/Atyrau`), а не зсув: зсув
        // міняється переходом на літній час, а збережене число — ні.
        builder.Property(x => x.TimeZoneId).HasMaxLength(64).IsRequired();

        builder.Property(x => x.TagsJson).HasMaxLength(500);
        builder.Property(x => x.ExternalSettingsJson).HasColumnType("nvarchar(max)");
        builder.Property(x => x.CurrentPeriodPinnedReason).HasMaxLength(400);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        // ✎ project-window (M1): власне зміщення вікна, NULL — «як у системі» (Projects.WindowOffsetDays). DEFAULT-у немає:
        // вставка повз EF без значення успадковує системне типове, а не застигле число.
        builder.Property(x => x.WindowOffsetDays);

        // ✎ project-window (M1): власник проєкту; FK без каскаду (видалення користувача не чіпає проєкт).
        builder.HasOne<Domain.Entities.Security.User>()
               .WithMany()
               .HasForeignKey(x => x.OwnerUserId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_Project_Owner");

        // ⛔ `DF_Project_Tz` ПРИБРАНИЙ (директива ПК-1 №06 §3, `H-13`). Він
        // підставляв `N'Central Asia Standard Time'` — Windows-ідентифікатор,
        // тобто рівно те, що директива забороняє, і робив це МОВЧКИ: рядок,
        // вставлений повз домен, отримував вічний пояс зі схеми 2016 року.
        // Пояс обов'язковий і видимий, тож вставка без нього має падати гучно,
        // а не отримувати чужий пояс (тоді — +06:00 Windows-ідентифікатора).

        // ⚠ `ValueGeneratedNever`: значення ЗАВЖДИ надсилається з коду, а
        // DEFAULT лишається лише для вставок повз EF. Без цього EF (20601) не
        // надсилав би CLR-замовчування (0) і підставляв би DEFAULT схеми;
        // тут вони збігаються (0), тож втрати не було — але правило одне для
        // всіх переліків із DEFAULT, щоб наступна зміна DEFAULT не відкрила її.
        builder.Property(x => x.CurrentPeriodMode).HasDefaultValueSql("0", "DF_Project_CPMode").ValueGeneratedNever();
        builder.Property(x => x.IsArchiving).HasDefaultValue(false, "DF_Project_Arch");

        // ✎ P-1129-ACCESS: режим доступу до документів; 0 = Legacy (міграція поведінку не змінює). Той самий прийом, що й
        // CurrentPeriodMode: DEFAULT схеми з іменем, значення CLR завжди надсилається.
        builder.Property(x => x.DocumentAccessMode).HasDefaultValueSql("0", "DF_Project_DocAccessMode").ValueGeneratedNever();

        // ✎ project-window (M2, §7.1): рівень правил потоків PI; 0 = старі правила (міграція поведінку не змінює). Той самий
        // прийом, що й DocumentAccessMode: DEFAULT схеми з іменем, значення CLR завжди надсилається.
        builder.Property(x => x.StreamEnforcement).HasDefaultValueSql("0", "DF_Project_StreamEnforcement").ValueGeneratedNever();
        // ✎ project-window (M3, §8.1): попередник (перехід року). FK без каскаду; у попередника — щонайбільше один наступник.
        builder.HasOne<Project>()
               .WithMany()
               .HasForeignKey(x => x.PredecessorProjectId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_Project_Predecessor");
        builder.HasIndex(x => x.PredecessorProjectId)
               .IsUnique()
               .HasFilter("[PredecessorProjectId] IS NOT NULL")
               .HasDatabaseName("UQ_Project_Predecessor");

        // ✎ project-window (M3): власні налаштування переходу року; NULL — «як у системі».
        builder.Property(x => x.RolloverEnabled);
        builder.Property(x => x.RolloverLeadDays);

        // ✎ no-hardcode-templates (квіз 14.12 п. 3): «не є джерелом даних» — замість коду проєкту в читачах джерел.
        builder.Property(x => x.ExcludeFromSources).HasDefaultValue(false, "DF_Project_ExcludeFromSources");
        builder.Navigation(x => x.Periods).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(x => x.Templates).UsePropertyAccessMode(PropertyAccessMode.Field);

        // ⛔ Q-222: були в 02a-db-schema.md (FK_Project_TV/_Policy/
        // _CurrentPeriod), ніколи не потрапили в цю конфігурацію.
        builder.HasOne<Domain.Entities.Configuration.TemplateVersion>()
               .WithMany()
               .HasForeignKey(x => x.TemplateVersionId)
               .HasConstraintName("FK_Project_TV");

        builder.HasOne<PeriodPolicy>()
               .WithMany()
               .HasForeignKey(x => x.PeriodPolicyId)
               .HasConstraintName("FK_Project_Policy");

        // Той самий двосторонній зв'язок, що в doc.Period.FK_Period_Project —
        // Project.CurrentPeriodId вказує НАЗАД на doc.Period, схема свідомо
        // додає цей FK окремим ALTER TABLE (02a-db-schema.md:1095-1096) саме
        // через цю циклічність.
        builder.HasOne<Period>()
               .WithMany()
               .HasForeignKey(x => x.CurrentPeriodId)
               .HasConstraintName("FK_Project_CurrentPeriod");
    }
}

/// <summary>Конфігурація <see cref="PeriodPolicy"/>.</summary>
public sealed class PeriodPolicyConfiguration : IEntityTypeConfiguration<PeriodPolicy>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PeriodPolicy> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("PeriodPolicy", "doc", t => t.HasCheckConstraint(
            "CK_PP_Order", "GraceOffsetDays <= HardCloseOffsetDays"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.OpenOffsetDays).HasDefaultValue(0, "DF_PP_Open");
        builder.Property(x => x.GraceOffsetDays).HasDefaultValue(15, "DF_PP_Grace");
        builder.Property(x => x.HardCloseOffsetDays).HasDefaultValue(45, "DF_PP_Hard");
        builder.Property(x => x.YearGraceOffsetDays).HasDefaultValue(45, "DF_PP_Year");
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_PeriodPolicy");
    }
}

/// <summary>Конфігурація <see cref="Period"/>.</summary>
public sealed class PeriodConfiguration : IEntityTypeConfiguration<Period>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Period> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Period", "doc", t =>
        {
            t.HasCheckConstraint("CK_Period_Range", "PeriodStart <= PeriodEnd");
            t.HasCheckConstraint("CK_Period_Seq", "Sequence BETWEEN 1 AND 12");
        });
        builder.HasKey(x => x.Id);

        builder.Property(x => x.PeriodKeyValue).HasColumnName("PeriodKey");
        builder.Property(x => x.State).HasConversion<byte>();
        builder.Property(x => x.ReopenReason).HasMaxLength(400);

        // Період унікальний у проєкті за ключем: два «січня 2026» в одному
        // проєкті означали б два різні набори даних під одним ім'ям.
        builder.HasIndex(x => new { x.ProjectId, x.PeriodKeyValue })
               .IsUnique().HasDatabaseName("UQ_Period");

        // .WithMany(p => p.Periods) обов'язково: без явної навігації
        // Project.Periods стає другим зв'язком і тягне тіньову колонку
        // ProjectId1 разом з індексом на неї.
        builder.HasOne<Project>()
               .WithMany(p => p.Periods)
               .HasForeignKey(x => x.ProjectId)
               .HasConstraintName("FK_Period_Project");

    }
}

/// <summary>Конфігурація <see cref="Document"/>.</summary>
public sealed class DocumentConfiguration : IEntityTypeConfiguration<Document>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Document> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Document", "doc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.BusinessKey).HasMaxLength(200).IsRequired();
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.Property(x => x.NameL10n)
               .HasConversion(
                   v => v == null ? null : v.ToJson(),
                   v => v == null ? null : Domain.ValueObjects.LocalizedText.FromJson(v))
               .HasColumnType("nvarchar(max)");

        builder.HasIndex(x => new { x.ProjectId, x.BusinessKey })
               .IsUnique().HasDatabaseName("UQ_Document");

        // ✎ D-450: фільтр переліку «Власник» (`ownerUserId`) і вибір власників (`ListOwnersAsync`) шукають і групують
        // документи за `CreatedByUserId`; без індексу — скан усієї doc.Document. `ProjectId` в INCLUDE: обидва запити
        // одразу звіряють проєкт із межею видимості, і без нього кожен знайдений рядок добирався б key lookup-ом.
        // Будується міграцією `D450DocumentOwnerIndex` сирим SQL (ONLINE лише на редакціях 3/5/8, як R11L4).
        builder.HasIndex(x => x.CreatedByUserId)
               .IncludeProperties(x => x.ProjectId)
               .HasDatabaseName("IX_Document_CreatedByUserId");

        builder.HasOne<Project>()
               .WithMany()
               .HasForeignKey(x => x.ProjectId)
               .HasConstraintName("FK_Document_Project");

        // ✎ B74 PT01: шаблон документа; NULL - основний шаблон проєкту (NOT NULL і FK на doc.ProjectTemplate - P6).
        builder.HasOne<Domain.Entities.Configuration.Template>()
               .WithMany()
               .HasForeignKey(x => x.TemplateId)
               .HasConstraintName("FK_Document_Template");
        // With the project: the documents of a template in one project are asked for beside those of all others (SourceDocumentCompositionReader).
        builder.HasIndex(x => new { x.TemplateId, x.ProjectId }).HasDatabaseName("IX_Document_Template");

        builder.Navigation(x => x.Sheets).UsePropertyAccessMode(PropertyAccessMode.Field);

        // ⚠ Скалярного Status тут немає навмисно (D-93): єдине джерело істини
        // про робочий стан — wf.ApprovalState за (DocumentId, SheetDefId,
        // PeriodKey). Поле-статус рано чи пізно показало б Approved на
        // документі з половиною аркушів у Draft.
    }
}

/// <summary>Конфігурація <see cref="DocumentSheet"/>.</summary>
public sealed class DocumentSheetConfiguration : IEntityTypeConfiguration<DocumentSheet>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DocumentSheet> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // RS: оригінал — номер 1 без CopyOfId, копія — номер ≥ 2 з CopyOfId.
        builder.ToTable("DocumentSheet", "doc", t => t.HasCheckConstraint(
            "CK_DocSheet_Copy",
            "(CopyOfId IS NULL AND CopyOrdinal = 1) OR (CopyOfId IS NOT NULL AND CopyOrdinal >= 2)"));

        // Ключ — сурогатний Id, а пара «документ × аркуш» тримається окремим
        // UNIQUE. Складений PK виглядав би природніше, але схема — єдине
        // джерело істини про форму ключа (08-workflow §7).
        builder.HasKey(x => x.Id);

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsIncluded).HasDefaultValue(true, "DF_DocSheet_Inc");
        builder.Property(x => x.CopyOrdinal).HasDefaultValue((short)1, "DF_DocSheet_CopyOrd");
        builder.LocalizedText(x => x.NameOverrideL10n!).IsRequired(false);
        builder.Property(x => x.RowVersion).IsRowVersion();

        // RS: «документ × аркуш» унікальна лише серед ОРИГІНАЛІВ; копії тримає пара (оригінал, номер).
        builder.HasIndex(x => new { x.DocumentId, x.SheetDefId })
               .IsUnique().HasFilter("[CopyOfId] IS NULL").HasDatabaseName("UQ_DocumentSheet");
        builder.HasIndex(x => new { x.CopyOfId, x.CopyOrdinal })
               .IsUnique().HasFilter("[CopyOfId] IS NOT NULL").HasDatabaseName("UQ_DocumentSheet_Copy");

        // F304: the only way from a document to ALL its sheets. The two above hold either the originals or the copies, so a question that wants both
        // read the sheets of all documents. The own name of a sheet is in it for the archive readiness: without it each cell looked its sheet up in the table.
        builder.HasIndex(x => x.DocumentId)
               .IncludeProperties(x => new { x.SheetDefId, x.IsIncluded, x.CopyOfId, x.CopyOrdinal, x.NameOverrideL10n })
               .HasDatabaseName("IX_DocumentSheet_Document");

        builder.HasOne<DocumentSheet>()
               .WithMany()
               .HasForeignKey(x => x.CopyOfId)
               .HasConstraintName("FK_DocSheet_CopyOf");

        builder.HasOne<Document>()
               .WithMany(d => d.Sheets)
               .HasForeignKey(x => x.DocumentId)
               .HasConstraintName("FK_DocSheet_Doc");

        // ⛔ Q-222: був у 02a-db-schema.md (FK_DocSheet_Sheet), ніколи не
        // потрапив у цю конфігурацію.
        builder.HasOne<Domain.Entities.Configuration.SheetDef>()
               .WithMany()
               .HasForeignKey(x => x.SheetDefId)
               .HasConstraintName("FK_DocSheet_Sheet");
    }
}

/// <summary>Конфігурація <see cref="TableInstance"/>.</summary>
/// <remarks>
/// Ключ починається з партиційного стовпця — інакше індекс не вирівняний.
/// </remarks>
public sealed class TableInstanceConfiguration : IEntityTypeConfiguration<TableInstance>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TableInstance> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TableInstance", "doc");
        builder.HasKey(x => new { x.PeriodKeyValue, x.Id });
        builder.Property(x => x.PeriodKeyValue).HasColumnName("PeriodKey");

        // Id приходить із SEQUENCE, а не з IDENTITY: значення потрібне ДО
        // вставки, щоб вантажити рядки і комірки одним проходом SqlBulkCopy.
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.RowVersion).IsRowVersion();

        // RS: + SheetCopyId. ⛔ HasFilter(null): типовий фільтр EF для унікального індексу з NULL-колонкою
        // (`WHERE SheetCopyId IS NOT NULL`) зняв би унікальність саме з ОРИГІНАЛІВ. Без фільтра SQL Server
        // вважає NULL рівними — рівно один оригінал на (період, документ, таблицю). Індекс лежить на
        // ps_ByPeriodKey (міграція RS1_SheetCopies будує його сирим SQL, 07-partition-tables.sql вирівнює).
        builder.HasIndex(x => new { x.PeriodKeyValue, x.DocumentId, x.TableDefId, x.SheetCopyId })
               .IsUnique().HasFilter(null).HasDatabaseName("UQ_TableInstance");

        // Під FK_TableInstance_SheetCopy: видалення рядка doc.DocumentSheet перевіряє посилання seek-ом, а не
        // скануванням усіх партицій. Фільтрований — оригінали (NULL) його не роздувають.
        builder.HasIndex(x => x.SheetCopyId)
               .HasFilter("[SheetCopyId] IS NOT NULL").HasDatabaseName("IX_TableInstance_SheetCopy");

        builder.HasOne<DocumentSheet>()
               .WithMany()
               .HasForeignKey(x => x.SheetCopyId)
               .HasConstraintName("FK_TableInstance_SheetCopy");

        // ⛔ Q-222: були в 02a-db-schema.md (FK_TableInstance_Doc/_Table),
        // ніколи не потрапили в цю конфігурацію. Прості (не складені) FK:
        // doc.Document і cfg.TableDef не партиційовані, тож партиційний
        // стовпець тут не потрібен — на відміну від FK_TableRow_Instance/
        // FK_CellValue_Row нижче за течією, де обидві сторони партиційовані.
        builder.HasOne<Document>()
               .WithMany()
               .HasForeignKey(x => x.DocumentId)
               .HasConstraintName("FK_TableInstance_Doc");

        builder.HasOne<Domain.Entities.Configuration.TableDef>()
               .WithMany()
               .HasForeignKey(x => x.TableDefId)
               .HasConstraintName("FK_TableInstance_Table");
    }
}

/// <summary>Конфігурація <see cref="TableRow"/>.</summary>
public sealed class TableRowConfiguration : IEntityTypeConfiguration<TableRow>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TableRow> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TableRow", "doc");
        builder.HasKey(x => new { x.PeriodKeyValue, x.Id });
        builder.Property(x => x.PeriodKeyValue).HasColumnName("PeriodKey");
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.RowKeyValue).HasColumnName("RowKey").HasMaxLength(100).IsRequired();

        // ⚠ RowVersion — саме те, на чому тримається оптимістичне блокування.
        // Він піднімається від UPDATE рядка, тому «дотик» при зміні комірок
        // обов'язковий (B04 §2.4).
        builder.Property(x => x.RowVersion).IsRowVersion();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsDeleted).HasDefaultValue(false, "DF_TableRow_Del");
        builder.Property(x => x.IsOrphaned).HasDefaultValue(false, "DF_TableRow_Orph");

        builder.HasIndex(x => new { x.PeriodKeyValue, x.TableInstanceId, x.RowKeyValue })
               .IsUnique().HasDatabaseName("UQ_TableRow_Key");

        // ⚠ B-18: живі рядки екземпляра — предикат `PeriodKey + TableInstanceId
        // + IsDeleted = 0` у RowStore (ключі, версії, сироти) і в TableFillStore.
        // UQ_TableRow_Key має той самий префікс, але не має IsDeleted, тож
        // кожен рядок платив key lookup: на 700-рядковому екземплярі стенда
        // 1548 читань на запит (1816 викликів у кеші планів). Тут — 6.
        // Вирівняний по ps_ByPeriodKey (міграція B18HotPathIndexes).
        builder.HasIndex(x => new { x.PeriodKeyValue, x.TableInstanceId })
               .HasDatabaseName("IX_TableRow_Live")
               .IncludeProperties(x => x.RowKeyValue)
               .HasFilter("[IsDeleted] = 0");

        builder.HasOne<TableInstance>()
               .WithMany()
               .HasForeignKey(x => new { x.PeriodKeyValue, x.TableInstanceId })
               .HasConstraintName("FK_TableRow_Instance");

        // ⛔ Q-222: був у 02a-db-schema.md (FK_TableRow_RowDef), ніколи не
        // потрапив у цю конфігурацію. Нуль-able: RowDefId заповнюється лише
        // для RowMode = Fixed.
        builder.HasOne<Domain.Entities.Configuration.RowDef>()
               .WithMany()
               .HasForeignKey(x => x.RowDefId)
               .HasConstraintName("FK_TableRow_RowDef");

        builder.Ignore(x => x.PeriodKey);
        builder.Ignore(x => x.RowKey);
    }
}
