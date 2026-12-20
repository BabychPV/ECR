using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>
/// ✎ D-461: configuration of <see cref="CellFormulaOverride"/> (<c>doc.CellFormulaOverride</c>), the "manual value
/// instead of a formula" marks.
/// </summary>
/// <remarks>
/// ⛔ Зовнішніх ключів НЕМАЄ навмисно (як у <c>doc.CellStyle</c>): архівація звільняє партиції <c>doc.TableRow</c>
/// через <c>TRUNCATE … WITH (PARTITIONS)</c>. Партиційний стовпець — перший у ключі; розміщення на
/// <c>ps_ByPeriodKey</c> задає <c>07-partition-tables.sql</c>. Індекс за екземпляром — для зрізу (одна таблиця ×
/// період), за періодом — для перерахунку документа (усі таблиці періоду).
///
/// ✎ D-603: вид джерела (<c>SourceKind</c>: 0 формула, 1 PI) і прив'язка (<c>BindingId</c>) — єдиний зовнішній ключ
/// таблиці, НА <c>ext.CellSourceBinding</c>, без каскаду. Він посилається ЗВІДСИ, тож <c>TRUNCATE … WITH (PARTITIONS)</c>
/// цієї таблиці не забороняє; індекс за прив'язкою фільтрований (майже всі рядки — формули, <c>NULL</c>), на схему
/// партиціонування його переносить <c>07-partition-tables.sql</c>, як і решту.
/// </remarks>
public sealed class CellFormulaOverrideConfiguration : IEntityTypeConfiguration<CellFormulaOverride>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CellFormulaOverride> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CellFormulaOverride", "doc", t =>
            t.HasCheckConstraint("CK_CellFormulaOverride_Reason", "LEN(Reason) > 0"));

        // ✎ D-603: формула — без прив'язки, PI — рівно з однією. Інше поєднання — позначка, якої не зрозуміє ні зріз,
        // ні повернення значення PI.
        builder.ToTable("CellFormulaOverride", "doc", t =>
            t.HasCheckConstraint(
                "CK_CellFormulaOverride_Source",
                "(SourceKind = 0 AND BindingId IS NULL) OR (SourceKind = 1 AND BindingId IS NOT NULL)"));

        builder.HasKey(x => new { x.PeriodKeyValue, x.TableRowId, x.ColumnDefId }).HasName("PK_CellFormulaOverride");

        builder.Property(x => x.PeriodKeyValue).HasColumnName("PeriodKey");
        builder.Property(x => x.TableRowId).HasColumnName("TableRowId");
        builder.Property(x => x.ColumnDefId).HasColumnName("ColumnDefId");
        builder.Property(x => x.Reason).HasMaxLength(CellFormulaOverride.MaxReasonLength).IsRequired();
        builder.Property(x => x.SetAt).HasColumnType("datetime2(3)");

        // ⚠ DEFAULT 0 — для наявних рядків і сирих INSERT (архів, розархівація), а EF надсилає значення завжди
        // (`EnumDefaultSentinelTests`).
        builder.Property(x => x.SourceKind).HasColumnType("tinyint")
               .HasDefaultValue(CellOverrideSourceKind.Formula, "DF_CellFormulaOverride_Source").ValueGeneratedNever();

        builder.HasIndex(x => new { x.PeriodKeyValue, x.TableInstanceId })
               .HasDatabaseName("IX_CellFormulaOverride_Instance")
               // ✎ D-603: зріз відрізняє ручні PI-комірки від ручних формульних без звернення до кластерного індексу.
               .IncludeProperties(x => new { x.SourceKind, x.BindingId });

        builder.HasIndex(x => x.BindingId)
               .HasFilter("[BindingId] IS NOT NULL")
               .HasDatabaseName("IX_CellFormulaOverride_Binding");
        builder.HasOne<CellSourceBinding>().WithMany().HasForeignKey(x => x.BindingId)
               .HasConstraintName("FK_CellFormulaOverride_Binding");

        builder.Ignore(x => x.Address);
    }
}
