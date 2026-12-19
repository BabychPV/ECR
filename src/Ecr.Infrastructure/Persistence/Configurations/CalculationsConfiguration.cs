using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Units;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="Methodology"/>.</summary>
/// <remarks>
/// ⚠ Дев'ять сутностей <c>calc.*</c> повертаються в модель на Етапі 4 —
/// це `calc`-частина <c>Q-027</c>. До цього їх у моделі не було взагалі, і
/// міграція не створювала жодної таблиці схеми <c>calc</c>.
/// </remarks>
public sealed class MethodologyConfiguration : IEntityTypeConfiguration<Methodology>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Methodology> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Methodology", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Group).HasColumnName("Group").HasMaxLength(64);
        builder.Property(x => x.IsActive).HasDefaultValue(true);

        // D-425: NULL = фільтра активності рядків немає (усі наявні методології).
        builder.Property(x => x.RowActivityFilter).HasColumnName("RowActivityFilter").HasMaxLength(200);

        // ✎ D-565 (PERF-03): «трасувати проміжні кроки», DEFAULT 0 — наявні методології кроків не пишуть.
        // ⛔ `ValueGeneratedNever`, як у `IsPerSubstance`: інакше `false` (CLR-замовчування) EF вважав би
        // «незаданим» і на INSERT підставляв би DEFAULT схеми.
        builder.Property(x => x.TraceSteps).HasDefaultValue(false, "DF_Methodology_TraceSteps").ValueGeneratedNever();

        // ⚠ Значення за замовчуванням у БАЗІ, а не в моделі: наявні рядки
        // корпусу — це 44 методології `ECW_C**`, і всі вони DataDriven. У
        // моделі default не оголошено навмисно — інакше EF пропускав би
        // властивість при вставці саме тоді, коли вона дорівнює нулю.
        builder.Property(x => x.Kind).HasColumnName("Kind");

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Methodology");
    }
}

/// <summary>Конфігурація <see cref="MethodologyImport"/> — видимості чужих формул.</summary>
public sealed class MethodologyImportConfiguration : IEntityTypeConfiguration<MethodologyImport>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyImport> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyImport", "calc");
        builder.HasKey(x => x.Id);

        // Двічі оголошений той самий імпорт нічого не додає, але подвоїв би
        // кандидатів у резолвінгу `!Name` і зробив би однозначне посилання
        // «неоднозначним».
        builder.HasIndex(x => new { x.MethodologyVersionId, x.ImportedMethodologyId })
               .IsUnique().HasDatabaseName("UQ_MethodologyImport");

        // ⚠ Обидва боки Restrict — глобально, як усе в цій моделі
        // (`EcrDbContext.OnModelCreating`). Тут це особливо доречно для
        // FK_MI_Imported: видалення бібліотеки, на яку посилаються 265 виразів
        // корпусу, має впертися в помилку, а не тихо забрати з ними видимість
        // її формул.
        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MI_Version");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.ImportedMethodologyId)
               .HasConstraintName("FK_MI_Imported");
    }
}

/// <summary>Конфігурація <see cref="MethodologyDependency"/> — ребра графа методологій.</summary>
public sealed class MethodologyDependencyConfiguration : IEntityTypeConfiguration<MethodologyDependency>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyDependency> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyDependency", "calc", t => t.HasCheckConstraint(
            "CK_MD_NoSelfLoop", "FromMethodologyId <> ToMethodologyId"));

        builder.HasKey(x => x.Id);

        builder.HasIndex(x => new { x.FromMethodologyId, x.ToMethodologyId })
               .IsUnique().HasDatabaseName("UQ_MethodologyDependency");

        // ⚠ Обидва боки Restrict (глобально, `EcrDbContext.OnModelCreating`):
        // ребро — це знання про порядок перерахунку. Каскадне видалення тихо
        // зробило б порядок неповним, а неповний порядок дає торішнє число без
        // жодної помилки в журналі.
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.FromMethodologyId)
               .HasConstraintName("FK_MD_From");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.ToMethodologyId)
               .HasConstraintName("FK_MD_To");
    }
}

