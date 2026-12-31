using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Units;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Configuration of <see cref="Methodology"/>.</summary>
/// <remarks>
/// ⚠ The nine <c>calc.*</c> entities return to the model in Stage 4;
/// this is the `calc` part of <c>Q-027</c>. Before that they were not in the model at all, and
/// the migration did not create a single table of the <c>calc</c> schema.
/// </remarks>
public sealed class MethodologyConfiguration : IEntityTypeConfiguration<Methodology>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Methodology> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Methodology", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Group).HasColumnName("Group").HasMaxLength(64);
        builder.Property(x => x.IsActive).HasDefaultValue(true);

        // D-425: NULL = there is no row activity filter (all existing methodologies).
        builder.Property(x => x.RowActivityFilter).HasColumnName("RowActivityFilter").HasMaxLength(200);

        // ✎ D-565 (PERF-03): "trace intermediate steps", DEFAULT 0: existing methodologies do not write steps.
        // ⛔ `ValueGeneratedNever`, as in `IsPerSubstance`: otherwise EF would treat `false` (the CLR default) as
        // "not set" and substitute the schema DEFAULT on INSERT.
        builder.Property(x => x.TraceSteps).HasDefaultValue(false, "DF_Methodology_TraceSteps").ValueGeneratedNever();

        // ⚠ The default is in the DATABASE, not in the model: the existing rows
        // of the corpus are 44 `ECW_C**` methodologies, and all of them are DataDriven. The
        // default is deliberately not declared in the model, otherwise EF would skip the
        // property on insert exactly when it is zero.
        builder.Property(x => x.Kind).HasColumnName("Kind");

        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Methodology");
    }
}

/// <summary>Configuration of <see cref="MethodologyImport"/>, the visibility of foreign formulas.</summary>
public sealed class MethodologyImportConfiguration : IEntityTypeConfiguration<MethodologyImport>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyImport> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyImport", "calc");
        builder.HasKey(x => x.Id);

        // The same import declared twice adds nothing, but would double
        // the candidates when resolving `!Name` and make an unambiguous reference
        // "ambiguous".
        builder.HasIndex(x => new { x.MethodologyVersionId, x.ImportedMethodologyId })
               .IsUnique().HasDatabaseName("UQ_MethodologyImport");

        // ⚠ Both sides are Restrict, globally, like everything in this model
        // (`EcrDbContext.OnModelCreating`). It is especially appropriate here for
        // FK_MI_Imported: deleting a library referenced by 265 expressions of the
        // corpus must run into an error rather than quietly take with it the visibility
        // of its formulas.
        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MI_Version");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.ImportedMethodologyId)
               .HasConstraintName("FK_MI_Imported");
    }
}

/// <summary>Configuration of <see cref="MethodologyDependency"/>, the edges of the methodology graph.</summary>
public sealed class MethodologyDependencyConfiguration : IEntityTypeConfiguration<MethodologyDependency>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyDependency> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyDependency", "calc", t => t.HasCheckConstraint(
            "CK_MD_NoSelfLoop", "FromMethodologyId <> ToMethodologyId"));

        builder.HasKey(x => x.Id);

        builder.HasIndex(x => new { x.FromMethodologyId, x.ToMethodologyId })
               .IsUnique().HasDatabaseName("UQ_MethodologyDependency");

        // ⚠ Both sides are Restrict (globally, `EcrDbContext.OnModelCreating`):
        // an edge is knowledge about the recalculation order. A cascading delete would silently
        // make the order incomplete, and an incomplete order gives last year's number without
        // any error in the log.
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.FromMethodologyId)
               .HasConstraintName("FK_MD_From");
        builder.HasOne<Methodology>().WithMany().HasForeignKey(x => x.ToMethodologyId)
               .HasConstraintName("FK_MD_To");
    }
}

