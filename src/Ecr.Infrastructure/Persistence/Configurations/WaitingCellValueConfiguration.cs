using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="WaitingCellValue"/> (<c>ext.WaitingCellValue</c>).</summary>
/// <remarks>
/// No foreign key to <c>doc.*</c>: the archive truncates partitions of those tables. Not partitioned: only values that wait now.
/// The deletion of a document or of a sheet copy and a template move clean it; the nightly check finds what is left over.
/// </remarks>
public sealed class WaitingCellValueConfiguration : IEntityTypeConfiguration<WaitingCellValue>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WaitingCellValue> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("WaitingCellValue", "ext", t => t.HasCheckConstraint(
            "CK_WCV_Kinds", "Origin BETWEEN 1 AND 4 AND Reason BETWEEN 1 AND 5"));
        builder.ToTable("WaitingCellValue", "ext", t => t.HasCheckConstraint("CK_WCV_Blockers", "ISJSON(BlockersJson) = 1"));
        builder.ToTable("WaitingCellValue", "ext", t => t.HasCheckConstraint(
            "CK_WCV_Left", "(LeftAt IS NULL AND LeftByUserId IS NULL) OR (LeftAt IS NOT NULL AND LeftByUserId IS NOT NULL)"));

        builder.HasKey(x => new { x.PeriodKey, x.TableInstanceId, x.RowKey, x.ColumnDefId, x.Origin }).HasName("PK_WaitingCellValue");

        builder.Property(x => x.RowKey).HasMaxLength(100);
        builder.Property(x => x.Origin).HasColumnType("tinyint").ValueGeneratedNever();
        builder.Property(x => x.Reason).HasColumnType("tinyint");
        builder.Property(x => x.BlockersJson).IsRequired();
        builder.Property(x => x.Since).HasColumnType("datetime2(3)");
        builder.Property(x => x.LastSeenAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.LeftAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.RowVersion).IsRowVersion();
        // Written with BlockersJson, the check keeps them equal. Not a computed column: SQL Server computes it anew from the text of every line
        // instead of reading it from the index.
        builder.Property(x => x.BlockersHash).HasColumnType("binary(32)").IsRequired();
        builder.ToTable("WaitingCellValue", "ext", t => t.HasCheckConstraint(
            "CK_WCV_Hash", "BlockersHash = CAST(HASHBYTES('SHA2_256', BlockersJson) AS binary(32))"));

        // Whether a table of a document has anything waiting (asked for every instance written) and what waits in a document; what a
        // source has waiting (the job asks before it reads).
        builder.HasIndex(x => new { x.DocumentId, x.TableDefId, x.PeriodKey }).HasDatabaseName("IX_WaitingCellValue_Document");

        // The number of waiting values in the list of documents (DocumentIssueCounts): only those nobody has decided about, by blockers.
        // LeftAt is in the index too: without it SQL Server reads every line of the table to see that it is NULL.
        builder.HasIndex(x => new { x.DocumentId, x.BlockersHash })
            .HasDatabaseName("IX_WaitingCellValue_Undecided").HasFilter("[LeftAt] IS NULL")
            .IncludeProperties("TableDefId", "LastSeenAt", "LeftAt");
        builder.HasIndex(x => new { x.SourceEntityId, x.MapId }).HasDatabaseName("IX_WaitingCellValue_Source");
    }
}
