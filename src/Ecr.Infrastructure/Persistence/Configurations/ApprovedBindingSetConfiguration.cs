// src/Ecr.Infrastructure/Persistence/Configurations/ApprovedBindingSetConfiguration.cs
using Ecr.Domain.Entities.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="ApprovedBindingSet"/>.</summary>
/// <remarks>
/// No foreign key to the sheet: a set outlives the documents approved with it, and it must not stop a version nobody uses
/// from being discarded. Sheet ids are never given twice, so such a set is only a few unread rows.
/// </remarks>
public sealed class ApprovedBindingSetConfiguration : IEntityTypeConfiguration<ApprovedBindingSet>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovedBindingSet> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovedBindingSet", "cfg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ContentHash).HasColumnType("binary(32)").IsRequired();
        builder.HasIndex(x => new { x.SheetDefId, x.ContentHash }).IsUnique().HasDatabaseName("UQ_ApprovedBindingSet");
    }
}

/// <summary>Configuration of <see cref="ApprovedBindingSetItem"/>.</summary>
public sealed class ApprovedBindingSetItemConfiguration : IEntityTypeConfiguration<ApprovedBindingSetItem>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovedBindingSetItem> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovedBindingSetItem", "cfg");
        builder.HasKey(x => new { x.SetId, x.BindingId });
        builder.Property(x => x.OutputCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.MatchJson).HasColumnType("nvarchar(max)").IsRequired();

        // The report views ask for one table at a time; by the key alone each row of a table instance read the set of the whole
        // sheet, and the view of a year table the rows of all sets.
        builder.HasIndex(x => new { x.TableDefId, x.SetId })
               .HasDatabaseName("IX_ApprovedBindingSetItem_Table")
               .IncludeProperties(x => new { x.ColumnDefId, x.MethodologyId, x.OutputCode, x.MatchJson });
        builder.HasOne<ApprovedBindingSet>()
               .WithMany()
               .HasForeignKey(x => x.SetId)
               .HasConstraintName("FK_ApprovedBindingSetItem_Set");
    }
}