/// <summary>Configuration of <see cref="MethodologyVersion"/>.</summary>
public sealed class MethodologyVersionConfiguration : IEntityTypeConfiguration<MethodologyVersion>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyVersion> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyVersion", "calc", t =>
        {
            // ⚠ `CK_MV_FourEyes` (author ≠ publisher, D-40) was dropped by the migration
            // `D440DropFourEyes`: four eyes were cancelled (D-440), and publishing
            // is distributed by roles only (`Calculation.Publish`).

            // A published version without an effective date, a publication time or
            // a reason is a state that can be neither explained nor reproduced.
            t.HasCheckConstraint(
                "CK_MV_Published",
                "Status <> 1 OR (PublishedAt IS NOT NULL AND EffectiveFrom IS NOT NULL "
                + "AND ChangeReason IS NOT NULL)");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Version).HasMaxLength(20).IsRequired();
        builder.Property(x => x.Level).HasColumnName("Level");
        builder.Property(x => x.NumericMode).HasDefaultValue(Domain.Enums.NumericMode.Legacy);
        builder.Property(x => x.CalendarMode).HasDefaultValue(Domain.Enums.CalendarMode.Actual);
        // ⛔ `ValueGeneratedNever`: the value is ALWAYS sent from code, and
        // the DEFAULT remains only for inserts bypassing EF. Without this EF (20601)
        // treated `Off` (= 0, the CLR default) as "not set" and on INSERT
        // silently substituted the schema DEFAULT (`ErrorsOnly`): a version with `Off`,
        // in particular a clone (`CloneAsDraft`), became `ErrorsOnly` in the database.
        // The entity constructor sets the value explicitly, so the code does not
        // rely on the schema DEFAULT.
        builder.Property(x => x.TraceLevel).HasDefaultValue(Domain.Enums.TraceLevel.ErrorsOnly).ValueGeneratedNever();
        builder.Property(x => x.EffectiveFrom).HasColumnType("date");
        builder.Property(x => x.ChangeReason).HasMaxLength(1000);
        builder.Property(x => x.ContentHash).HasColumnType("varbinary(32)");

        // MS01: the version engine and the script text. Additions only: existing rows stay `Formulas`.
        // ⛔ `ValueGeneratedNever`, as in `TraceLevel`: EF would treat `Formulas` (= 0, the CLR default) as
        // "not set" and would substitute the schema DEFAULT.
        builder.Property(x => x.Engine)
               .HasColumnType("tinyint")
               .HasDefaultValue(Domain.Enums.MethodologyEngine.Formulas)
               .ValueGeneratedNever();
        builder.Property(x => x.ScriptText).HasColumnType("nvarchar(max)");

        // ⛔ Concurrency token (F13): the `expectedHash` check in the handler is "read, then write", so two editors with
        // the same read hash both passed it, and the second silently overwrote the first. With the token the UPDATE goes with
        // `WHERE ScriptHash = <read>` (for a still empty one, `IS NULL`): the second gets a 409 from the unit of work.
        builder.Property(x => x.ScriptHash).HasColumnType("varbinary(32)").IsConcurrencyToken();
        builder.Property(x => x.UnrecognizedCondition).HasMaxLength(MethodologyRule.MaxConditionTextLength);

        // ⛔ Concurrency token (F13a): the "Save versus Publish" race. Publishing writes `Status` but not `ScriptHash`, so
        // the save's `UPDATE ... WHERE ScriptHash = <read>`, which waited for its lock, passed even after the publish
        // commit: the text of the published version diverged from the materialized one. With `Status` in the `WHERE`, saving a draft
        // that was published in the meantime gets a 409 from the unit of work, and so does a publication that compiled stale text.
        builder.Property(x => x.Status).IsConcurrencyToken();
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)").IsRequired();
        builder.Property(x => x.PublishedAt).HasColumnType("datetime2(3)");

        builder.HasIndex(x => new { x.MethodologyId, x.Version })
               .IsUnique().HasDatabaseName("UQ_MethodologyVersion");

        // ⛔ Audit L7-08 (FR-13.3): two PUBLISHED versions of one methodology from the same date
        // make `VersionOn` ambiguous. The "date is taken" check lives only in the aggregate's memory
        // (`Methodology.PublishVersion`), so two parallel publications of two drafts on the same
        // date both passed it. The `Status = 1` filter leaves Deprecated and drafts (which have no date
        // yet) outside the restriction. The violation is mapped to `ECR-CALC-0409` (409).
        builder.HasIndex(x => new { x.MethodologyId, x.EffectiveFrom })
               .IsUnique().HasDatabaseName("UQ_MV_Effective")
               .HasFilter("[Status] = 1");

        // .WithMany(m => m.Versions) is mandatory: otherwise Methodology.Versions
        // becomes a second relationship and drags in the shadow column MethodologyId1.
        builder.HasOne<Methodology>().WithMany(m => m.Versions)
               .HasForeignKey(x => x.MethodologyId)
               .HasConstraintName("FK_MV_Methodology");
    }
}

/// <summary>Configuration of <see cref="MethodologyFormula"/>.</summary>
public sealed class MethodologyFormulaConfiguration : IEntityTypeConfiguration<MethodologyFormula>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyFormula> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ⛔ A result unit is incompatible with a text result, and keeping this
        // only in the domain was not enough: methodology rows are also put in by the corpus importer,
        // which goes to the database with a bulk insert bypassing entities.
        builder.ToTable("MethodologyFormula", "calc", t => t.HasCheckConstraint(
            "CK_MF_TextHasNoUnit", "ResultType = 0 OR OutputUnitId IS NULL"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        // ✎ AN-5: 2000 → 4000. Real Thermaloxidizer formulas (`HSE_TO_AGR_*_MolecularWeight`) have
        // 2409 characters, and the methodology import ran into `formulaTooLong`.
        builder.Property(x => x.Expression).HasMaxLength(MethodologyFormula.MaxExpressionLength).IsRequired();

        // ⚠ No length limit and no `IsRequired`: this is the `FInfo_Arguments` of the current
        // system as is, and it has lists of dozens of names (38 tokens
        // in just two `Flert` formulas). Truncating the list on import would mean
        // declaring some of the arguments undefined, i.e. creating exactly the
        // error this column is meant to catch.
        builder.Property(x => x.ArgumentsCsv);
        builder.Property(x => x.EvaluationOrder).HasDefaultValue(0);
        builder.Property(x => x.ResultType).HasColumnName("ResultType");

        // HSE301 F6 (D-175, D-176): DEFAULT = the behaviour before the columns: existing
        // formulas are calculated per substance and show no intermediate values.
        // `ValueGeneratedNever`: the value is always sent from code, the DEFAULT
        // remains for existing rows and inserts bypassing EF.
        builder.Property(x => x.Scope)
               .HasDefaultValue(Domain.Enums.MethodologyFormulaScope.Substance, "DF_MF_Scope")
               .ValueGeneratedNever();
        builder.Property(x => x.IsVisible).HasDefaultValue(false, "DF_MF_Visible").ValueGeneratedNever();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyFormula");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MF_Version");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.OutputUnitId)
               .HasConstraintName("FK_MF_Unit");
    }
}

