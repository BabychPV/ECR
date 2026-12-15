using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>
/// ✎ project-window (етап 7, §10.2, M4): конфігурація <see cref="SheetPeriodWaiver"/> (<c>doc.SheetPeriodWaiver</c>) — аркуш
/// (документ) знято з очікування за період (рік).
/// </summary>
/// <remarks>
/// <para>
/// ⚠ <c>UQ_SheetPeriodWaiver_Active</c> (документ, рядок складу, період) з фільтром <c>RevokedAt IS NULL</c> — і «одне
/// діюче зняття на ту саму ціль» на рівні бази, і пошук знять документа в правилі очікуваного (<c>SheetExpectation</c>).
/// NULL у ключі (увесь документ / увесь рік) для унікального індексу SQL Server — рівні між собою, тож дубль і там
/// відмовляє.
/// </para>
/// <para>
/// ⚠ FK лише на документ і автора (NO ACTION, конвенція бази): видалення документа прибирає зняття явно
/// (<c>DocumentDeletionStore</c>). На рядок складу FK немає свідомо: видалення копії аркуша не має падати через зняття —
/// зняття на неіснуючий рядок не охоплює нічого.
/// </para>
/// </remarks>
public sealed class SheetPeriodWaiverConfiguration : IEntityTypeConfiguration<SheetPeriodWaiver>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SheetPeriodWaiver> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SheetPeriodWaiver", "doc", t =>
        {
            t.HasCheckConstraint("CK_SheetPeriodWaiver_Reason", "LEN(Reason) > 0");
            t.HasCheckConstraint(
                "CK_SheetPeriodWaiver_Period",
                "PeriodKey IS NULL OR (PeriodKey / 100 BETWEEN 1900 AND 9999 AND PeriodKey % 100 BETWEEN 1 AND 99)");
            t.HasCheckConstraint(
                "CK_SheetPeriodWaiver_Revoke",
                "(RevokedAt IS NULL AND RevokedByUserId IS NULL) OR (RevokedAt IS NOT NULL AND RevokedByUserId IS NOT NULL)");
        });

        builder.HasKey(x => x.Id);

        builder.Property(x => x.PeriodKeyValue).HasColumnName("PeriodKey");
        builder.Property(x => x.Reason).HasMaxLength(SheetPeriodWaiver.MaxReasonLength).IsRequired();
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RevokedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.HasIndex(x => new { x.DocumentId, x.DocumentSheetId, x.PeriodKeyValue })
               .IsUnique()
               .HasFilter("[RevokedAt] IS NULL")
               .HasDatabaseName("UQ_SheetPeriodWaiver_Active");

        builder.HasOne<Document>()
               .WithMany()
               .HasForeignKey(x => x.DocumentId)
               .HasConstraintName("FK_SheetPeriodWaiver_Document");

        builder.HasOne<User>()
               .WithMany()
               .HasForeignKey(x => x.CreatedByUserId)
               .HasConstraintName("FK_SheetPeriodWaiver_CreatedBy");
    }
}
