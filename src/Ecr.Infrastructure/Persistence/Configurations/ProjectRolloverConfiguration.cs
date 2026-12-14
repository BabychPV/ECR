using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>
/// ✎ project-window (етап 5, M3; §8.1): конфігурація <see cref="ProjectRollover"/> (<c>doc.ProjectRollover</c>) — стан
/// переходу проєкту на наступний рік, один рядок на попередника.
/// </summary>
/// <remarks>
/// FK без каскаду: видалення проєкту прибирає свій рядок і знімає себе з чужого явно (<c>ProjectStore.DeleteAsync</c>).
/// </remarks>
public sealed class ProjectRolloverConfiguration : IEntityTypeConfiguration<ProjectRollover>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ProjectRollover> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ProjectRollover", "doc", t =>
        {
            t.HasCheckConstraint("CK_ProjectRollover_Status", "Status IN (1, 2, 3, 4, 5)");
            t.HasCheckConstraint("CK_ProjectRollover_Year", "TargetYear BETWEEN 1900 AND 9999");

            // Наступник є рівно тоді, коли стан — Created (1).
            t.HasCheckConstraint(
                "CK_ProjectRollover_Successor",
                "(Status = 1 AND SuccessorProjectId IS NOT NULL) OR (Status <> 1 AND SuccessorProjectId IS NULL)");
        });

        builder.HasKey(x => x.PredecessorProjectId).HasName("PK_ProjectRollover");
        builder.Property(x => x.PredecessorProjectId).ValueGeneratedNever();
        builder.Property(x => x.Status).HasConversion<byte>();
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.ActivatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RemindedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.Message).HasMaxLength(ProjectRollover.MaxMessageLength);

        builder.HasIndex(x => x.SuccessorProjectId)
               .IsUnique()
               .HasFilter("[SuccessorProjectId] IS NOT NULL")
               .HasDatabaseName("UQ_ProjectRollover_Successor");

        builder.HasOne<Project>()
               .WithMany()
               .HasForeignKey(x => x.PredecessorProjectId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_ProjectRollover_Predecessor");

        builder.HasOne<Project>()
               .WithMany()
               .HasForeignKey(x => x.SuccessorProjectId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_ProjectRollover_Successor");

        builder.HasOne<User>()
               .WithMany()
               .HasForeignKey(x => x.CreatedByUserId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_ProjectRollover_CreatedBy");
    }
}
