using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>
/// ✎ D-603: конфігурація <see cref="CellSourceBinding"/> (<c>ext.CellSourceBinding</c>) — прив'язки комірки місячної
/// колонки шаблону до тега PI з власним вікном.
/// </summary>
/// <remarks>
/// ⚠ Межі частин вікна тримає ще й база (<c>CK_CSB_Window</c>) — ті самі, що в <see cref="CellWindowSpec.Custom"/>;
/// довжину вікна (&gt;0, ≤366 діб для кожного місяця) база не перевіряє — це правило домену.
/// ✎ D-603 (N днів до кінця місяця): день межі — <c>smallint</c> −27…31 (−k — останній день мінус k), не <c>tinyint</c>.
/// </remarks>
public sealed class CellSourceBindingConfiguration : IEntityTypeConfiguration<CellSourceBinding>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CellSourceBinding> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ⚠ Кожне обмеження — окремим викликом ToTable (див. EntityFieldMapConfiguration).
        builder.ToTable("CellSourceBinding", "ext", t => t.HasCheckConstraint(
            "CK_CSB_Kinds",
            // Перелік закритий: 8 видів згортки (`AggregationKind`) і 2 види вікна (`CellWindowKind`).
            "Aggregation BETWEEN 0 AND 7 AND WindowKind BETWEEN 0 AND 1"));
        builder.ToTable("CellSourceBinding", "ext", t => t.HasCheckConstraint(
            "CK_CSB_Window",
            "StartMonthOffset BETWEEN -12 AND 12 AND EndMonthOffset BETWEEN -12 AND 12 "
            + "AND StartDay BETWEEN -27 AND 31 AND EndDay BETWEEN -27 AND 31 "
            + "AND StartHour BETWEEN 0 AND 23 AND EndHour BETWEEN 0 AND 23"));
        builder.ToTable("CellSourceBinding", "ext", t => t.HasCheckConstraint(
            "CK_CSB_RowKey", "LEN(RowKey) > 0"));

        builder.HasKey(x => x.Id);

        builder.Property(x => x.RowKey).HasMaxLength(CellSourceBinding.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.Aggregation).HasColumnType("tinyint");
        builder.Property(x => x.WindowKind).HasColumnType("tinyint");

        // ⚠ HasDefaultValue + ValueGeneratedNever: DEFAULT схеми — для скриптів і DBA, а EF надсилає значення завжди
        // (`EnumDefaultSentinelTests`, той самий прийом, що в RowWindowMap).
        builder.Property(x => x.AllowManualOverride).HasDefaultValue(true, "DF_CSB_AllowManual").ValueGeneratedNever();
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_CSB_Active").ValueGeneratedNever();
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.ModifiedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RowVersion).IsRowVersion();
        builder.Ignore(x => x.Window);

        // ⛔ Одна ЧИННА прив'язка на комірку шаблону (колонка + рядок): дві писали б у ту саму комірку, і число залежало б
        // від того, котра відпрацювала останньою. Знята прив'язка (IsActive = 0) лишається для значень і позначок, тож
        // унікальність — серед активних (фільтр), і комірку можна прив'язати наново.
        builder.HasIndex(x => new { x.ColumnDefId, x.RowKey })
               .IsUnique()
               .HasFilter("[IsActive] = 1")
               .HasDatabaseName("UQ_CellSourceBinding_Cell");

        // Зріз таблиці й синк: «чинні прив'язки таблиці» одним пошуком без звернень до кластерного індексу — усе, що
        // потрібно, щоб розгорнути вікно й згортку, у INCLUDE.
        builder.HasIndex(x => x.TableDefId)
               .HasFilter("[IsActive] = 1")
               .IncludeProperties(x => new
               {
                   x.ColumnDefId, x.RowKey, x.EntityFieldMapId, x.Aggregation, x.IsStep, x.WindowKind,
                   x.StartMonthOffset, x.StartDay, x.StartHour, x.EndMonthOffset, x.EndDay, x.EndHour,
                   x.AllowManualOverride,
               })
               .HasDatabaseName("IX_CellSourceBinding_Table");

        // Синк: «які прив'язки живить цей тег» (мапінг). Без фільтра: ним же SQL Server перевіряє FK_CSB_Map при
        // видаленні мапінгу.
        builder.HasIndex(x => x.EntityFieldMapId).HasDatabaseName("IX_CellSourceBinding_Map");

        builder.HasOne<EntityFieldMap>().WithMany().HasForeignKey(x => x.EntityFieldMapId)
               .HasConstraintName("FK_CSB_Map");
        builder.HasOne<TableDef>().WithMany().HasForeignKey(x => x.TableDefId)
               .HasConstraintName("FK_CSB_Table");

        // ⛔ Ключ на колонку СКЛАДЕНИЙ — (TableDefId, ColumnDefId) на UQ_ColumnDef_ForFk, як FK_RWM_Target: ключ лише на
        // Id пропустив би колонку з чужої таблиці.
        builder.HasOne<ColumnDef>().WithMany()
               .HasForeignKey(x => new { x.TableDefId, x.ColumnDefId })
               .HasPrincipalKey(c => new { c.TableDefId, c.Id })
               .HasConstraintName("FK_CSB_Column");
        builder.HasOne<User>().WithMany().HasForeignKey(x => x.CreatedByUserId)
               .HasConstraintName("FK_CSB_CreatedBy");
    }
}

