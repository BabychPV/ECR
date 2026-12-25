// src/Ecr.Application/Permits/AirLimits/AirLimitsSchema.cs
using Ecr.Application.Permits.Dto;
using Ecr.Application.Registries.Nae;

namespace Ecr.Application.Permits.AirLimits;

/// <summary>Registry codes the air-limits permit points at (found by system role, creation codes in configuration section
/// <c>SystemRegistries</c>; ✎ no-hardcode-sources AC-5 — no customer registry code in code, tests use their own).</summary>
/// <param name="NaeRegistryCode">NAE tree registry.</param>
/// <param name="SubstanceRegistryCode">Substance registry (records <c>E&lt;code&gt;</c> with the code in the field of role <c>substance.code</c>).</param>
/// <param name="RegionRegistryCode">✎ AIR-ON-AIR: default registry of the REGION scope column (role <c>air.region</c>).</param>
/// <param name="AreaRegistryCode">Default registry of the AREA scope column (role <c>air.area</c>).</param>
/// <param name="AreaCreateCode">✎ no-hardcode: the code provisioning creates the Area registry with when it is absent (configuration
/// <c>SystemRegistries:air.area</c>); the registry is created only when <paramref name="AreaRegistryCode"/> is this code;
/// <c>null</c> — never created.</param>
public sealed record AirLimitsSettings(
    string NaeRegistryCode,
    string SubstanceRegistryCode,
    string RegionRegistryCode,
    string AreaRegistryCode,
    string? AreaCreateCode = null);

/// <summary>How a specification is bound to the permit tables (<see cref="AirLimitsSchema.Bind"/>).</summary>
/// <param name="Spec">Fields renamed to the column codes: what preview and apply read and store.</param>
/// <param name="Read">The same reading rules with the user's field names: what the analysis reads.</param>
/// <param name="Unsaved">Fields that match no column of the tables: read, not saved (a warning).</param>
public sealed record AirFieldBinding(
    RegistryImport.RegistryImportSpec Spec, RegistryImport.RegistryImportSpec Read, IReadOnlyList<string> Unsaved);

/// <summary>Fixed names of the "Air Limits Import" permit type (NAE plan N3).</summary>
public static class AirLimitsSchema
{
    /// <summary>
    /// Permit type code. ✎ AIR-ON-AIR (human 02.11: «таблиця параметрів відноситься до пермиту … а не як окремий тип»): the
    /// sources tables belong to the existing «Air emission permit» type <c>AIR</c>; the former separate type <c>AIR_LIMITS</c> is
    /// no longer provisioned (an existing one is left as it is, nothing is deleted).
    /// </summary>
    public const string TypeCode = "AIR";


    /// <summary>✎ no-hardcode-templates PR8: system role of the Region registry (the registry is found by role, not code).</summary>
    public const string RegionRole = "air.region";

    /// <summary>✎ no-hardcode-templates PR8: system role of the Area registry.</summary>
    public const string AreaRole = "air.area";

    /// <summary>✎ no-hardcode-templates PR8: system role of the substance registry.</summary>
    public const string SubstanceRole = "air.substance";


    /// <summary>Scope kind: free text (String column).</summary>
    public const string KindText = "Text";

    /// <summary>Scope kind: entry of a shared registry (Lookup column, <c>SharedRegistry</c>).</summary>
    public const string KindRegistry = "Registry";

    /// <summary>Scope kind: one of the type's own values (Lookup column, <c>TypeOnly</c>; entered separated by «;»).</summary>
    public const string KindList = "List";

    /// <summary>Table of sources (one row per NAE in the permit).</summary>
    public const string SourcesTable = "AIR_SOURCES";

    /// <summary>Table of substances (one row per NAE and substance).</summary>
    public const string SubstancesTable = "AIR_SOURCE_SUBSTANCES";

    /// <summary>Role of the table of sources: how the tables are found in a type, whatever their codes are.</summary>
    public const string SourcesRole = "air.sources";

    /// <summary>Role of the table of substances.</summary>
    public const string SubstancesRole = "air.sourceSubstances";

    /// <summary>Built-in import profile code.</summary>
    public const string ProfileCode = RegistryImport.BuiltInImportProfiles.EraTable33Code;