/// <summary>Конфігурація <see cref="MethodologyVersion"/>.</summary>
public sealed class MethodologyVersionConfiguration : IEntityTypeConfiguration<MethodologyVersion>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyVersion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyVersion", "calc", t =>
        {
            // ⚠ `CK_MV_FourEyes` (автор ≠ публікатор, D-40) знято міграцією
            // `D440DropFourEyes`: чотири очі скасовано (D-440), публікацію
            // розподіляють лише ролі (`Calculation.Publish`).

            // Опублікована версія без дати чинності, часу публікації або
            // причини — стан, який неможливо ні пояснити, ні відтворити.
            t.HasCheckConstraint(
                "CK_MV_Published",
                "Status <> 1 OR (PublishedAt IS NOT NULL AND EffectiveFrom IS NOT NULL "
                + "AND ChangeReason IS NOT NULL)");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Version).HasMaxLength(20).IsRequired();
        builder.Property(x => x.Level).HasColumnName("Level");
        builder.Property(x => x.NumericMode).HasDefaultValue(Domain.Enums.NumericMode.Legacy);
        builder.Property(x => x.CalendarMode).HasDefaultValue(Domain.Enums.CalendarMode.Actual);
        // ⛔ `ValueGeneratedNever`: значення ЗАВЖДИ надсилається з коду, а
        // DEFAULT лишається лише для вставок повз EF. Без цього EF (20601)
        // вважав `Off` (= 0, CLR-замовчування) «незаданим» і на INSERT
        // мовчки підставляв DEFAULT схеми (`ErrorsOnly`): версія з `Off`,
        // зокрема клон (`CloneAsDraft`), у базі ставала `ErrorsOnly`.
        // Конструктор сутності задає значення явно, тож на DEFAULT схеми код
        // не покладається.
        builder.Property(x => x.TraceLevel).HasDefaultValue(Domain.Enums.TraceLevel.ErrorsOnly).ValueGeneratedNever();
        builder.Property(x => x.EffectiveFrom).HasColumnType("date");
        builder.Property(x => x.ChangeReason).HasMaxLength(1000);
        builder.Property(x => x.ContentHash).HasColumnType("varbinary(32)");

        // MS01: рушій версії і текст скрипта. Лише додавання: наявні рядки лишаються `Formulas`.
        // ⛔ `ValueGeneratedNever`, як у `TraceLevel`: `Formulas` (= 0, CLR-замовчування) EF вважав би
        // «незаданим» і підставляв би DEFAULT схеми.
        builder.Property(x => x.Engine)
               .HasColumnType("tinyint")
               .HasDefaultValue(Domain.Enums.MethodologyEngine.Formulas)
               .ValueGeneratedNever();
        builder.Property(x => x.ScriptText).HasColumnType("nvarchar(max)");

        // ⛔ Токен паралельності (F13): звірка `expectedHash` в обробнику — «прочитав, потім записав», тож два редактори з
        // одним прочитаним хешем обидва її проходили, і другий мовчки затирав перший. З токеном UPDATE іде з
        // `WHERE ScriptHash = <прочитаний>` (для ще порожнього — `IS NULL`): другий отримує 409 з одиниці роботи.
        builder.Property(x => x.ScriptHash).HasColumnType("varbinary(32)").IsConcurrencyToken();
        builder.Property(x => x.UnrecognizedCondition).HasMaxLength(MethodologyRule.MaxConditionTextLength);

        // ⛔ Токен паралельності (F13a): гонка «Save проти Publish». Публікація пише `Status`, але не `ScriptHash`, тож
        // `UPDATE ... WHERE ScriptHash = <прочитаний>` збереження, що чекало на її блокування, проходило й після коміту
        // публікації: текст опублікованої версії розходився з матеріалізованим. З `Status` у `WHERE` збереження чернетки,
        // яку встигли опублікувати, отримує 409 з одиниці роботи, а публікація, що компілювала застарілий текст, — теж.
        builder.Property(x => x.Status).IsConcurrencyToken();
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)").IsRequired();
        builder.Property(x => x.PublishedAt).HasColumnType("datetime2(3)");

        builder.HasIndex(x => new { x.MethodologyId, x.Version })
               .IsUnique().HasDatabaseName("UQ_MethodologyVersion");

        // ⛔ Аудит L7-08 (ФВ-13.3): дві ОПУБЛІКОВАНІ версії однієї методології від однієї дати
        // роблять `VersionOn` неоднозначним. Перевірка «дата зайнята» живе лише в пам'яті агрегата
        // (`Methodology.PublishVersion`), тож дві паралельні публікації двох чернеток на одну
        // дату обидві її проходили. Фільтр `Status = 1` лишає Deprecated і чернетки (дати ще
        // немає) поза обмеженням. Порушення мапиться на `ECR-CALC-0409` (409).
        builder.HasIndex(x => new { x.MethodologyId, x.EffectiveFrom })
               .IsUnique().HasDatabaseName("UQ_MV_Effective")
               .HasFilter("[Status] = 1");

        // .WithMany(m => m.Versions) обов'язково: інакше Methodology.Versions
        // стає другим зв'язком і тягне тіньову колонку MethodologyId1.
        builder.HasOne<Methodology>().WithMany(m => m.Versions)
               .HasForeignKey(x => x.MethodologyId)
               .HasConstraintName("FK_MV_Methodology");
    }
}

/// <summary>Конфігурація <see cref="MethodologyFormula"/>.</summary>
public sealed class MethodologyFormulaConfiguration : IEntityTypeConfiguration<MethodologyFormula>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyFormula> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ⛔ Одиниця результату несумісна з текстовим результатом, і тримати це
        // лише в домені мало: рядки методологій кладе ще й імпортер корпусу,
        // який ходить у базу масовою вставкою повз сутності.
        builder.ToTable("MethodologyFormula", "calc", t => t.HasCheckConstraint(
            "CK_MF_TextHasNoUnit", "ResultType = 0 OR OutputUnitId IS NULL"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        // ✎ AN-5: 2000 → 4000. Реальні формули Thermaloxidizer (`HSE_TO_AGR_*_MolecularWeight`) мають
        // 2409 символів, і імпорт методологій впирався в `formulaTooLong`.
        builder.Property(x => x.Expression).HasMaxLength(MethodologyFormula.MaxExpressionLength).IsRequired();

        // ⚠ Без межі довжини і без `IsRequired`: це `FInfo_Arguments` чинної
        // системи як є, а там трапляються списки на десятки імен (38 токенів
        // лише в двох формулах `Flert`). Обрізати список при імпорті означало
        // б оголосити частину аргументів невизначеними — тобто створити рівно ту
        // помилку, яку ця колонка й має ловити.
        builder.Property(x => x.ArgumentsCsv);
        builder.Property(x => x.EvaluationOrder).HasDefaultValue(0);
        builder.Property(x => x.ResultType).HasColumnName("ResultType");

        // HSE301 F6 (D-175, D-176): DEFAULT = поведінка до колонок — наявні
        // формули рахуються на кожну речовину й проміжних не показують.
        // `ValueGeneratedNever`: значення завжди надсилається з коду, DEFAULT
        // лишається для наявних рядків і вставок повз EF.
        builder.Property(x => x.Scope)
               .HasDefaultValue(Domain.Enums.MethodologyFormulaScope.Substance, "DF_MF_Scope")
               .ValueGeneratedNever();
        builder.Property(x => x.IsVisible).HasDefaultValue(false, "DF_MF_Visible").ValueGeneratedNever();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyFormula");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MF_Version");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.OutputUnitId)
               .HasConstraintName("FK_MF_Unit");
    }
}

