using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary><see cref="OwnerStandIn"/> (<c>doc.OwnerStandIn</c>): a person works in the documents of an owner in their place.</summary>
/// <remarks>
/// The indexes are for two readings: every request asks whether the person has an entry about now (person, last day), and the list of an
/// owner with the check of overlapping entries (project, owner, last day). Ended ones are in neither. FKs are NO ACTION, as everywhere:
/// who deletes a document or a project removes the rows in the same transaction.
/// </remarks>
public sealed class OwnerStandInConfiguration : IEntityTypeConfiguration<OwnerStandIn>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OwnerStandIn> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("OwnerStandIn", "doc", t =>
        {
            t.HasCheckConstraint("CK_OwnerStandIn_Days", "LastDay >= FirstDay");
            t.HasCheckConstraint("CK_OwnerStandIn_People", "StandInUserId <> OwnerUserId");
            t.HasCheckConstraint(
                "CK_OwnerStandIn_End",
                "(EndedAt IS NULL AND EndedByUserId IS NULL) OR (EndedAt IS NOT NULL AND EndedByUserId IS NOT NULL)");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.FirstDay).HasColumnType("date");
        builder.Property(x => x.LastDay).HasColumnType("date");
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.EndedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RowVersion).IsRowVersion();

        builder.HasIndex(x => new { x.StandInUserId, x.LastDay })
               .HasFilter("[EndedAt] IS NULL")
               .IncludeProperties(x => new { x.FirstDay, x.EndedAt })   // EndedAt too: without it "IS NULL" reads the table, not this index
               .HasDatabaseName("IX_OwnerStandIn_Person");

        // Ended ones too: the history of cells asks whether the author of a change ever worked in place of the owner.
        builder.HasIndex(x => new { x.ProjectId, x.OwnerUserId, x.LastDay })
               .IncludeProperties(x => new { x.StandInUserId, x.EndedAt })
               .HasDatabaseName("IX_OwnerStandIn_Owner");

        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId).HasConstraintName("FK_OwnerStandIn_Project");
        builder.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerUserId).HasConstraintName("FK_OwnerStandIn_Owner");
        builder.HasOne<User>().WithMany().HasForeignKey(x => x.StandInUserId).HasConstraintName("FK_OwnerStandIn_StandIn");
        builder.HasOne<User>().WithMany().HasForeignKey(x => x.CreatedByUserId).HasConstraintName("FK_OwnerStandIn_CreatedBy");
        builder.HasOne<User>().WithMany().HasForeignKey(x => x.EndedByUserId).HasConstraintName("FK_OwnerStandIn_EndedBy");

        builder.HasMany(x => x.Documents)
               .WithOne()
               .HasForeignKey(d => d.StandInId)
               .HasConstraintName("FK_OwnerStandInDocument_StandIn");
        builder.Navigation(x => x.Documents).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

/// <summary><see cref="OwnerStandInDocument"/> (<c>doc.OwnerStandInDocument</c>): the chosen documents of an entry.</summary>
public sealed class OwnerStandInDocumentConfiguration : IEntityTypeConfiguration<OwnerStandInDocument>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OwnerStandInDocument> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("OwnerStandInDocument", "doc");
        builder.HasKey(x => new { x.StandInId, x.DocumentId });
        builder.HasIndex(x => x.DocumentId).HasDatabaseName("IX_OwnerStandInDocument_Document");
        builder.HasOne<Document>().WithMany().HasForeignKey(x => x.DocumentId).HasConstraintName("FK_OwnerStandInDocument_Document");
    }
}