    /// <summary>Area code of a region without areas.</summary>
    public const string NoArea = NaeAfTreeBuilder.NoArea;

    /// <summary>
    /// ✎ D-569 (P-1123-1): audit entity of a permit's «current table» — one <c>aud.StructureChange</c> record per apply with
    /// <c>EntityId</c> = permit id (file name, specification, removed keys); the permit card reads the latest one.
    /// </summary>
    public const string CurrentTableAuditEntity = "permit.AirImportTable";

    /// <summary>Registry code of the sources table.</summary>
    public static string SourcesRegistry => PermitHeaderFields.TableRegistryCode(TypeCode, SourcesTable);

    /// <summary>Registry code of the substances table.</summary>
    public static string SubstancesRegistry => PermitHeaderFields.TableRegistryCode(TypeCode, SubstancesTable);

    // ---- AIR_SOURCES columns ----
    public const string Nae = "NAE";
    public const string Region = "REGION";
    public const string Area = "AREA";
    public const string SiteLabel = "SITE_LABEL";
    public const string ProductionCode = "PRODUCTION_CODE";
    public const string SourceName = "SOURCE_NAME";
    public const string Quantity = "QUANTITY";
    public const string HoursPerYear = "HOURS_PER_YEAR";
    public const string PointName = "POINT_NAME";
    public const string SourceType = "SOURCE_TYPE";
    public const string Height = "HEIGHT";
    public const string Diameter = "DIAMETER";
    public const string Velocity = "VELOCITY";
    public const string Volume = "VOLUME";
    public const string Temperature = "TEMPERATURE";
    public const string X1 = "X1";
    public const string Y1 = "Y1";
    public const string X2 = "X2";
    public const string Y2 = "Y2";

    // ---- AIR_SOURCE_SUBSTANCES columns ----
    public const string Source = "SOURCE";
    public const string Substance = "SUBSTANCE";
    public const string GramsPerSecond = "GRAMS_PER_SECOND";
    public const string MgPerNm3 = "MG_PER_NM3";
    public const string TonsPerYear = "TONS_PER_YEAR";