/// <summary>
/// Configuration of <see cref="MethodologyTestCaseEntity"/>, the methodology tests.
/// </summary>
/// <remarks>
/// ⚠ The table was added after `P-08`: FR-13.7 referred to it directly, but it
/// was not in the schema. The shape repeats verbatim the one described in the problem, so that
/// the human's decision did not have to be rewritten.
/// </remarks>
public sealed class MethodologyTestCaseConfiguration : IEntityTypeConfiguration<MethodologyTestCaseEntity>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyTestCaseEntity> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("TestCase", "calc", t => t.HasCheckConstraint(
            "CK_TC_Tolerance", "Tolerance >= 0"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.InputJson).IsRequired();
        builder.Property(x => x.ExpectedJson).IsRequired();
        builder.Property(x => x.Tolerance).HasColumnType("decimal(34,16)").HasDefaultValue(0m);

        // ⚠ Uniqueness is within a VERSION, not a methodology: a test belongs
        // to a specific version, and a version clone is allowed to change the expected number.
        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique()
               .HasDatabaseName("UQ_TestCase");

        // ⛔ `Restrict`: **the golden set outlives the version it was
        // checked against** (`H-2`). There used to be `Cascade` with the explanation "a test without a
        // version means nothing", and after directive No. 05 this stopped being
        // true. The set is no longer "tests written by the draft author": it is an
        // **export from the current system**, a real row and the number the current
        // CLR gave (`B19` §3). Such a case does not belong to a version, it is an invariant
        // that every following version must reproduce.
        //
        // ⚠ The behaviour does **not change** because of this line, and that is the most important thing about
        // it. `EcrDbContext.OnModelCreating` after all configurations
        // walks through all foreign keys and sets `Restrict` on each, so
        // `Cascade` never took effect here. So the line was not a behaviour bug,
        // but **an untruth in the source**: whoever read it believed that the tests
        // disappear together with the version. The `DeleteBehaviorTests` guard no longer
        // lets anyone declare behaviour here that will not happen.
        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_TC_Version")
               .OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Configuration of <see cref="MethodologyConstant"/>, the context coefficients.</summary>
public sealed class MethodologyConstantConfiguration : IEntityTypeConfiguration<MethodologyConstant>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyConstant> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyConstant", "calc", t =>
        {
            // ⛔ A strict `<`: the bound is EXCLUSIVE (`[ValidFrom, ValidTo)`, step I.10).
            // Equal bounds would give a constant valid for zero days, and the resolver
            // would silently take the neighbouring one.
            t.HasCheckConstraint(
                "CK_MC_Period", "ValidFrom IS NULL OR ValidTo IS NULL OR ValidFrom < ValidTo");

            // ⛔ The list of states is deliberately INCOMPLETE: `Kind = 0` with `Value IS NULL`
            // is allowed. This is a row the import could not parse
            // (`n_ECW_C11_13_ = '-'`, `k22_HSE30X_Int_FG_ = ''`), and it must
            // survive until publication so that a person makes a decision. Forbidding
            // it here would mean either letting a silent zero in or breaking the import
            // of 6507 constants over three defective rows.
            //
            // ⚠ Text has no unit and no label: the dimension is a property of the number.
            t.HasCheckConstraint(
                "CK_MC_Kind",
                "(Kind = 0 AND UnitId IS NOT NULL AND (Value IS NOT NULL OR TextValue IS NOT NULL)) "
                + "OR (Kind <> 0 AND Value IS NULL AND UnitId IS NULL AND TextValue IS NOT NULL)");
        });

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Category).HasMaxLength(64);
        builder.Property(x => x.Kind).HasColumnName("Kind");
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");

        // 400 is the same limit as in `calc.CalculationInput.ValueString`: in the
        // corpus the longest non-numeric value is `'LPG - SUG' (Cyrillic transliterated)`.
        builder.Property(x => x.TextValue).HasMaxLength(400);
        builder.Property(x => x.ValidFrom).HasColumnType("date");
        builder.Property(x => x.ValidTo).HasColumnType("date");
        builder.Property(x => x.SubstanceEntryId).HasConversion<int?>();
        builder.Property(x => x.Source).HasColumnName("Source").HasMaxLength(400);

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MC_Version");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_MC_Unit");
        builder.HasOne<RegistryEntry>().WithMany().HasForeignKey(x => x.SubstanceEntryId)
               .HasConstraintName("FK_MC_Substance");

        // ⛔ Q-222: it was in 02a-db-schema.md (UQ_MethodologyConstant) but never
        // made it into this configuration; without it the same constant code could
        // repeat twice in the same methodology version. The schema normalizes
        // Category/ValidFrom via ISNULL(...) right in the UNIQUE; SQL Server does not
        // allow expressions in a UNIQUE CONSTRAINT directly, so here we have computed
        // shadow columns (not a domain property: the normalization exists only for
        // uniqueness, ValidFrom/Category stay nullable in the model).
        // ⚠ CONVERT(date, '19000101', 112), not CAST('1900-01-01' AS date).
        // Verified by a real migration application run: SQL Server
        // considers EVEN a bare CAST of a string literal to date non-deterministic,
        // ("cannot be persisted because the column is non-deterministic") —
        // because the string format theoretically depends on the session DATEFORMAT/language,
        // even when the string itself ('1900-01-01') is unambiguous to a human. Style
        // 112 (ISO, yyyyMMdd) is one of the documented deterministic and
        // language-independent CONVERT styles, confirmed by a real application.
        // ⚠ IsRequired() is mandatory: without it EF considers CategoryNorm
        // potentially NULL and itself adds WHERE [CategoryNorm] IS NOT NULL to
        // the unique index, while SQL Server forbids a filter on a
        // COMPUTED column altogether ("Rewrite the filter expression so
        // that it does not include this column"), verified by a real
        // migration application. The value itself is indeed never NULL:
        // ISNULL(...) always returns either Category or an empty string.
        builder.Property<string>("CategoryNorm")
               .HasComputedColumnSql("ISNULL([Category], N'')", stored: true)
               .IsRequired();
        builder.Property<DateOnly>("ValidFromNorm")
               .HasComputedColumnSql("ISNULL([ValidFrom], CONVERT(date, '19000101', 112))", stored: true);
        builder.HasIndex("MethodologyVersionId", "Code", "CategoryNorm", "ValidFromNorm")
               .IsUnique()
               .HasDatabaseName("UQ_MethodologyConstant");
    }
}