/// <summary>
/// ✎ D-603: конфігурація <see cref="CellSourceValue"/> (<c>ext.CellSourceValue</c>) — останнього значення PI комірки
/// документа.
/// </summary>
/// <remarks>
/// ⛔ Ключа на <c>doc.TableInstance</c> немає навмисно (архівація: <c>TRUNCATE … WITH (PARTITIONS)</c>); чистку тримають
/// <c>DocumentDeletionStore</c>, <c>DocumentSheetCopyStore.DeleteCopyAsync</c> і перенос версії. Таблиця не
/// партиційована: рядок на прив'язану комірку документа, обсяг — тисячі, не мільйони.
/// What a fold writes while its document is being deleted goes with its mapping (<c>CollectionStore.RemoveFieldMapAsync</c>).
/// </remarks>
public sealed class CellSourceValueConfiguration : IEntityTypeConfiguration<CellSourceValue>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CellSourceValue> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CellSourceValue", "ext", t => t.HasCheckConstraint(
            "CK_CSV_Numbers",
            "PointCount >= 0 AND (PercentGood IS NULL OR PercentGood BETWEEN 0 AND 100)"));
        builder.ToTable("CellSourceValue", "ext", t => t.HasCheckConstraint(
            "CK_CSV_Window", "WindowEndUtc > WindowStartUtc"));

        // ⚠ Ключ починається з екземпляра й періоду: зріз читає значення ВСІХ прив'язок таблиці екземпляра одним
        // діапазонним пошуком, і той самий діапазон прибирає видалення документа / копії / перенос версії. Синк пише
        // пачками за тими самими (екземпляр, період). Тригерів і обчислюваних колонок немає — масовому MERGE не заважають.
        builder.HasKey(x => new { x.TableInstanceId, x.PeriodKey, x.BindingId }).HasName("PK_CellSourceValue");

        // Та сама точність, що doc.CellValue.ValueNumeric (D-148): значення переходить у комірку без округлення.
        builder.Property(x => x.Value).HasPrecision(34, 16);

        // Відсоток, не вимірювана величина: decimal(5,2), як ext.RowWindowValue.PercentGood.
        builder.Property(x => x.PercentGood).HasPrecision(5, 2);
        builder.Property(x => x.WindowStartUtc).HasColumnType("datetime2(3)");
        builder.Property(x => x.WindowEndUtc).HasColumnType("datetime2(3)");
        builder.Property(x => x.FoldedAt).HasColumnType("datetime2(3)");

        // Значення однієї прив'язки (перевірка FK_CSV_Binding, зняття прив'язки, «звідки це значення»).
        builder.HasIndex(x => x.BindingId).HasDatabaseName("IX_CellSourceValue_Binding");

        builder.HasOne<CellSourceBinding>().WithMany().HasForeignKey(x => x.BindingId)
               .HasConstraintName("FK_CSV_Binding");
    }
}