/// <summary>
/// Конфігурація <see cref="MethodologyTestCaseEntity"/> — тестів методології.
/// </summary>
/// <remarks>
/// ⚠ Таблиця додана після `P-08`: ФВ-13.7 прямо на неї посилалася, а в схемі
/// її не було. Форма дослівно повторює ту, що описана в проблемі, — щоб
/// рішення людини не довелося переписувати.
/// </remarks>
public sealed class MethodologyTestCaseConfiguration : IEntityTypeConfiguration<MethodologyTestCaseEntity>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyTestCaseEntity> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TestCase", "calc", t => t.HasCheckConstraint(
            "CK_TC_Tolerance", "Tolerance >= 0"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.InputJson).IsRequired();
        builder.Property(x => x.ExpectedJson).IsRequired();
        builder.Property(x => x.Tolerance).HasColumnType("decimal(34,16)").HasDefaultValue(0m);

        // ⚠ Унікальність у межах ВЕРСІЇ, а не методології: тест належить
        // конкретній версії, і клон версії має право змінити очікуване число.
        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique()
               .HasDatabaseName("UQ_TestCase");

        // ⛔ `Restrict`: **золотий набір переживає версію, якою його
        // перевіряли** (`H-2`). Тут стояв `Cascade` з поясненням «тест без
        // версії не означає нічого» — і після директиви №05 це перестало бути
        // правдою. Набір більше не «тести, які написав автор чернетки»: це
        // **вивантаження з чинної системи** — реальний рядок і число, яке дав
        // чинний CLR (`B19` §3). Такий кейс не належить версії, він інваріант,
        // який кожна наступна версія має відтворити.
        //
        // ⚠ Поведінка від цього рядка **не змінюється**, і це найважливіше в
        // ньому. `EcrDbContext.OnModelCreating` після всіх конфігурацій
        // проходить усі зовнішні ключі й ставить `Restrict` кожному — тож
        // `Cascade` тут не діяв ніколи. Тобто рядок був не помилкою поведінки,
        // а **неправдою в джерелі**: той, хто його читав, вважав, що тести
        // зникають разом із версією. Сторож `DeleteBehaviorTests` більше не
        // дає оголосити тут поведінку, якої не буде.
        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_TC_Version")
               .OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Конфігурація <see cref="MethodologyConstant"/> — контекстних коефіцієнтів.</summary>
public sealed class MethodologyConstantConfiguration : IEntityTypeConfiguration<MethodologyConstant>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyConstant> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyConstant", "calc", t =>
        {
            // ⛔ Строге `<`: межа ВИКЛЮЧНА (`[ValidFrom, ValidTo)`, крок I.10).
            // Рівність меж дала б константу, чинну нуль днів, — і резолвер
            // мовчки взяв би сусідню.
            t.HasCheckConstraint(
                "CK_MC_Period", "ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom < ValidTo");

            // ⛔ Перелік станів навмисно НЕПОВНИЙ: `Kind = 0` із `Value IS NULL`
            // дозволений. Це рядок, який імпорт не зміг розібрати
            // (`n_ECW_C11_13_ = '-'`, `k22_HSE30X_Int_FG_ = ''`), і він має
            // дожити до публікації, щоб людина ухвалила рішення. Заборонити
            // його тут означало б або впустити тихий нуль, або обірвати імпорт
            // 6507 констант на трьох дефектних рядках.
            //
            // ⚠ Текст і мітка одиниці не мають: вимір — властивість числа.
            t.HasCheckConstraint(
                "CK_MC_Kind",
                "(Kind = 0 AND UnitId IS NOT NULL AND (Value IS NOT NULL OR TextValue IS NOT NULL)) "
                + "OR (Kind <> 0 AND Value IS NULL AND UnitId IS NULL AND TextValue IS NOT NULL)");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Category).HasMaxLength(64);
        builder.Property(x => x.Kind).HasColumnName("Kind");
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");

        // 400 — та сама межа, що в `calc.CalculationInput.ValueString`: у
        // корпусі найдовше нечислове значення — `'LPG - СУГ'`.
        builder.Property(x => x.TextValue).HasMaxLength(400);
        builder.Property(x => x.ValidFrom).HasColumnType("date");
        builder.Property(x => x.ValidTo).HasColumnType("date");
        builder.Property(x => x.SubstanceEntryId).HasConversion<int?>();
        builder.Property(x => x.Source).HasColumnName("Source").HasMaxLength(400);

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MC_Version");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_MC_Unit");
        builder.HasOne<RegistryEntry>().WithMany().HasForeignKey(x => x.SubstanceEntryId)
               .HasConstraintName("FK_MC_Substance");

        // ⛔ Q-222: був у 02a-db-schema.md (UQ_MethodologyConstant), ніколи не
        // потрапив у цю конфігурацію — без нього той самий код константи міг
        // повторитися в тій самій версії методології двічі. Схема нормалізує
        // Category/ValidFrom через ISNULL(...) прямо в UNIQUE — SQL Server не
        // дозволяє вирази в UNIQUE CONSTRAINT напряму, тому тут — обчислювані
        // тіньові стовпці (не властивість домену: нормалізація існує лише для
        // унікальності, ValidFrom/Category лишаються nullable в моделі).
        // ⚠ CONVERT(date, '19000101', 112) — не CAST('1900-01-01' AS date).
        // Перевірено реальним прогоном застосування міграції: SQL Server
        // вважає НАВІТЬ голий CAST рядкового літерала на date недетермінованим
        // ("cannot be persisted because the column is non-deterministic") —
        // формат рядка теоретично залежить від сесійних DATEFORMAT/мови,
        // навіть коли сам рядок ('1900-01-01') однозначний для людини. Стиль
        // 112 (ISO, yyyyMMdd) — один із задокументовано детермінованих і
        // мовонезалежних стилів CONVERT, підтверджено реальним застосуванням.
        // ⚠ IsRequired() обов'язковий: без нього EF вважає CategoryNorm
        // потенційно NULL і сам додає WHERE [CategoryNorm] IS NOT NULL до
        // унікального індексу — а SQL Server забороняє фільтр за
        // ОБЧИСЛЮВАНИМ стовпцем узагалі ("Rewrite the filter expression so
        // that it does not include this column"), перевірено реальним
        // застосуванням міграції. Само значення й справді ніколи не NULL:
        // ISNULL(...) завжди повертає або Category, або порожній рядок.
        builder.Property<string>("CategoryNorm")
               .HasComputedColumnSql("ISNULL([Category], N'')", stored: true)
               .IsRequired();
        builder.Property<DateOnly>("ValidFromNorm")
               .HasComputedColumnSql("ISNULL([ValidFrom], CONVERT(date, '19000101', 112))", stored: true);
        builder.HasIndex("MethodologyVersionId", "Code", "CategoryNorm", "ValidFromNorm")
               .IsUnique()
               .HasDatabaseName("UQ_MethodologyConstant");
    }
}