/// <summary>Configuration of <see cref="MethodologyCategory"/>, the list of constant categories of a version.</summary>
public sealed class MethodologyCategoryConfiguration : IEntityTypeConfiguration<MethodologyCategory>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyCategory> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyCategory", "calc");
        builder.HasKey(x => x.Id);

        // ⚠ The same limit as in `calc.MethodologyConstant.Category`: a category from the list must fit there.
        builder.Property(x => x.Code).HasMaxLength(MethodologyCategory.MaxCodeLength).IsRequired();
        builder.Property(x => x.Description).HasMaxLength(MethodologyCategory.MaxDescriptionLength);

        // ⛔ Uniqueness within a version by the database collation (case-insensitive): `Diesel_2754` and `diesel_2754`
        // in one version are a trap (the resolver compares case-sensitively), and the list does not allow it.
        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyCategory");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MCat_Version");
    }
}

/// <summary>Configuration of <see cref="MethodologySubstance"/>.</summary>
public sealed class MethodologySubstanceConfiguration : IEntityTypeConfiguration<MethodologySubstance>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologySubstance> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologySubstance", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.SubstanceEntryId).HasConversion<int>();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.SubstanceEntryId })
               .IsUnique().HasDatabaseName("UQ_MethodologySubstance");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MS_Version");
        builder.HasOne<RegistryEntry>().WithMany().HasForeignKey(x => x.SubstanceEntryId)
               .HasConstraintName("FK_MS_Substance");
    }
}

/// <summary>Configuration of <see cref="MethodologyOutput"/>.</summary>
public sealed class MethodologyOutputConfiguration : IEntityTypeConfiguration<MethodologyOutput>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyOutput> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyOutput", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();

        // HSE301 F6 (D-176): DEFAULT 1: existing outputs are written per substance.
        // ⛔ `ValueGeneratedNever`, as in `TraceLevel`: otherwise EF would treat `false` (the CLR default)
        // as "not set" and substitute the schema DEFAULT on INSERT, i.e.
        // a Row output would silently become per-substance again.
        builder.Property(x => x.IsPerSubstance).HasDefaultValue(true, "DF_MO_PerSub").ValueGeneratedNever();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyOutput");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MO_Version");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_MO_Unit");
    }
}

/// <summary>Configuration of <see cref="MethodologyReadTable"/>, the tables read by the version script (MS01).</summary>
public sealed class MethodologyReadTableConfiguration : IEntityTypeConfiguration<MethodologyReadTable>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyReadTable> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyReadTable", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.TableCode).HasMaxLength(128).IsRequired();

        builder.HasIndex(x => new { x.MethodologyVersionId, x.TableCode })
               .IsUnique().HasDatabaseName("UQ_MethodologyReadTable");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MRT_Version");
    }
}

/// <summary>Configuration of <see cref="MethodologyReadField"/>, the fields of the own table read by the version script (D-568).</summary>
public sealed class MethodologyReadFieldConfiguration : IEntityTypeConfiguration<MethodologyReadField>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyReadField> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyReadField", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.FieldCode).HasMaxLength(MethodologyReadField.MaxFieldCodeLength).IsRequired();
        builder.Property(x => x.IsConditional);
        builder.Property(x => x.Guard);

        builder.HasIndex(x => new { x.MethodologyVersionId, x.FieldCode })
               .IsUnique().HasDatabaseName("UQ_MethodologyReadField");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MRF_Version");
    }
}

/// <summary>Configuration of <see cref="MethodologyRule"/>, bindings by rules (FR-13.3).</summary>
public sealed class MethodologyRuleConfiguration : IEntityTypeConfiguration<MethodologyRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyRule", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.Property(x => x.MatchJson).IsRequired();
        builder.Property(x => x.Priority).HasDefaultValue(100);
        builder.Property(x => x.IsActive).HasDefaultValue(true);

        // ✎ integ-ms-script-rules: rules derived from the script's `where` condition (MethodologyRule.Derived).
        builder.Property(x => x.IsDerived).HasDefaultValue(false);
        builder.Property(x => x.ConditionText).HasMaxLength(MethodologyRule.MaxConditionTextLength);
        builder.Ignore(x => x.DisplayCode);

        builder.HasIndex(x => new { x.MethodologyVersionId, x.Code })
               .IsUnique().HasDatabaseName("UQ_MethodologyRule");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MR_Version");
    }
}

