using Ecr.Domain.Entities.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="ApprovalEvent"/>, the transition log (<c>BE-11</c>).</summary>
public sealed class ApprovalEventConfiguration : IEntityTypeConfiguration<ApprovalEvent>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovalEvent> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovalEvent", "wf");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.FromStatus).HasConversion<byte>();
        builder.Property(x => x.ToStatus).HasConversion<byte>();
        builder.Property(x => x.Action).HasConversion<byte>();

        // The length is the same as `RejectedReason`/`ReopenReason` of the state: the reason
        // is copied from there without truncation.
        builder.Property(x => x.Reason).HasMaxLength(1000);

        // The same keys and the same delete rule (Restrict, global in
        // `EcrDbContext`) as in `wf.ApprovalState`.
        builder.HasOne<Domain.Entities.Documents.Document>()
               .WithMany()
               .HasForeignKey(x => x.DocumentId)
               .HasConstraintName("FK_ApprEvent_Doc");

        builder.HasOne<Domain.Entities.Configuration.SheetDef>()
               .WithMany()
               .HasForeignKey(x => x.SheetDefId)
               .HasConstraintName("FK_ApprEvent_Sheet");

        // F384: no FK, as for ByUserId - the log outlives what it speaks of.
        builder.Property(x => x.StoodInForUserId);

        // The history is read by document for a period, newest first.
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.At })
               .IsDescending(false, false, true)
               .HasDatabaseName("IX_ApprovalEvent_Document");

        // X6-03: "who approved" in the document list (`DocumentStore`, the `approverDisplayName` subquery) reads for
        // each document on the page its events by `DocumentId` from the newest (`At DESC`) with a selection by
        // `Action` and `ByUserId` and a nested NOT EXISTS over the same document. The index above has the period between
        // `DocumentId` and `At`, so it does not provide the `At` order, and `Action`/`ByUserId` have to be fetched from it
        // from the clustered index for every event. The covering (DocumentId, At DESC) INCLUDE (Action, ByUserId)
        // provides the needed order and the fields without a key lookup.
        builder.HasIndex(x => new { x.DocumentId, x.At })
               .IsDescending(false, true)
               .IncludeProperties(x => new { x.Action, x.ByUserId })
               .HasDatabaseName("IX_ApprovalEvent_DocumentAt");
    }
}