/// <summary>Конфігурація <see cref="MethodologyCategory"/> — переліку категорій констант версії.</summary>
public sealed class MethodologyCategoryConfiguration : IEntityTypeConfiguration<MethodologyCategory>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyCategory> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyCategory", "calc");
        builder.HasKey(x => x.Id);

        // ⚠ Та сама межа, що в `calc.MethodologyConstant.Category`: категорія з переліку мусить вміщатися туди.
        builder.Property(x => x.Code).HasMaxLength(MethodologyCategory.MaxCodeLength).IsRequired();
        builder.Property(x => x.Description).HasMaxLength(MethodologyCategory.MaxDescriptionLength);

        // ⛔ Унікальність у межах версії за зіставленням бази (без регістру): `Diesel_2754` і `diesel_2754`
        // в одній версії — пастка (резолвер порівнює з регістром), і перелік її не допускає.
        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyCategory");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MCat_Version");
    }
}

/// <summary>Конфігурація <see cref="MethodologySubstance"/>.</summary>
public sealed class MethodologySubstanceConfiguration : IEntityTypeConfiguration<MethodologySubstance>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologySubstance> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologySubstance", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.SubstanceEntryId).HasConversion<int>();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.SubstanceEntryId })
               .IsUnique().HasDatabaseName("UQ_MethodologySubstance");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MS_Version");
        builder.HasOne<RegistryEntry>().WithMany().HasForeignKey(x => x.SubstanceEntryId)
               .HasConstraintName("FK_MS_Substance");
    }
}

/// <summary>Конфігурація <see cref="MethodologyOutput"/>.</summary>
public sealed class MethodologyOutputConfiguration : IEntityTypeConfiguration<MethodologyOutput>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyOutput> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyOutput", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();

        // HSE301 F6 (D-176): DEFAULT 1 — наявні виходи пишуться на кожну речовину.
        // ⛔ `ValueGeneratedNever`, як у `TraceLevel`: інакше `false` (CLR-замовчування)
        // EF вважав би «незаданим» і на INSERT підставляв би DEFAULT схеми, тобто
        // Row-вихід мовчки ставав би знову по-речовинним.
        builder.Property(x => x.IsPerSubstance).HasDefaultValue(true, "DF_MO_PerSub").ValueGeneratedNever();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyOutput");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MO_Version");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_MO_Unit");
    }
}

/// <summary>Конфігурація <see cref="MethodologyReadTable"/> — таблиці, які читає скрипт версії (MS01).</summary>
public sealed class MethodologyReadTableConfiguration : IEntityTypeConfiguration<MethodologyReadTable>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyReadTable> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyReadTable", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.TableCode).HasMaxLength(128).IsRequired();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.TableCode })
               .IsUnique().HasDatabaseName("UQ_MethodologyReadTable");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MRT_Version");
    }
}

/// <summary>Конфігурація <see cref="MethodologyReadField"/> — поля власної таблиці, які читає скрипт версії (D-568).</summary>
public sealed class MethodologyReadFieldConfiguration : IEntityTypeConfiguration<MethodologyReadField>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyReadField> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyReadField", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.FieldCode).HasMaxLength(MethodologyReadField.MaxFieldCodeLength).IsRequired();
        builder.Property(x => x.IsConditional);
        builder.Property(x => x.Guard);

        builder.HasIndex(x => new { x.MethodologyVersionId, x.FieldCode })
               .IsUnique().HasDatabaseName("UQ_MethodologyReadField");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MRF_Version");
    }
}