/// <summary>
/// Configuration of <see cref="MethodologyCategoryRule"/>, the constant category rules of a version
/// (L-2, B13 schema <c>calc.CategoryRule</c>).
/// </summary>
public sealed class MethodologyCategoryRuleConfiguration : IEntityTypeConfiguration<MethodologyCategoryRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyCategoryRule> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CategoryRule", "calc");
        builder.HasKey(x => x.Id);
        // AN-80: the same limit as in `ExpressionLengthGuard` and `MethodologyCategoryRule.Normalize` (4000).
        builder.Property(x => x.Expression).IsRequired().HasMaxLength(MethodologyFormula.MaxExpressionLength);
        builder.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.UpdatedAt).HasColumnType("datetime2(3)");

        // ⛔ One rule per version (B13): the specification does not know rules per step or per constant group.
        builder.HasIndex(x => x.MethodologyVersionId)
               .IsUnique().HasDatabaseName("UQ_CategoryRule_Version");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_CR_Version");
    }
}

/// <summary>
/// Configuration of <see cref="MethodologyRequiredInput"/>, the required input
/// columns (the "required methodology input columns" directive, a gate before
/// saving).
/// </summary>
public sealed class MethodologyRequiredInputConfiguration
    : IEntityTypeConfiguration<MethodologyRequiredInput>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<MethodologyRequiredInput> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("MethodologyRequiredInput", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Severity)
               .HasColumnName("Severity")
               .HasDefaultValue(Domain.Enums.RequiredInputSeverity.Block);

        // ⚠ The same way of mapping a NULLABLE LocalizedText as
        // `Document.NameL10n` (`DocumentConfiguration`): the typical convention
        // `LocalizedTextMapping.LocalizedText(...)` is designed for a REQUIRED
        // field and adds `IsRequired()`, while here null is a legal state ("the default
        // template is enough", the directive's ASK).
        builder.Property(x => x.HintL10n)
               .HasConversion(
                   v => v == null ? null : v.ToJson(),
                   v => v == null ? null : Domain.ValueObjects.LocalizedText.FromJson(v))
               .HasColumnType("nvarchar(max)");

        // ⛔ Uniqueness is not a general-purpose "the column is required" (that axis is
        // `ColumnDef.IsRequired`), but "this column is an input of EXACTLY THIS version", and
        // repeating the pair twice would mean two contradictory records about the same
        // fact (for example, Block and Warn on the same column at once).
        builder.HasIndex(x => new { x.MethodologyVersionId, x.ColumnDefId })
               .IsUnique().HasDatabaseName("UQ_MethodologyRequiredInput");

        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_MRI_Version");
        builder.HasOne<ColumnDef>().WithMany().HasForeignKey(x => x.ColumnDefId)
               .HasConstraintName("FK_MRI_Column");
    }
}

