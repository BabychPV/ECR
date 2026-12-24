using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="WaitingBlockerMonth"/> (<c>ext.WaitingBlockerMonth</c>).</summary>
/// <remarks>Written with the value that names the set (<see cref="WaitingValueStore.RecordSetsSql"/>); the nightly check removes unused sets.</remarks>
public sealed class WaitingBlockerMonthConfiguration : IEntityTypeConfiguration<WaitingBlockerMonth>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<WaitingBlockerMonth> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ToTable("WaitingBlockerMonth", "ext");
        builder.HasKey(x => new { x.BlockersHash, x.SheetDefId, x.CopyKey, x.PeriodKey }).HasName("PK_WaitingBlockerMonth");
        builder.Property(x => x.BlockersHash).HasColumnType("binary(32)");
        builder.Property(x => x.SheetDefId).ValueGeneratedNever();
        builder.Property(x => x.CopyKey).ValueGeneratedNever();
        builder.Property(x => x.PeriodKey).ValueGeneratedNever();
    }
}