/// <summary>Конфігурація <see cref="MethodologyRule"/> — прив'язки правилами (ФВ-13.3).</summary>
public sealed class MethodologyRuleConfiguration : IEntityTypeConfiguration<MethodologyRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyRule", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.MatchJson).IsRequired();
        builder.Property(x => x.Priority).HasDefaultValue(100);
        builder.Property(x => x.IsActive).HasDefaultValue(true);

        // ✎ integ-ms-script-rules: правила, виведені з умови `where` скрипта (MethodologyRule.Derived).
        builder.Property(x => x.IsDerived).HasDefaultValue(false);
        builder.Property(x => x.ConditionText).HasMaxLength(MethodologyRule.MaxConditionTextLength);
        builder.Ignore(x => x.DisplayCode);

        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyRule");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MR_Version");
    }
}

/// <summary>
/// Конфігурація <see cref="MethodologyCategoryRule"/> — правила категорії константи версії
/// (L-2, B13 схема <c>calc.CategoryRule</c>).
/// </summary>
public sealed class MethodologyCategoryRuleConfiguration : IEntityTypeConfiguration<MethodologyCategoryRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyCategoryRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CategoryRule", "calc");
        builder.HasKey(x => x.Id);
        // AN-80: межа та сама, що в `ExpressionLengthGuard` і `MethodologyCategoryRule.Normalize` (4000).
        builder.Property(x => x.Expression).IsRequired().HasMaxLength(MethodologyFormula.MaxExpressionLength);
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.UpdatedAt).HasColumnType("datetime2(3)");

        // ⛔ Одне правило на версію (B13): ТЗ не знає правил по кроках чи групах констант.
        builder.HasIndex(x => x.MethodologyVersionId)
               .IsUnique().HasDatabaseName("UQ_CategoryRule_Version");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_CR_Version");
    }
}

/// <summary>
/// Конфігурація <see cref="MethodologyRequiredInput"/> — обов'язкових вхідних
/// колонок (директива «обов'язкові вхідні колонки методології», gate перед
/// збереженням).
/// </summary>
public sealed class MethodologyRequiredInputConfiguration
    : IEntityTypeConfiguration<MethodologyRequiredInput>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyRequiredInput> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyRequiredInput", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Severity)
               .HasColumnName("Severity")
               .HasDefaultValue(Domain.Enums.RequiredInputSeverity.Block);

        // ⚠ Той самий спосіб мапити НУЛЬОВНИЙ LocalizedText, що й
        // `Document.NameL10n` (`DocumentConfiguration`): типова конвенція
        // `LocalizedTextMapping.LocalizedText(...)` розрахована на ОБОВ'ЯЗКОВЕ
        // поле й додає `IsRequired()`, а тут null — легальний стан («типового
        // шаблону достатньо», ASK директиви).
        builder.Property(x => x.HintL10n)
               .HasConversion(
                   v => v == null ? null : v.ToJson(),
                   v => v == null ? null : Domain.ValueObjects.LocalizedText.FromJson(v))
               .HasColumnType("nvarchar(max)");

        // ⛔ Унікальність — не general-purpose "колонка обов'язкова" (та вісь —
        // `ColumnDef.IsRequired`), а «ця колонка — вхід САМЕ ЦІЄЇ версії», і
        // повторити пару двічі означало б два суперечливі записи про той самий
        // факт (наприклад, Block і Warn на ту саму колонку одночасно).
        builder.HasIndex(x => new { x.MethodologyVersionId, x.ColumnDefId })
               .IsUnique().HasDatabaseName("UQ_MethodologyRequiredInput");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MRI_Version");
        builder.HasOne<ColumnDef>().WithMany().HasForeignKey(x => x.ColumnDefId)
               .HasConstraintName("FK_MRI_Column");
    }
}