/// <summary>Configuration of <see cref="CalculationRun"/>.</summary>
public sealed class CalculationRunConfiguration : IEntityTypeConfiguration<CalculationRun>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationRun> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationRun", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Status).HasMaxLength(32).IsRequired();
        builder.Property(x => x.StartedAt).HasColumnType("datetime2(3)").IsRequired();
        builder.Property(x => x.FinishedAt).HasColumnType("datetime2(3)");
        builder.Property(x => x.ErrorMessage).HasMaxLength(2000);

        // RK04 (D-158): the moment of the reference data snapshot; NULL is a run before the migration.
        builder.Property(x => x.RegistryAsOfUtc).HasColumnType("datetime2(3)");

        // N2-03 (AN-80): the moment of the number inputs when the run carried over the results of an older run; NULL is the start.
        builder.Property(x => x.InputsAsOfUtc).HasColumnType("datetime2(3)");

        // fx-registry-use-complete: since when the month stands calculated in full (NULL - unknown, FullCalculation).
        builder.Property(x => x.FullAsOfUtc).HasColumnType("datetime2(3)");

        // ✎ PERF-01 (D-564a, review H2): the cell log boundary at the moment the run finishes (no clocks).
        builder.Property(x => x.CellChangeWatermark);

        // ✎ W15z M7 (review b11 No. 3): the committed cell log boundary at the run start (number inputs), no clocks.
        builder.Property(x => x.InputsCellChangeWatermark);

        // ✎ P-1123-20: the state of the sources the run saw (fingerprints per document × source period), JSON.
        builder.Property(x => x.SourceStateJson).HasColumnType("nvarchar(max)");

        // S1: the run whose numbers this run reproduced unchanged (NULL - this run itself; older rows - NULL).
        builder.Property(x => x.NumbersChangedRunId);

        // ⛔ A unique FILTERED index is the same technique that already holds
        // the "current slice" in `UX_ReportSnapshot_Current`. Until then the invariant
        // "the current run per scope is at most one" was held by NOTHING:
        // neither locking, nor `rowversion`, nor an index. `SwitchCurrentRunAsync`
        // removes currency from old runs by the SNAPSHOT read at the
        // start of its own transaction, so two simultaneous run completions
        // of the same project and period do not see each other and both commit.
        //
        // ⚠ The error did not crash but lied: `ReadCurrentAsync` collects
        // the results with an `EXISTS (… Status = 'Current')` subquery and with two
        // current runs returns their UNION: every document number
        // twice, under two different methodology versions. The report
        // is built anyway and throws nothing.
        //
        // ⚠ The scope is a TRIPLE "project × period × document", not a pair "project
        // × period": recalculations of different periods run in parallel, and each
        // has its own current run. `PeriodKey IS NULL` (an annual run) and
        // `DocumentId IS NULL` (a whole-project run, the third wave of UX-PASS R4,
        // "CalculationRun hides the results of neighbouring documents") are also separate
        // scopes, and SQL Server gives this for free: in a unique index NULL
        // equals NULL.
        //
        // ⚠ A filter on `Status`, not an index over the whole table: millions of
        // runs that lost currency accumulate, and they must
        // coexist with the current one (ZBR-1, "nothing is overwritten").
        // ✎ integ-calc-subject: the fourth axis is the calculation subject (ProjectId NULL). Without it the runs of two subjects of the same
        // period (NULL, P, NULL) would compete for one currency.
        builder.HasIndex(x => new { x.ProjectId, x.PeriodKey, x.DocumentId, x.CalcSubjectId })
               .IsUnique()
               .HasFilter("[Status] = 'Current'")
               .HasDatabaseName("UX_CalculationRun_Current");

        // Measurement 2026-10-01 (1.5 million runs): `ReportSnapshotStaleness` does an EXISTS by
        // `ProjectId` + `FinishedAt > BuiltAt`; FK_CR_Project had no index: 21 thousand reads
        // and 18 s on every calculation completion, with the index 120 reads / 5 ms.
        builder.HasIndex(x => new { x.ProjectId, x.FinishedAt }, "IX_CalculationRun_Project_FinishedAt")
               .IncludeProperties(x => new { x.PeriodKey, x.Status, x.ErrorMessage });

        // F423: the runs of one month of a document (or of its whole project) in any state. UX_CalculationRun_Current has the same key, but only the current
        // ones; "has a run started since this change" asks for the others too and read every run ever made (StaleFormulaRegistries.NoRunSince).
        builder.HasIndex(x => new { x.ProjectId, x.PeriodKey, x.DocumentId }, "IX_CalculationRun_Month")
               .IncludeProperties(x => new { x.Status, x.StartedAt });

        // Q1-04: the abandoned run sweeper (`AbandonedWorkSweeper.CloseCalculationRunsAsync`) every minute
        // reads `Status = 'Running' AND StartedAt < @bound ORDER BY StartedAt`. None of the indexes above serves this
        // (the first one's filter is `Current`, the second starts with `ProjectId`), so every minute the query
        // scanned the whole `calc.CalculationRun` (millions of runs). A filtered index on `Running` has rows only
        // for runs going right now (a handful), so the query is a seek over a few rows.
        // The included columns say whose month a run is of: a mark and a saved binding ask that of each (OutOfDateMarks, BindingMonthStore, JournalOrder).
        builder.HasIndex(x => x.StartedAt, "IX_CalculationRun_Running")
               .IncludeProperties(x => new { x.ProjectId, x.PeriodKey, x.DocumentId })
               .HasFilter("[Status] = 'Running'");

        // I05: the current runs of one month, asked by every list of documents (StaleResultsMapCache.RunPartAsync). The key of
        // UX_CalculationRun_Current begins with the project, so the runs of all months were read. The rest of that key is here too: the server may take
        // this index for the run of one document, and without it looks up every run of the month.
        builder.HasIndex(x => new { x.PeriodKey, x.ProjectId, x.DocumentId, x.CalcSubjectId }, "IX_CalculationRun_CurrentMonth")
               .IncludeProperties(x => x.FinishedAt)
               .HasFilter("[Status] = 'Current'");

        builder.HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId)
               .HasConstraintName("FK_CR_Project");

        // ✎ integ-calc-subject (DESIGN-pi-composition-methodology §4): a run belongs to exactly one owner: a project
        // (document runs, as before) OR a calculation subject without a document.
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_CalculationRun_Owner",
            "([ProjectId] IS NOT NULL AND [CalcSubjectId] IS NULL) OR ([ProjectId] IS NULL AND [CalcSubjectId] IS NOT NULL)"));
        builder.HasOne<CalcSubject>().WithMany().HasForeignKey(x => x.CalcSubjectId)
               .OnDelete(DeleteBehavior.Restrict).HasConstraintName("FK_CR_CalcSubject");
        builder.HasIndex(x => new { x.CalcSubjectId, x.PeriodKey }, "IX_CalculationRun_CalcSubject")
               .HasFilter("[CalcSubjectId] IS NOT NULL");
    }
}

