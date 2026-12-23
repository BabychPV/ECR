using Ecr.Domain.Entities.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="RecalcOutboxItem"/> (<c>itg.RecalcOutbox</c>, integ-recalc-self-heal).</summary>
/// <remarks>
/// <para>
/// <c>IX_RecalcOutbox_Pending</c> — the dispatcher cycle reads only due pending rows: one seek, whatever the history size.
/// The two included columns are the rest of its condition: without them SQL Server reads the whole table instead.
/// </para>
/// <para>
/// ⛔ <c>UX_RecalcOutbox_Dedup</c> — two pending, UNCLAIMED intents with the same kind and key are one. A claimed intent is
/// outside the filter on purpose: its handler may already have read the data, so a later change must not merge into it.
/// </para>
/// </remarks>
public sealed class RecalcOutboxConfiguration : IEntityTypeConfiguration<RecalcOutboxItem>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RecalcOutboxItem> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RecalcOutbox", "itg");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Kind).HasMaxLength(RecalcOutboxItem.KindMaxLength).IsUnicode(false).IsRequired();
        builder.Property(x => x.DedupKey).HasMaxLength(RecalcOutboxItem.DedupKeyMaxLength).IsRequired();
        builder.Property(x => x.PayloadJson).IsRequired();
        builder.Property(x => x.LastError).HasMaxLength(RecalcOutboxItem.ErrorMaxLength);

        builder.HasIndex(x => new { x.AvailableAt, x.Id })
            .HasDatabaseName("IX_RecalcOutbox_Pending")
            .IncludeProperties(x => new { x.ClaimedUntil, x.DispatchedAt })
            .HasFilter("[DispatchedAt] IS NULL");
        builder.HasIndex(x => new { x.Kind, x.DedupKey })
            .HasDatabaseName("UX_RecalcOutbox_Dedup")
            .IsUnique()
            .HasFilter("[DispatchedAt] IS NULL AND [ClaimedUntil] IS NULL");
        builder.HasIndex(x => x.DispatchedAt)
            .HasDatabaseName("IX_RecalcOutbox_Dispatched")
            .HasFilter("[DispatchedAt] IS NOT NULL");
    }
}