/// <summary>Конфігурація <see cref="CalculationRun"/>.</summary>
public sealed class CalculationRunConfiguration : IEntityTypeConfiguration<CalculationRun>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationRun> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationRun", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Status).HasMaxLength(32).IsRequired();
        builder.Property(x => x.StartedAt).HasColumnType("datetime2(3)").IsRequired();
        builder.Property(x => x.FinishedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.ErrorMessage).HasMaxLength(2000);

        // RK04 (D-158): момент знімка довідників; NULL — прогін до міграції.
        builder.Property(x => x.RegistryAsOfUtc).HasColumnType("datetime2(3)");

        // N2-03 (AN-80): момент входів чисел, коли прогін переніс результати старішого прогону; NULL — старт.
        builder.Property(x => x.InputsAsOfUtc).HasColumnType("datetime2(3)");

        // ✎ PERF-01 (D-564a, огляд H2): межа журналу комірок у мить завершення прогону (без годинників).
        builder.Property(x => x.CellChangeWatermark);

        // ✎ W15z M7 (огляд b11 №3): закомічена межа журналу комірок на старті прогону (входи чисел), без годинників.
        builder.Property(x => x.InputsCellChangeWatermark);

        // ✎ P-1123-20: стан джерел, які бачив прогін (відбитки на документ × період джерела), JSON.
        builder.Property(x => x.SourceStateJson).HasColumnType("nvarchar(max)");

        // S1: the run whose numbers this run reproduced unchanged (NULL - this run itself; older rows - NULL).
        builder.Property(x => x.NumbersChangedRunId);

        // ⛔ Унікальний ФІЛЬТРОВАНИЙ індекс — той самий прийом, що вже тримає
        // «поточний зріз» у `UX_ReportSnapshot_Current`. Доти інваріант
        // «актуальний прогін на область — щонайбільше один» не тримало НІЩО:
        // ні блокування, ні `rowversion`, ні індекс. `SwitchCurrentRunAsync`
        // знімає актуальність зі старих прогонів за ЗНІМКОМ, прочитаним на
        // початку власної транзакції, тож два одночасні завершення прогонів
        // одного проєкту й періоду одне одного не бачать і комітяться обидва.
        //
        // ⚠ Помилка не падала, а брехала: `ReadCurrentAsync` добирає
        // результати підзапитом `EXISTS (… Status = 'Current')` і при двох
        // актуальних прогонах повертає їх ОБ'ЄДНАННЯ — кожне число документа
        // двічі, за двома різними версіями методології. Звіт при цьому
        // будується й не кидає нічого.
        //
        // ⚠ Область — ТРІЙКА «проєкт × період × документ», а не пара «проєкт
        // × період»: перерахунки різних періодів ідуть паралельно, і кожен
        // має власний актуальний прогін. `PeriodKey IS NULL` (річний прогін) і
        // `DocumentId IS NULL` (прогін усього проєкту, третя хвиля UX-PASS R4,
        // «CalculationRun ховає результати сусідніх документів») — теж окремі
        // області, і SQL Server дає це задарма: в унікальному індексі NULL
        // рівний NULL.
        //
        // ⚠ Фільтр по `Status`, а не індекс по всій таблиці: знятих з
        // актуальності прогонів накопичуються мільйони, і вони мусять
        // співіснувати з чинним (ЗБР-1, «нічого не затирається»).
        // ✎ integ-calc-subject: четверта вісь — суб'єкт розрахунку (ProjectId NULL). Без неї прогони двох суб'єктів одного
        // періоду (NULL, P, NULL) змагалися б за одну актуальність.
        builder.HasIndex(x => new { x.ProjectId, x.PeriodKey, x.DocumentId, x.CalcSubjectId })
               .IsUnique()
               .HasFilter("[Status] = 'Current'")
               .HasDatabaseName("UX_CalculationRun_Current");

        // Вимір 2026-10-01 (1,5 млн прогонів): `ReportSnapshotStaleness` робить EXISTS за
        // `ProjectId` + `FinishedAt > BuiltAt`; FK_CR_Project індексу не мав — 21 тис. читань
        // і 18 с на кожне завершення розрахунку, з індексом 120 читань / 5 мс.
        builder.HasIndex(x => new { x.ProjectId, x.FinishedAt }, "IX_CalculationRun_Project_FinishedAt")
               .IncludeProperties(x => new { x.PeriodKey, x.Status, x.ErrorMessage });

        // Q1-04: прибиральник покинутих прогонів (`AbandonedWorkSweeper.CloseCalculationRunsAsync`) щохвилини
        // читає `Status = 'Running' AND StartedAt < @межа ORDER BY StartedAt`. Жоден з індексів вище цього не
        // обслуговує (фільтр першого — `Current`, другий починається з `ProjectId`), тож кожну хвилину запит
        // сканував усю `calc.CalculationRun` (мільйони прогонів). Фільтрований індекс по `Running` має рядки лише
        // для прогонів, що йдуть просто зараз (одиниці), тож запит — seek по кількох рядках.
        builder.HasIndex(x => x.StartedAt, "IX_CalculationRun_Running")
               .HasFilter("[Status] = 'Running'");

        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId)
               .HasConstraintName("FK_CR_Project");

        // ✎ integ-calc-subject (DESIGN-pi-composition-methodology §4): прогін належить рівно одному власнику — проєкту
        // (документні прогони, як і раніше) АБО суб'єкту розрахунку без документа.
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_CalculationRun_Owner",
            "([ProjectId] IS NOT NULL AND [CalcSubjectId] IS NULL) OR ([ProjectId] IS NULL AND [CalcSubjectId] IS NOT NULL)"));
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CR_CalcSubject");
        builder.HasIndex(x => new { x.CalcSubjectId, x.PeriodKey }, "IX_CalculationRun_CalcSubject")
               .HasFilter("[CalcSubjectId] IS NOT NULL");
    }
}