/// <summary>Configuration of <see cref="CalculationIssue"/> (AN-69): only the current calculation problems.</summary>
public sealed class CalculationIssueConfiguration : IEntityTypeConfiguration<CalculationIssue>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationIssue> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationIssue", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.RowKey).HasMaxLength(CalculationIssue.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.Kind).HasMaxLength(32).IsRequired();
        builder.Property(x => x.DetectedAt).HasColumnType("datetime2(3)").IsRequired();

        // B66: StepError details (the first failed step and the code) and counts (row steps / filtered-out RowInactive rows).
        builder.Property(x => x.StepCode).HasMaxLength(CalculationIssue.MaxStepCodeLength);
        builder.Property(x => x.ErrorCode).HasMaxLength(CalculationIssue.MaxErrorCodeLength);

        // ✎ fx-calc-subject-followups AC-7: rejected rows of a calculation subject have no document and table, the owner is
        // CalcSubjectId, exactly one (like CK_CRes_Owner). Without an FK to the subject: it is held by the run (FK_CIssue_Run → FK_CR_CalcSubject).
        builder.Property(x => x.Reason).HasMaxLength(CalculationIssue.MaxReasonLength);
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_CIssue_Owner",
            "([DocumentId] IS NOT NULL AND [TableDefId] IS NOT NULL AND [CalcSubjectId] IS NULL) "
            + "OR ([DocumentId] IS NULL AND [TableDefId] IS NULL AND [CalcSubjectId] IS NOT NULL)"));
        builder.HasIndex(x => new { x.CalcSubjectId, x.PeriodKey })
               .HasDatabaseName("IX_CalculationIssue_Subject")
               .HasFilter("[CalcSubjectId] IS NOT NULL");

        // Sheet reading and pass replacement go by one address: document × period × table × copy.
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.TableDefId, x.SheetCopyId })
               .HasDatabaseName("IX_CalculationIssue_Address");

        // ✎ P-1124 (calc.CalculationIssue orphans): a problem does not outlive its run. Until then there was no FK, and the run deletion paths
        // (D-560/D-575 via SupersededResultsPurger, the nightly job, document deletion, a job's "extra" run)
        // forgot the table: 323 orphans on a live copy. An FK (NO ACTION, like FK_CRes_Run/FK_CStep_Run/FK_CIn_Run; cascade
        // is forbidden by FR-7.6, the DeleteBehaviorTests guard) makes an orphan impossible: a path that forgot the problems fails with 547
        // instead of littering. The deletion is `CalculationIssueRunCleanup` before the run row. Problems that the pass did NOT recalculate
        // (carried-over sheets) move to the new run in the switch transaction (`CalculationIssueStore.CarryOverAsync`),
        // so only the dead ones disappear with the old run. The index serves the FK check, deletion and carry-over (a seek, not a scan).
        builder.HasIndex(x => x.CalculationRunId).HasDatabaseName("IX_CalculationIssue_Run");
        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CIssue_Run");
    }
}

/// <summary>✎ R3 F2 (AC-8, AC-9): <see cref="CalculationRowStatus"/> — row × methodology outcome of a run.</summary>
public sealed class CalculationRowStatusConfiguration : IEntityTypeConfiguration<CalculationRowStatus>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationRowStatus> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationRowStatus", "calc");

        // Clustered by run: writes append one run, readers (inspector, export, rpt) seek the current run of a document
        // period and then the instance; carry-over and cleanup go by run as well.
        builder.HasKey(x => new { x.CalculationRunId, x.TableInstanceId, x.RowKey, x.MethodologyId })
               .HasName("PK_CalculationRowStatus");
        builder.Property(x => x.RowKey).HasMaxLength(CalculationRowStatus.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.Reason).HasConversion<byte>().IsRequired();

        // Lifecycle of calc.CalculationIssue (FK NO ACTION, FR-7.6): removed with the run by CalculationIssueRunCleanup.
        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CRowStatus_Run");
    }
}

/// <summary>✎ C-1 / D-475: configuration of <see cref="FormulaError"/>, the current state of formula errors (no partitions, no FK).</summary>
public sealed class FormulaErrorConfiguration : IEntityTypeConfiguration<FormulaError>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<FormulaError> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("FormulaError", "calc", t =>
            t.HasCheckConstraint("CK_FormulaError_Kind", "Kind IN (N'Error', N'Blocked')"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.RowKey).HasMaxLength(FormulaError.MaxRowKeyLength).IsRequired();
        builder.Property(x => x.SourceRowKey).HasMaxLength(FormulaError.MaxRowKeyLength);
        builder.Property(x => x.Kind).HasMaxLength(16).IsRequired();
        builder.Property(x => x.ErrorCode).HasMaxLength(FormulaError.MaxErrorCodeLength).IsRequired();
        builder.Property(x => x.InputsJson).HasMaxLength(FormulaError.MaxInputsLength);
        builder.Property(x => x.Since).HasColumnType("datetime2(3)").IsRequired();

        // One state per cell; lookup and replacement are by cell address.
        builder.HasIndex(x => new { x.PeriodKey, x.TableRowId, x.ColumnDefId })
               .IsUnique()
               .HasDatabaseName("UX_FormulaError_Cell");

        // EXISTS in the instance query (RowStore) and slice reading are by instance.
        builder.HasIndex(x => new { x.PeriodKey, x.TableInstanceId })
               .HasDatabaseName("IX_FormulaError_Instance");

        // The problems panel and "Check" are document × period × copy.
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.SheetCopyId })
               .HasDatabaseName("IX_FormulaError_Document");
    }
}

