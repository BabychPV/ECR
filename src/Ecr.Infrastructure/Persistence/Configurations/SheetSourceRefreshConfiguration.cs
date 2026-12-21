using Ecr.Domain.Entities.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="SheetSourceRefresh"/> (integ-submitted-sheet-receives-pi, DESIGN §3).</summary>
public sealed class SheetSourceRefreshConfiguration : IEntityTypeConfiguration<SheetSourceRefresh>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SheetSourceRefresh> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SheetSourceRefresh", "wf");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.JobId).HasMaxLength(200).IsRequired();
        builder.Property(x => x.Status).HasConversion<byte>();
        builder.Ignore(x => x.IsPending);

        // ⚠ No FK on doc.Document on purpose: the row is the state of a job chain, a history like itg.JobProgress, and it must
        // not block document and project purge (their stores delete FK children explicitly). Document ids are never reused.

        // The approve gate and the merge of repeated requests read "a pending row of the document period" - one seek.
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.Status })
               .HasDatabaseName("IX_SheetSourceRefresh_DocPeriodStatus");
    }
}