/// <summary>Конфігурація <see cref="CalculationIssue"/> (AN-69): лише поточні проблеми розрахунку.</summary>
public sealed class CalculationIssueConfiguration : IEntityTypeConfiguration<CalculationIssue>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationIssue> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationIssue", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.RowKey).HasMaxLength(CalculationIssue.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(32).IsRequired();
        builder.Property(x => x.DetectedAt).HasColumnType("datetime2(3)").IsRequired();

        // B66: деталі StepError (перший невдалий крок і код) і кількість (кроки рядка / відсіяні рядки RowInactive).
        builder.Property(x => x.StepCode).HasMaxLength(CalculationIssue.MaxStepCodeLength);
        builder.Property(x => x.ErrorCode).HasMaxLength(CalculationIssue.MaxErrorCodeLength);

        // ✎ fx-calc-subject-followups AC-7: відхилені рядки суб'єкта розрахунку — без документа й таблиці, власник
        // CalcSubjectId, рівно один (як CK_CRes_Owner). Без FK на суб'єкт: його тримає прогін (FK_CIssue_Run → FK_CR_CalcSubject).
        builder.Property(x => x.Reason).HasMaxLength(CalculationIssue.MaxReasonLength);
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_CIssue_Owner",
            "([DocumentId] IS NOT NULL AND [TableDefId] IS NOT NULL AND [CalcSubjectId] IS NULL) "
            + "OR ([DocumentId] IS NULL AND [TableDefId] IS NULL AND [CalcSubjectId] IS NOT NULL)"));
        builder.HasIndex(x => new { x.CalcSubjectId, x.PeriodKey })
               .HasDatabaseName("IX_CalculationIssue_Subject")
               .HasFilter("[CalcSubjectId] IS NOT NULL");

        // Читання аркуша й заміна проходу йдуть за однією адресою: документ × період × таблиця × копія.
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.TableDefId, x.SheetCopyId })
               .HasDatabaseName("IX_CalculationIssue_Address");

        // ✎ P-1124 (сироти calc.CalculationIssue): проблема не переживає свого прогону. Доти FK не було, і шляхи видалення
        // прогону (D-560/D-575 через SupersededResultsPurger, нічна задача, видалення документа, «зайвий» прогін задачі)
        // таблицю забували — 323 сироти на копії live. FK (NO ACTION, як FK_CRes_Run/FK_CStep_Run/FK_CIn_Run; каскад
        // заборонено ФВ-7.6, сторож DeleteBehaviorTests) робить сироту неможливою: шлях, що забув проблеми, падає 547,
        // а не смітить. Видалення — `CalculationIssueRunCleanup` перед рядком прогону. Проблеми, які прохід НЕ перерахував
        // (перенесені аркуші), переходять на новий прогін у транзакції перемикання (`CalculationIssueStore.CarryOverAsync`),
        // тож зі старим прогоном зникає лише мертве. Індекс — під перевірку FK, видалення й перенесення (seek, не скан).
        builder.HasIndex(x => x.CalculationRunId).HasDatabaseName("IX_CalculationIssue_Run");
        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CIssue_Run");
    }
}

/// <summary>✎ R3 F2 (AC-8, AC-9): <see cref="CalculationRowStatus"/> — row × methodology outcome of a run.</summary>
public sealed class CalculationRowStatusConfiguration : IEntityTypeConfiguration<CalculationRowStatus>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationRowStatus> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationRowStatus", "calc");

        // Clustered by run: writes append one run, readers (inspector, export, rpt) seek the current run of a document
        // period and then the instance; carry-over and cleanup go by run as well.
        builder.HasKey(x => new { x.CalculationRunId, x.TableInstanceId, x.RowKey, x.MethodologyId })
               .HasName("PK_CalculationRowStatus");
        builder.Property(x => x.RowKey).HasMaxLength(CalculationRowStatus.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.Reason).HasConversion<byte>().IsRequired();

        // Lifecycle of calc.CalculationIssue (FK NO ACTION, ФВ-7.6): removed with the run by CalculationIssueRunCleanup.
        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CRowStatus_Run");
    }
}

/// <summary>✎ C-1 / D-475: конфігурація <see cref="FormulaError"/> — поточний стан помилок формул (без партицій, без FK).</summary>
public sealed class FormulaErrorConfiguration : IEntityTypeConfiguration<FormulaError>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<FormulaError> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("FormulaError", "calc", t =>
            t.HasCheckConstraint("CK_FormulaError_Kind", "Kind IN (N'Error', N'Blocked')"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.RowKey).HasMaxLength(FormulaError.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.SourceRowKey).HasMaxLength(FormulaError.MaxRowKeyLength);
        builder.Property(x => x.Kind).HasMaxLength(16).IsRequired();
        builder.Property(x => x.ErrorCode).HasMaxLength(FormulaError.MaxErrorCodeLength).IsRequired();
        builder.Property(x => x.InputsJson).HasMaxLength(FormulaError.MaxInputsLength);
        builder.Property(x => x.Since).HasColumnType("datetime2(3)").IsRequired();

        // Один стан на комірку; пошук і заміна — за адресою комірки.
        builder.HasIndex(x => new { x.PeriodKey, x.TableRowId, x.ColumnDefId })
               .IsUnique()
               .HasDatabaseName("UX_FormulaError_Cell");

        // EXISTS у запиті екземплярів (RowStore) і читання зрізу — за екземпляром.
        builder.HasIndex(x => new { x.PeriodKey, x.TableInstanceId })
               .HasDatabaseName("IX_FormulaError_Instance");

        // Панель проблем і «Перевірити» — документ × період × копія.
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.SheetCopyId })
               .HasDatabaseName("IX_FormulaError_Document");
    }
}

