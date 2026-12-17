using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="SourceDeletion"/> (✎ integ-source-delete-cascade, кошик).</summary>
/// <remarks>
/// ⚠ Без FK на об'єкт: рядок кошика переживає стирання самого об'єкта (історія «хто, коли, чому»), а вид об'єкта — у
/// <see cref="SourceDeletion.ObjectKind"/>. Один живий запис (стан 1 чи 2) на об'єкт — фільтрований унікальний індекс.
/// </remarks>
public sealed class SourceDeletionConfiguration : IEntityTypeConfiguration<SourceDeletion>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SourceDeletion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SourceDeletion", "ext", t =>
        {
            t.HasCheckConstraint("CK_SourceDeletion_Kind", "[ObjectKind] IN (1, 2, 3)");
            t.HasCheckConstraint("CK_SourceDeletion_State", "[State] IN (1, 2, 3, 4)");
        });
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ObjectKind).HasColumnType("tinyint");
        builder.Property(x => x.State).HasColumnType("tinyint");
        builder.Property(x => x.Code).HasMaxLength(200).IsRequired();
        builder.Property(x => x.Name).HasMaxLength(400).IsRequired();
        builder.Property(x => x.DeletedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.Reason).HasMaxLength(SourceDeletion.MaxReasonLength).IsRequired();
        builder.Property(x => x.ImpactHash).HasMaxLength(64).IsUnicode(false).IsRequired();
        builder.Property(x => x.ImpactJson).HasColumnType("nvarchar(max)").IsRequired();
        builder.Property(x => x.SnapshotJson).HasColumnType("nvarchar(max)").IsRequired();
        builder.Property(x => x.PurgeAfter).HasColumnType("datetime2(3)");
        builder.Property(x => x.JobId).HasMaxLength(200);
        builder.Property(x => x.PurgeStartedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.PurgedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RestoredAt).HasColumnType("datetime2(3)");

        builder.HasIndex(x => new { x.ObjectKind, x.ObjectId })
               .IsUnique()
               .HasFilter("[State] IN (1, 2)")
               .HasDatabaseName("UX_SourceDeletion_Live");
        builder.HasIndex(x => new { x.State, x.PurgeAfter }).HasDatabaseName("IX_SourceDeletion_Due");
    }
}