/// <summary>Configuration of <see cref="CalculationResult"/>, a partitioned table.</summary>
/// <remarks>
/// ⚠ The key is composed of <c>PeriodKey</c> and <c>Id</c>: the partition function
/// requires the partitioning key to be part of the clustered index. EF does not express the partition
/// scheme; it is created by a script (`D-66`), and the model stays
/// consistent in the shape of the key.
/// </remarks>
public sealed class CalculationResultConfiguration : IEntityTypeConfiguration<CalculationResult>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationResult> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // ✎ integ-calc-subject (DESIGN-pi-composition-methodology §4.2, human 09.12 Q4): the result owner is a document OR
        // a calculation subject, exactly one. Without an FK to the subject: it is held by the run (FK_CRes_Run → FK_CR_CalcSubject), and an FK check
        // on a partitioned table with millions of rows would cost a scan on every subject deletion.
        builder.ToTable("CalculationResult", "calc", t => t.HasCheckConstraint(
            "CK_CRes_Owner",
            "([DocumentId] IS NOT NULL AND [CalcSubjectId] IS NULL) OR ([DocumentId] IS NULL AND [CalcSubjectId] IS NOT NULL)"));
        builder.HasKey(x => new { x.PeriodKey, x.Id }).HasName("PK_CalculationResult");

        // Id is taken from a SEQUENCE, not an IDENTITY: the value is needed BEFORE
        // the insert, to load the results and the trace in one pass
        // SqlBulkCopy.
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.SourceRowKey).HasMaxLength(100);
        builder.Property(x => x.OutputCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");
        builder.Property(x => x.SubstanceEntryId).HasConversion<int?>();

        // HSE301 F6 (D-175): DEFAULT 0 = Output: existing rows remain outputs.
        builder.Property(x => x.Kind)
               .HasDefaultValue(Domain.Enums.CalculationResultKind.Output, "DF_CRes_Kind")
               .ValueGeneratedNever();

        builder.HasIndex(x => new { x.PeriodKey, x.DocumentId, x.MethodologyVersionId, x.OutputCode })
               .HasDatabaseName("IX_CalculationResult_Lookup")
               .IncludeProperties(x => new { x.Value, x.UnitId, x.SubstanceEntryId, x.SourceRowKey });

        // ⛔ HSE301 U1 (audit C6 item 3): an index for FK_CRes_Unit. Without it both
        // the key check on unit deletion and "where used"
        // (UnitStore: CalculationResults.AnyAsync(UnitId == …)) scan the whole
        // table: millions of rows per year. The migration U1UnitForeignKeys creates
        // it with raw SQL (ONLINE only on Enterprise/Azure, aligned with the table's
        // partitioning scheme); here it is only the shape for the model.
        builder.HasIndex(x => x.UnitId).HasDatabaseName("IX_CalculationResult_UnitId");

        // ✎ integ-calc-subject: reading a subject's results by period and run. It is filtered: there are no document rows in it;
        // without ON the index inherits the table's partitioning scheme (ps_ByPeriodKey).
        builder.HasIndex(x => new { x.PeriodKey, x.CalcSubjectId, x.CalculationRunId })
               .HasDatabaseName("IX_CalculationResult_Subject")
               .HasFilter("[CalcSubjectId] IS NOT NULL")
               .IncludeProperties(x => new { x.MethodologyVersionId, x.SourceRowKey, x.OutputCode, x.Value, x.UnitId, x.Kind });

        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CRes_Run");
        builder.HasOne<MethodologyVersion>().WithMany().HasForeignKey(x => x.MethodologyVersionId)
               .HasConstraintName("FK_CRes_MV");
        builder.HasOne<Unit>().WithMany().HasForeignKey(x => x.UnitId)
               .HasConstraintName("FK_CRes_Unit");
    }
}

/// <summary>Configuration of <see cref="CalculationInputRow"/>, the evidence base of reproducibility.</summary>
public sealed class CalculationInputConfiguration : IEntityTypeConfiguration<CalculationInputRow>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationInputRow> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationInput", "calc");
        builder.HasKey(x => new { x.PeriodKey, x.Id }).HasName("PK_CalculationInput");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.SourceRowKey).HasMaxLength(100);
        builder.Property(x => x.ArgumentCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");
        builder.Property(x => x.ValueString).HasMaxLength(400);

        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CIn_Run");
    }
}

/// <summary>Configuration of <see cref="CalculationStep"/>, the trace.</summary>
public sealed class CalculationStepConfiguration : IEntityTypeConfiguration<CalculationStep>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<CalculationStep> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("CalculationStep", "calc");
        builder.HasKey(x => new { x.PeriodKey, x.Id }).HasName("PK_CalculationStep");
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.StepCode).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Expression).HasMaxLength(CalculationStep.MaxStepExpressionLength);
        builder.Property(x => x.Value).HasColumnType("decimal(34,16)");
        builder.Property(x => x.Masked).HasColumnName("MaskedZero").HasDefaultValue(Domain.Enums.MaskedZeroReason.None);

        // ✎ D-565 (PERF-03): `TraceJson` is a computed read from two columns. The uncompressed step text before
        // D-565 stays in `TraceJson nvarchar(max)`; new steps are GZIP(UTF-16LE) in `TraceJsonGz varbinary(max)`
        // (the SQL `COMPRESS(N'…')` format). A mixed format without moving 46 GB: old steps are removed by D-560.
        builder.Ignore(x => x.TraceJson);
        builder.Property(x => x.TraceJsonText).HasColumnName("TraceJson");
        builder.Property(x => x.TraceJsonGz).HasColumnName("TraceJsonGz").HasColumnType("varbinary(max)");

        // HSE301 F6: the step address (§7.1). The types are as in `calc.CalculationResult`
        // (`SourceRowKey nvarchar(100)`, `SubstanceEntryId int`), so that a step and its
        // result join without conversions.
        builder.Property(x => x.SourceRowKey).HasMaxLength(100);
        builder.Property(x => x.SubstanceEntryId).HasConversion<int?>();

        // ⛔ A filtered index, not an ordinary one. There are few masked steps:
        // the rest of the trace is `MaskedZero = 0`, and there is exactly one question about them:
        // "show all". An ordinary index on a column that is almost always zero
        // would cost space on each of the millions of rows and would speed up
        // nothing; a filtered one weighs as much as the findings themselves.
        //
        // ⚠ This very query is the reason the step is made: the directive promises that
        // quite a few cases will be found, and that this is the most valuable by-product
        // of the migration. The promise is feasible only if they can be listed.
        builder.HasIndex(x => new { x.PeriodKey, x.Masked })
               .HasDatabaseName("IX_CStep_Masked")
               .HasFilter("[MaskedZero] <> 0");

        builder.HasOne<CalculationRun>().WithMany().HasForeignKey(x => x.CalculationRunId)
               .HasConstraintName("FK_CStep_Run");
    }
}