/// <summary>Конфігурація <see cref="CalculationResult"/> — партиційованої таблиці.</summary>
/// <remarks>
/// ⚠ Ключ складений із <c>PeriodKey</c> і <c>Id</c>: партиційна функція
/// вимагає, щоб ключ партиціонування входив у кластерний індекс. Партиційну
/// схему EF не виражає — її створює скрипт (`D-66`), а модель лишається
/// узгодженою за формою ключа.
/// </remarks>
public sealed class CalculationResultConfiguration : IEntityTypeConfiguration<CalculationResult>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationResult> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ✎ integ-calc-subject (DESIGN-pi-composition-methodology §4.2, людина 09.12 Q4): власник результату — документ АБО
        // суб'єкт розрахунку, рівно один. Без FK на суб'єкт: його тримає прогін (FK_CRes_Run → FK_CR_CalcSubject), а перевірка
        // FK на партиційованій таблиці з мільйонами рядків коштувала б скану при кожному видаленні суб'єкта.
        builder.ToTable("CalculationResult", "calc", t => t.HasCheckConstraint(
            "CK_CRes_Owner",
            "([DocumentId] IS NOT NULL AND [CalcSubjectId] IS NULL) OR ([DocumentId] IS NULL AND [CalcSubjectId] IS NOT NULL)"));
        builder.HasKey(x => new { x.PeriodKey, x.Id }).HasName("PK_CalculationResult");

        // Id береться з SEQUENCE, а не з IDENTITY: значення потрібне ДО
        // вставки, щоб завантажити результати і трейс одним проходом
        // SqlBulkCopy.
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.SourceRowKey).HasMaxLength(100);
        builder.Property(x => x.OutputCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");
        builder.Property(x => x.SubstanceEntryId).HasConversion<int?>();

        // HSE301 F6 (D-175): DEFAULT 0 = Output — наявні рядки лишаються виходами.
        builder.Property(x => x.Kind)
               .HasDefaultValue(Domain.Enums.CalculationResultKind.Output, "DF_CRes_Kind")
               .ValueGeneratedNever();

        builder.HasIndex(x => new { x.PeriodKey, x.DocumentId, x.MethodologyVersionId, x.OutputCode })
               .HasDatabaseName("IX_CalculationResult_Lookup")
               .IncludeProperties(x => new { x.Value, x.UnitId, x.SubstanceEntryId, x.SourceRowKey });

        // ⛔ HSE301 U1 (аудит C6 п.3): індекс під FK_CRes_Unit. Без нього і
        // перевірка ключа при видаленні одиниці, і «де використовується»
        // (UnitStore: CalculationResults.AnyAsync(UnitId == …)) сканують усю
        // таблицю — мільйони рядків на рік. Міграція U1UnitForeignKeys створює
        // його сирим SQL (ONLINE лише на Enterprise/Azure, вирівняно зі схемою
        // партиціонування таблиці); тут — лише форма для моделі.
        builder.HasIndex(x => x.UnitId).HasDatabaseName("IX_CalculationResult_UnitId");

        // ✎ integ-calc-subject: читання результатів суб'єкта за період і прогоном. Фільтрований — документних рядків у ньому
        // немає; без ON індекс успадковує схему партиціонування таблиці (ps_ByPeriodKey).
        builder.HasIndex(x => new { x.PeriodKey, x.CalcSubjectId, x.CalculationRunId })
               .HasDatabaseName("IX_CalculationResult_Subject")
               .HasFilter("[CalcSubjectId] IS NOT NULL")
               .IncludeProperties(x => new { x.MethodologyVersionId, x.SourceRowKey, x.OutputCode, x.Value, x.UnitId, x.Kind });

        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CRes_Run");
        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_CRes_MV");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_CRes_Unit");
    }
}

/// <summary>Конфігурація <see cref="CalculationInputRow"/> — доказової бази відтворюваності.</summary>
public sealed class CalculationInputConfiguration : IEntityTypeConfiguration<CalculationInputRow>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationInputRow> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationInput", "calc");
        builder.HasKey(x => new { x.PeriodKey, x.Id }).HasName("PK_CalculationInput");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.SourceRowKey).HasMaxLength(100);
        builder.Property(x => x.ArgumentCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");
        builder.Property(x => x.ValueString).HasMaxLength(400);

        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CIn_Run");
    }
}

/// <summary>Конфігурація <see cref="CalculationStep"/> — трейсу.</summary>
public sealed class CalculationStepConfiguration : IEntityTypeConfiguration<CalculationStep>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationStep> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationStep", "calc");
        builder.HasKey(x => new { x.PeriodKey, x.Id }).HasName("PK_CalculationStep");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.StepCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Expression).HasMaxLength(CalculationStep.MaxStepExpressionLength);
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");
        builder.Property(x => x.Masked).HasColumnName("MaskedZero").HasDefaultValue(Domain.Enums.MaskedZeroReason.None);

        // ✎ D-565 (PERF-03): `TraceJson` — обчислюване читання з двох колонок. Нестиснений текст кроків до
        // D-565 лишається в `TraceJson nvarchar(max)`; нові кроки — GZIP(UTF-16LE) у `TraceJsonGz varbinary(max)`
        // (формат SQL `COMPRESS(N'…')`). Мішаний формат без перенесення 46 ГБ: старі кроки прибирає D-560.
        builder.Ignore(x => x.TraceJson);
        builder.Property(x => x.TraceJsonText).HasColumnName("TraceJson");
        builder.Property(x => x.TraceJsonGz).HasColumnName("TraceJsonGz").HasColumnType("varbinary(max)");

        // HSE301 F6: адреса кроку (§7.1). Типи — як у `calc.CalculationResult`
        // (`SourceRowKey nvarchar(100)`, `SubstanceEntryId int`), щоб крок і його
        // результат з'єднувалися без перетворень.
        builder.Property(x => x.SourceRowKey).HasMaxLength(100);
        builder.Property(x => x.SubstanceEntryId).HasConversion<int?>();

        // ⛔ Фільтрований індекс, а не звичайний. Замаскованих кроків мало —
        // решта трейсу це `MaskedZero = 0`, — а питання до них рівно одне:
        // «покажи всі». Звичайний індекс по колонці, яка майже завжди нуль,
        // коштував би місця на кожному з мільйонів рядків і не пришвидшив би
        // нічого; фільтрований важить стільки, скільки самих знахідок.
        //
        // ⚠ Саме заради цього запиту крок і робиться: директива обіцяє, що
        // випадків знайдеться чимало, і що це найцінніший побічний результат
        // міграції. Обіцянка здійсненна лише тоді, коли їх можна перелічити.
        builder.HasIndex(x => new { x.PeriodKey, x.Masked })
               .HasDatabaseName("IX_CStep_Masked")
               .HasFilter("[MaskedZero] <> 0");

        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CStep_Run");
    }
}
