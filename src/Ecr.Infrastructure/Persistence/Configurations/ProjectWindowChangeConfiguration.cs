using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>
/// ✎ project-window (етап 2, M1): конфігурація <see cref="ProjectWindowChange"/> (<c>doc.ProjectWindowChange</c>) —
/// журнал зміни зміщення вікна проєкту.
/// </summary>
/// <remarks>
/// ⚠ FK — NO ACTION (конвенція бази): остаточне видалення проєкту прибирає журнал явно (<c>ProjectPurgeStore</c>).
/// </remarks>
public sealed class ProjectWindowChangeConfiguration : IEntityTypeConfiguration<ProjectWindowChange>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ProjectWindowChange> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ProjectWindowChange", "doc", t =>
        {
            t.HasCheckConstraint("CK_ProjectWindowChange_Reason", "LEN(Reason) > 0");
            t.HasCheckConstraint(
                "CK_ProjectWindowChange_Offsets",
                "(OldOffsetDays IS NULL OR OldOffsetDays >= 0) AND (NewOffsetDays IS NULL OR NewOffsetDays >= 0)");
        });

        builder.HasKey(x => x.Id).HasName("PK_ProjectWindowChange");
        builder.Property(x => x.Reason).HasMaxLength(ProjectWindowChange.MaxReasonLength).IsRequired();
        builder.Property(x => x.ChangedAtUtc).HasColumnType("datetime2(3)");

        builder.HasIndex(x => new { x.ProjectId, x.ChangedAtUtc }).HasDatabaseName("IX_ProjectWindowChange_Project");

        builder.HasOne<Project>()
               .WithMany()
               .HasForeignKey(x => x.ProjectId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_ProjectWindowChange_Project");

        builder.HasOne<User>()
               .WithMany()
               .HasForeignKey(x => x.ChangedByUserId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_ProjectWindowChange_User");
    }
}
