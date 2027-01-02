// src/Ecr.Infrastructure/Persistence/Configurations/GasCompositionConfiguration.cs
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.GasComposition;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Names shared by the tables of the gas composition.</summary>
internal static class GasSchema
{
    /// <summary>Schema of the tables.</summary>
    internal const string Name = "gas";

    /// <summary>Precision of a number, the one registries keep: a move must not round.</summary>
    internal const string Number = "decimal(34,16)";

    /// <summary>System history of a table, in the same schema.</summary>
    /// <param name="builder">Builder.</param>
    /// <param name="table">Table.</param>
    /// <param name="check">Check constraint: name and condition.</param>
    internal static void Temporal<TEntity>(EntityTypeBuilder<TEntity> builder, string table, (string Name, string Sql)? check = null)
        where TEntity : class
    {
        builder.ToTable(table, Name, t =>
        {
            if (check is { } c)
            {
                t.HasCheckConstraint(c.Name, c.Sql);
            }

            t.IsTemporal(tt =>
            {
                tt.UseHistoryTable(table + "History", Name);
                tt.HasPeriodStart(RegistryEntryConfiguration.PeriodStart).HasColumnName(RegistryEntryConfiguration.PeriodStart);
                tt.HasPeriodEnd(RegistryEntryConfiguration.PeriodEnd).HasColumnName(RegistryEntryConfiguration.PeriodEnd);
            });
        });
        RegistryEntryConfiguration.TemporalPeriod(builder);
    }
}

/// <summary>Configuration of <see cref="GasStream"/>.</summary>
public sealed class GasStreamConfiguration : IEntityTypeConfiguration<GasStream>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<GasStream> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        GasSchema.Temporal(builder, "Stream");
        builder.HasKey(x => x.Id).HasName("PK_GasStream");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.Code).HasMaxLength(100).IsRequired();
        builder.Property(x => x.SourceEntryId).HasConversion<int?>();
        builder.Property(x => x.Number).HasMaxLength(200);
        builder.Property(x => x.Name).HasMaxLength(400).IsRequired();
        builder.Property(x => x.HmbDoc).HasMaxLength(400);

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_GasStream_Code");
        builder.HasIndex(x => new { x.Name, x.IsOnshore }).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("UQ_GasStream_Name");
        builder.HasIndex(x => x.SourceEntryId).IsUnique().HasFilter("[SourceEntryId] IS NOT NULL").HasDatabaseName("UQ_GasStream_Source");
    }
}

/// <summary>Configuration of <see cref="GasCase"/>.</summary>
public sealed class GasCaseConfiguration : IEntityTypeConfiguration<GasCase>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<GasCase> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        GasSchema.Temporal(builder, "Case");
        builder.HasKey(x => x.Id).HasName("PK_GasCase");
        builder.Property(x => x.Name).HasMaxLength(400).IsRequired();
        builder.HasIndex(x => new { x.StreamId, x.Name }).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("UQ_GasCase_Name");
        builder.HasOne<GasStream>().WithMany().HasForeignKey(x => x.StreamId).OnDelete(DeleteBehavior.NoAction)
               .HasConstraintName("FK_GasCase_Stream");
    }
}

/// <summary>Configuration of <see cref="GasCompositionVersion"/>.</summary>
public sealed class GasCompositionVersionConfiguration : IEntityTypeConfiguration<GasCompositionVersion>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<GasCompositionVersion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        GasSchema.Temporal(
            builder,
            "CompositionVersion",
            ("CK_GasCompositionVersion_Period", "ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom < ValidTo"));
        builder.HasKey(x => x.Id).HasName("PK_GasCompositionVersion");
        builder.Property(x => x.Code).HasMaxLength(100).IsRequired();
        builder.Property(x => x.SourceEntryId).HasConversion<int?>();
        builder.Property(x => x.ValidFrom).HasColumnType("date");
        builder.Property(x => x.ValidTo).HasColumnType("date");
        builder.Property(x => x.TemperatureC).HasColumnType(GasSchema.Number);
        builder.Property(x => x.DensityOp).HasColumnType(GasSchema.Number);
        builder.Property(x => x.MwHysys).HasColumnType(GasSchema.Number);
        builder.Property(x => x.Z).HasColumnType(GasSchema.Number);
        builder.Property(x => x.RuleParse).HasMaxLength(400);
        builder.Property(x => x.SourceAliases).HasMaxLength(2000);
        // Two people who change the same version: the second is told, not silently written over.
        builder.Property(x => x.Revision).IsConcurrencyToken();

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_GasCompositionVersion_Code");
        builder.HasIndex(x => new { x.CaseId, x.ValidFrom }).IsUnique().HasFilter("[IsDeleted] = 0")
               .HasDatabaseName("UQ_GasCompositionVersion_From");
        builder.HasIndex(x => x.SourceEntryId).IsUnique().HasFilter("[SourceEntryId] IS NOT NULL")
               .HasDatabaseName("UQ_GasCompositionVersion_Source");
        builder.HasOne<GasCase>().WithMany().HasForeignKey(x => x.CaseId).OnDelete(DeleteBehavior.NoAction)
               .HasConstraintName("FK_GasCompositionVersion_Case");
    }
}

/// <summary>Configuration of <see cref="GasCompositionValue"/>.</summary>
public sealed class GasCompositionValueConfiguration : IEntityTypeConfiguration<GasCompositionValue>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<GasCompositionValue> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        GasSchema.Temporal(builder, "CompositionValue");
        builder.HasKey(x => new { x.VersionId, x.ComponentEntryId }).HasName("PK_GasCompositionValue");
        builder.Property(x => x.ComponentEntryId).HasConversion<int>();
        builder.Property(x => x.MolPct).HasColumnType(GasSchema.Number);
        builder.HasIndex(x => x.ComponentEntryId).HasDatabaseName("IX_GasCompositionValue_Component");
        builder.HasOne<GasCompositionVersion>().WithMany().HasForeignKey(x => x.VersionId).OnDelete(DeleteBehavior.NoAction)
               .HasConstraintName("FK_GasCompositionValue_Version");
        builder.HasOne<RegistryEntry>().WithMany().HasForeignKey(x => x.ComponentEntryId).OnDelete(DeleteBehavior.NoAction)
               .HasConstraintName("FK_GasCompositionValue_Component");
    }
}