    /// <summary>
    /// Role of every column the system creates in the two tables. ⛔ The codes above name a column only while the type is CREATED
    /// and inside this application; in a type a column is found by its role (<see cref="KeyOf"/>), whatever its code is there.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ColumnRoles { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Nae] = "air.nae",
        [Region] = "air.region",
        [Area] = "air.area",
        [SiteLabel] = "air.siteLabel",
        [ProductionCode] = "air.productionCode",
        [SourceName] = "air.sourceName",
        [Quantity] = "air.quantity",
        [HoursPerYear] = "air.hoursPerYear",
        [PointName] = "air.pointName",
        [SourceType] = "air.sourceType",
        [Height] = "air.height",
        [Diameter] = "air.diameter",
        [Velocity] = "air.velocity",
        [Volume] = "air.volume",
        [Temperature] = "air.temperature",
        [X1] = "air.x1",
        [Y1] = "air.y1",
        [X2] = "air.x2",
        [Y2] = "air.y2",
        [Source] = "air.source",
        [Substance] = "air.substance",
        [GramsPerSecond] = "air.gramsPerSecond",
        [MgPerNm3] = "air.mgPerNm3",
        [TonsPerYear] = "air.tonsPerYear",
    };

    private static readonly Dictionary<string, string> KeyByRole = ColumnRoles.ToDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);

    /// <summary>
    /// Name under which the application knows a column: a column with a role - its usual name (<see cref="ColumnRoles"/>), the parent
    /// permit - <c>PERMIT</c>, any other - its own code. A column without a role whose code happens to be a usual name is NOT that
    /// column: it gets a name nothing else has.
    /// </summary>
    /// <param name="field">Column of a table.</param>
    public static string KeyOf(Domain.Entities.Configuration.RegistryFieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (field.RelationKind == Domain.Enums.RegistryRelationKind.Composition)
        {
            return PermitHeaderFields.PermitFieldCode;
        }

        if (field.SystemRole is { } role && KeyByRole.TryGetValue(role, out var key))
        {
            return key;
        }

        return ColumnRoles.ContainsKey(field.Code.ToUpperInvariant()) ? "#" + field.Code : field.Code;
    }

    /// <summary>The column with the given name (<see cref="KeyOf"/>); <c>null</c> - the table has none.</summary>
    /// <param name="table">Table registry.</param>
    /// <param name="key">Name.</param>
    public static Domain.Entities.Configuration.RegistryFieldDef? FieldOf(Domain.Entities.Configuration.RegistryDef table, string key)
    {
        ArgumentNullException.ThrowIfNull(table);
        return table.Fields.FirstOrDefault(f => string.Equals(KeyOf(f), key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Import field name (profile) → source column.</summary>
    public static IReadOnlyDictionary<string, string> ParentColumns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["productionCode"] = ProductionCode,
        ["sourceName"] = SourceName,
        ["quantity"] = Quantity,
        ["hoursPerYear"] = HoursPerYear,
        ["emissionPointName"] = PointName,
        ["sourceType"] = SourceType,
        ["height"] = Height,
        ["diameter"] = Diameter,
        ["velocity"] = Velocity,
        ["volume"] = Volume,
        ["temperature"] = Temperature,
        ["x1"] = X1,
        ["y1"] = Y1,
        ["x2"] = X2,
        ["y2"] = Y2,
    };

    /// <summary>Import field name (profile) → substance column.</summary>
    public static IReadOnlyDictionary<string, string> ChildColumns { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["gramsPerSecond"] = GramsPerSecond,
        ["mgPerNm3"] = MgPerNm3,
        ["tonsPerYear"] = TonsPerYear,
    };

    /// <summary>Columns of AIR_SOURCES the import fills itself (never from a profile field of the same code).</summary>
    private static readonly HashSet<string> SourceSystemColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        PermitHeaderFields.PermitFieldCode, PermitHeaderFields.PrimaryKeyCode, Nae, Region, Area, SiteLabel,
    };

    /// <summary>Columns of AIR_SOURCE_SUBSTANCES the import fills itself.</summary>
    private static readonly HashSet<string> SubstanceSystemColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        PermitHeaderFields.PermitFieldCode, PermitHeaderFields.PrimaryKeyCode, Source, Substance,
    };

    /// <summary>
    /// Import field name → source column: the built-in <see cref="ParentColumns"/> plus every column added to the table later
    /// (P1 06.11, «Add as new column»: the user adds a column through the permit-type column API and maps a file column to a
    /// profile field with the SAME code). System columns and the built-in targets are never taken this way.
    /// </summary>
    /// <param name="sources">The AIR_SOURCES definition.</param>
    public static IReadOnlyDictionary<string, string> ParentColumnsOf(Domain.Entities.Configuration.RegistryDef sources)
        => WithAddedColumns(ParentColumns, sources, SourceSystemColumns);

    /// <summary>Import field name → substance column, like <see cref="ParentColumnsOf"/>.</summary>
    /// <param name="substances">The AIR_SOURCE_SUBSTANCES definition.</param>
    public static IReadOnlyDictionary<string, string> ChildColumnsOf(Domain.Entities.Configuration.RegistryDef substances)
        => WithAddedColumns(ChildColumns, substances, SubstanceSystemColumns);

    /// <summary>
    /// Columns ADDED to AIR_SOURCES later (neither system nor built-in), in table order — the same rule as <see cref="ParentColumnsOf"/>;
    /// the permit card shows them (P1 07.11: «the user must SEE ALL imported data»).
    /// </summary>
    /// <param name="sources">The AIR_SOURCES definition.</param>
    public static IReadOnlyList<Domain.Entities.Configuration.RegistryFieldDef> AddedSourceColumns(Domain.Entities.Configuration.RegistryDef sources)
        => AddedColumns(ParentColumns, sources, SourceSystemColumns);

    /// <summary>Columns added to AIR_SOURCE_SUBSTANCES later, like <see cref="AddedSourceColumns"/>.</summary>
    /// <param name="substances">The AIR_SOURCE_SUBSTANCES definition.</param>
    public static IReadOnlyList<Domain.Entities.Configuration.RegistryFieldDef> AddedSubstanceColumns(Domain.Entities.Configuration.RegistryDef substances)
        => AddedColumns(ChildColumns, substances, SubstanceSystemColumns);

    /// <summary>
    /// ✎ Pass 3 (UAT «Цех»): binds the profile's fields to the target columns. A field whose name is neither a built-in field nor
    /// an added column's CODE, but equals an added column's display name in any language (case and outer spaces ignored), is
    /// renamed to that column's code — the user named the field after the column they see. Every other non-key, stored field
    /// that still matches no column is returned in <c>Unsaved</c>: the wizard warns that its values will not be saved.
    /// </summary>
    /// <param name="spec">The profile's specification.</param>
    /// <param name="sources">The AIR_SOURCES definition.</param>
    /// <param name="substances">The AIR_SOURCE_SUBSTANCES definition.</param>
    public static (RegistryImport.RegistryImportSpec Spec, IReadOnlyList<string> Unsaved) BindFields(
        RegistryImport.RegistryImportSpec spec,
        Domain.Entities.Configuration.RegistryDef sources,
        Domain.Entities.Configuration.RegistryDef substances)
    {
        var binding = Bind(spec, sources, substances);
        return (binding.Spec, binding.Unsaved);
    }

    /// <summary>
    /// The binding of <see cref="BindFields"/> in two forms: <c>Spec</c> — fields renamed to the column codes (preview and apply
    /// store them); <c>Read</c> — the same reading rules with the user's own field names (the analysis: the wizard matches its
    /// findings by those names).
    /// </summary>
    /// <remarks>
    /// ✎ D-569 (P-1123-1, «Цех», reproduced on the live copy 23.11): a field bound to an ADDED column (by code or display name)
    /// that names neither a file column nor header texts — the wizard's «Add field» leaves both empty — used to read nothing
    /// (a <c>regColumnMissing</c> warning) AND, being bound, blocked the header-name fallback of its column: the apply went
    /// through and the column stayed empty. Now such a field is read by the column's display names (and its own name) as a whole
    /// header, and every field bound to an added column MUST be read: not found / taken / ambiguous is an error
    /// (<see cref="AirLimitsKeys.AddedColumnUnread"/>) that blocks the apply.
    /// </remarks>
    /// <param name="spec">The profile's specification.</param>
    /// <param name="sources">The AIR_SOURCES definition.</param>
    /// <param name="substances">The AIR_SOURCE_SUBSTANCES definition.</param>
    public static AirFieldBinding Bind(
        RegistryImport.RegistryImportSpec spec,
        Domain.Entities.Configuration.RegistryDef sources,
        Domain.Entities.Configuration.RegistryDef substances)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var parent = ParentColumnsOf(sources);
        var child = ChildColumnsOf(substances);
        var taken = spec.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        var bound = new Dictionary<string, Domain.Entities.Configuration.RegistryFieldDef>(StringComparer.Ordinal);
        var unsaved = new List<string>();
        // A saved profile may name a column that was retired since: such a field is reported and not read at all.
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var relevelled = new Dictionary<string, RegistryImport.ImportLevel>(StringComparer.Ordinal);
        foreach (var field in spec.Fields)
        {
            if (field.Informational || field.Name == spec.ParentKeyField || field.Name == spec.ChildKeyField)
            {
                continue;
            }

            var isParent = field.Level == RegistryImport.ImportLevel.Parent;
            var added = (isParent ? AddedSourceColumns(sources) : AddedSubstanceColumns(substances)).Where(c => !c.IsRetired).ToList();
            if ((isParent ? ParentColumns : ChildColumns).ContainsKey(field.Name))
            {
                continue;
            }

            if ((isParent ? parent : child).ContainsKey(field.Name))
            {
                // Already the added column's code («Add as new column» writes it so).
                if (added.FirstOrDefault(c => string.Equals(c.Code, field.Name, StringComparison.OrdinalIgnoreCase)) is { } own)
                {
                    bound[field.Name] = own;
                }
                else
                {
                    unsaved.Add(field.Name);
                    dropped.Add(field.Name);
                }

                continue;
            }

            var wanted = field.Name.Trim();
            bool Named(Domain.Entities.Configuration.RegistryFieldDef c)
                => string.Equals(c.Code, wanted, StringComparison.OrdinalIgnoreCase)
                   || c.NameL10n.Values.Values.Any(n => string.Equals(n.Trim(), wanted, StringComparison.OrdinalIgnoreCase));
            var column = added.FirstOrDefault(Named);
            if (column is null)
            {
                // ✎ D-569: the wizard's «Add field» starts at the level «Substance row»; a field named after a column of the OTHER
                // table («Цех» is a source column) is that column — read at the column's level, not reported «not saved».
                var otherLevel = (isParent ? AddedSubstanceColumns(substances) : AddedSourceColumns(sources)).Where(c => !c.IsRetired).ToList();
                if (otherLevel.FirstOrDefault(Named) is { } across && !taken.Contains(across.Code))
                {
                    column = across;
                    relevelled[field.Name] = isParent ? RegistryImport.ImportLevel.Child : RegistryImport.ImportLevel.Parent;
                }
            }

            if (column is not null && !taken.Contains(column.Code))
            {
                bound[field.Name] = column;
                taken.Add(column.Code);
            }
            else
            {
                unsaved.Add(field.Name);
            }
        }

        RegistryImport.RegistryImportSpec Build(bool renamed)
        {
            var fields = new List<RegistryImport.ImportFieldSpec>();
            var byHeader = new List<RegistryImport.HeaderNamedField>();
            foreach (var field in spec.Fields)
            {
                if (dropped.Contains(field.Name))
                {
                    continue;
                }

                if (!bound.TryGetValue(field.Name, out var column))
                {
                    fields.Add(field);
                    continue;
                }

                var name = renamed ? column.Code : field.Name;
                var label = DisplayName(column);
                var levelled = relevelled.TryGetValue(field.Name, out var level) ? field.AtLevel(level) : field;
                var read = (renamed ? levelled.Renamed(column.Code) : levelled).MustRead(AirLimitsKeys.AddedColumnUnread, label);
                if (string.IsNullOrWhiteSpace(field.Column) && field.Patterns.Count == 0)
                {
                    // Neither a file column nor header texts: read by the column's name as the whole header (and the field's own).
                    byHeader.Add(new RegistryImport.HeaderNamedField(
                        read,
                        [.. column.NameL10n.Values.Values.Append(field.Name).Append(name)
                            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)]));
                }
                else
                {
                    fields.Add(read);
                }
            }

            var shaped = spec.WithFields(fields, []);
            var names = fields.Select(f => f.Name).Concat(byHeader.Select(b => b.Field.Name))
                .Concat(bound.Values.Select(c => c.Code))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return shaped.WithFields(fields, [.. byHeader, .. HeaderNamed(names, sources, substances)]);
        }

        return new AirFieldBinding(Build(renamed: true), Build(renamed: false), unsaved);
    }

    private static string DisplayName(Domain.Entities.Configuration.RegistryFieldDef column)
        => column.NameL10n.Values.TryGetValue("en", out var en) && !string.IsNullOrWhiteSpace(en)
            ? en
            : column.NameL10n.Values.Values.FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? column.Code;

    /// <summary>
    /// ✎ Pass 3b (UAT P2-1): every added column no field of the spec reads yet is offered for a file column whose whole header equals
    /// the column's display name (any language): a re-import of the same file reads «Цех» into <c>FILE_B</c> without «Add as new
    /// column» again, and the analysis no longer lists it as unmapped.
    /// </summary>
    private static List<RegistryImport.HeaderNamedField> HeaderNamed(
        HashSet<string> taken, Domain.Entities.Configuration.RegistryDef sources, Domain.Entities.Configuration.RegistryDef substances)
        =>
        [
            .. AddedSourceColumns(sources).Where(c => !c.IsRetired && Offered(c, taken)).Select(c => Candidate(c, RegistryImport.ImportLevel.Parent)),
            .. AddedSubstanceColumns(substances).Where(c => !c.IsRetired && Offered(c, taken)).Select(c => Candidate(c, RegistryImport.ImportLevel.Child)),
        ];

    /// <summary>A plain-value column (text, number, date) no field reads: a lookup or a formula is never filled from a header name.</summary>
    private static bool Offered(Domain.Entities.Configuration.RegistryFieldDef column, HashSet<string> taken)
        => !taken.Contains(column.Code)
           && column.DataType is Domain.Enums.CellDataType.String or Domain.Enums.CellDataType.Int
               or Domain.Enums.CellDataType.Decimal or Domain.Enums.CellDataType.Date;

    private static RegistryImport.HeaderNamedField Candidate(Domain.Entities.Configuration.RegistryFieldDef column, RegistryImport.ImportLevel level)
        => new(
            new RegistryImport.ImportFieldSpec
            {
                Name = column.Code,
                Level = level,
                Parser = column.DataType switch
                {
                    Domain.Enums.CellDataType.Decimal => RegistryImport.ImportParser.Decimal,
                    Domain.Enums.CellDataType.Int => RegistryImport.ImportParser.Integer,
                    Domain.Enums.CellDataType.Date => RegistryImport.ImportParser.Date,
                    _ => RegistryImport.ImportParser.Text,
                },
                FillDown = level == RegistryImport.ImportLevel.Parent ? RegistryImport.FillDown.Merge : RegistryImport.FillDown.None,
            },
            [.. column.NameL10n.Values.Values.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)]);

    private static List<Domain.Entities.Configuration.RegistryFieldDef> AddedColumns(
        IReadOnlyDictionary<string, string> builtIn, Domain.Entities.Configuration.RegistryDef table, HashSet<string> system)
    {
        ArgumentNullException.ThrowIfNull(table);
        return [.. table.Fields
            .Where(f => !system.Contains(KeyOf(f)) && !builtIn.Values.Contains(KeyOf(f), StringComparer.OrdinalIgnoreCase))
            .OrderBy(f => f.Ordinal)
            .ThenBy(f => f.Id)];
    }

    private static Dictionary<string, string> WithAddedColumns(
        IReadOnlyDictionary<string, string> builtIn, Domain.Entities.Configuration.RegistryDef table, HashSet<string> system)
    {
        var result = new Dictionary<string, string>(builtIn, StringComparer.Ordinal);
        foreach (var field in AddedColumns(builtIn, table, system))
        {
            result.TryAdd(field.Code, KeyOf(field));
        }

        return result;
    }

    /// <summary>Normalises a region or area code like the NAE tree does (upper case, letters and digits, others to <c>_</c>).</summary>
    /// <param name="text">Raw code.</param>
    /// <param name="emptyAs">Result for an empty value.</param>
    public static string NormalizeScope(string? text, string emptyAs)
    {
        var clean = NaeCodeNormalizer.Clean(text).ToUpperInvariant();
        if (clean.Length == 0)
        {
            return emptyAs;
        }

        return new string([.. clean.Select(c => char.IsLetterOrDigit(c) ? c : '_')]);
    }

    /// <summary>The published definition of the type.</summary>
    /// <param name="settings">Registries the lookups point at.</param>
    /// <param name="regionAsText">✎ AIR-ON-AIR: the Region registry does not exist — REGION is a Text column (fallback with a warning).</param>
    public static PermitTypeContent Content(AirLimitsSettings settings, bool regionAsText = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var sources = new PermitTypeTableDto(
            SourcesTable,
            Names("Sources (NAE)", "Источники (НАЕ)", "Көздер (НАЕ)"),
            1,
            [
                Lookup(Nae, "NAE", "НАЕ", "НАЕ", "SharedRegistry", settings.NaeRegistryCode, null, key: true, 1),
                // ✎ AIR-ON-AIR: import scope columns; kind (Text / Registry / List) is editable on the type like any column.
                regionAsText
                    ? Text(Region, "Region", "Регион", required: true, 2)
                    : Lookup(Region, "Region", "Регион", "Аймақ", "SharedRegistry", settings.RegionRegistryCode, null, key: false, 2),
                Lookup(Area, "Area", "Район", "Аудан", "SharedRegistry", settings.AreaRegistryCode, null, key: false, 3, required: false),
                Text(SiteLabel, "Site / production", "Площадка / производство", false, 4),
                Text(ProductionCode, "Production code", "Код производства", false, 5),
                Text(SourceName, "Source name", "Наименование источника", true, 6),
                Num(Quantity, "Quantity, pcs", "Количество, шт.", 7),
                Num(HoursPerYear, "Hours per year", "Часов работы в году", 8),
                Text(PointName, "Emission point", "Точка выброса", false, 9),
                Text(SourceType, "Type (T / P1)", "Тип (Т / П1)", false, 10),
                Num(Height, "Height, m", "Высота, м", 11),
                Num(Diameter, "Diameter, m", "Диаметр, м", 12),
                Num(Velocity, "Gas velocity", "Скорость газовоздушной смеси", 13),
                Num(Volume, "Gas volume", "Объем газовоздушной смеси", 14),
                Num(Temperature, "Gas temperature", "Температура смеси", 15),
                Num(X1, "X1", "X1", 16),
                Num(Y1, "Y1", "Y1", 17),
                Num(X2, "X2", "X2", 18),
                Num(Y2, "Y2", "Y2", 19),
            ],
            [],
            SourcesRole);

        var substances = new PermitTypeTableDto(
            SubstancesTable,
            Names("Substances of sources", "Вещества источников", "Көздердің заттары"),
            2,
            [
                Lookup(Source, "Source", "Источник", "Көз", "SamePermitTable", null, SourcesTable, key: true, 1),
                Lookup(Substance, "Substance", "Вещество", "Зат", "SharedRegistry", settings.SubstanceRegistryCode, null, key: true, 2),
                Num(GramsPerSecond, "g/s", "г/с", 3),
                Num(MgPerNm3, "mg/nm3", "мг/нм3", 4),
                Num(TonsPerYear, "t/year", "т/год", 5),
            ],
            [],
            SubstancesRole);

        return new PermitTypeContent(
            Names("Air emission permit", "Разрешение на выбросы в атмосферу", "Атмосфераға шығарындыларға рұқсат"),
            "Air",
            [sources, substances],
            []);
    }

    private static Dictionary<string, string> Names(string en, string ru, string kz)
        => new() { ["en"] = en, ["ru"] = ru, ["kz"] = kz };

    private static PermitTypeColumnDto Text(string code, string en, string ru, bool required, int order)
        => new(code, Names(en, ru, en), "String", null, required, false, null, null, null, null, null, null, null, order, ColumnRoles[code]);

    private static PermitTypeColumnDto Num(string code, string en, string ru, int order)
        => new(code, Names(en, ru, en), "Decimal", null, false, false, null, null, null, null, null, null, null, order, ColumnRoles[code]);

    private static PermitTypeColumnDto Lookup(
        string code, string en, string ru, string kz, string scope, string? registry, string? sibling, bool key, int order, bool required = true)
        => new(code, Names(en, ru, kz), "Lookup", null, required, key, null, null, null, scope, registry, sibling, null, order, ColumnRoles[code]);

    /// <summary>✎ AIR-ON-AIR: entries of the default Area registry (<see cref="AirLimitsSettings.AreaCreateCode"/>): code → en / ru / kz.</summary>
    public static IReadOnlyList<(string Code, string En, string Ru, string Kz)> AreaEntries { get; } =
    [
        ("OFFSHORE", "Offshore", "Морской", "Теңіздегі"),
        ("ONSHORE", "Onshore", "Наземный", "Құрлықтағы"),
    ];

    /// <summary>Content of the AIR type with the two sources tables appended (when absent); other tables and rules untouched.</summary>
    /// <param name="current">Current content of the type.</param>
    /// <param name="settings">Registries the lookups point at.</param>
    /// <param name="regionAsText">The Region registry does not exist: REGION as a Text column.</param>
    /// <returns>The merged content, or <c>null</c> when both tables are already there.</returns>
    public static PermitTypeContent? WithSourcesTables(PermitTypeContent current, AirLimitsSettings settings, bool regionAsText = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        var ours = Content(settings, regionAsText).Tables;
        var missing = ours
            .Where(t => !current.Tables.Any(c => c.SystemRole == t.SystemRole || string.Equals(c.Code, t.Code, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (missing.Count == 0)
        {
            return null;
        }

        var next = current.Tables.Count == 0 ? 1 : current.Tables.Max(t => t.Order) + 1;
        var appended = missing.Select((t, i) => t with { Order = next + i });
        return current with { Tables = [.. current.Tables, .. appended] };
    }
}
