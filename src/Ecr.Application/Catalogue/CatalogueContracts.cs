namespace Ecr.Application.Catalogue;

/// <summary>Kinds of things the catalogue describes; also the values of the <c>kind</c> filter.</summary>
public static class CatalogueKinds
{
    /// <summary>A table of the last published version of a template.</summary>
    public const string Table = "table";

    /// <summary>An ordinary registry; the registries behind permits and gas are shown as what they are.</summary>
    public const string Registry = "registry";

    /// <summary>A published type of permit.</summary>
    public const string Permit = "permit";

    /// <summary>A table of a published type of permit.</summary>
    public const string PermitTable = "permitTable";

    /// <summary>A level of the gas composition: flow, variant, component of a variant.</summary>
    public const string Gas = "gas";

    /// <summary>A calculation of PI data.</summary>
    public const string Pi = "pi";

    /// <summary>The results of a published methodology.</summary>
    public const string MethodologyResult = "result";

    /// <summary>All kinds.</summary>
    public static IReadOnlyList<string> All { get; } = [Table, Registry, Permit, PermitTable, Gas, Pi, MethodologyResult];
}

/// <summary>What one row of a thing is.</summary>
public static class CatalogueGrains
{
    /// <summary>A row of a table of a document.</summary>
    public const string TableRow = "tableRow";

    /// <summary>An entry of a registry.</summary>
    public const string Entry = "entry";

    /// <summary>One permit.</summary>
    public const string Permit = "permit";

    /// <summary>A row of a table of a permit.</summary>
    public const string PermitTableRow = "permitTableRow";

    /// <summary>A flow.</summary>
    public const string GasFlow = "gasFlow";

    /// <summary>A variant of a flow.</summary>
    public const string GasVariant = "gasVariant";

    /// <summary>A component of a variant of a flow.</summary>
    public const string GasComponent = "gasComponent";

    /// <summary>An event of a PI calculation.</summary>
    public const string PiEvent = "piEvent";

    /// <summary>A day of a PI calculation.</summary>
    public const string PiDay = "piDay";

    /// <summary>A month of a PI calculation.</summary>
    public const string PiMonth = "piMonth";

    /// <summary>One row of the calculation: every result has one value in it.</summary>
    public const string MethodologyResult = "result";

    /// <summary>One substance of one row of the calculation: a result with a single value for the row must not be added over substances.</summary>
    public const string SubstanceResult = "substanceResult";
}

/// <summary>How a thing is bound to time.</summary>
public static class CatalogueTimes
{
    /// <summary>Belongs to a month.</summary>
    public const string Month = "month";

    /// <summary>In force from a date to a date, itself or through the registry it is a part of: read as of a date.</summary>
    public const string InForce = "inForce";

    /// <summary>Not bound to time.</summary>
    public const string None = "none";
}

/// <summary>Names in the three languages; never empty: a missing one is the English one, then any, then the code.</summary>
/// <param name="En">English.</param>
/// <param name="Ru">Russian.</param>
/// <param name="Kz">Kazakh.</param>
public sealed record CatalogueNames(string En, string Ru, string Kz)
{
    /// <summary>Names of a definition, with its code where a name is missing.</summary>
    /// <param name="text">Names; may be empty.</param>
    /// <param name="code">Code of the thing.</param>
    public static CatalogueNames Of(Domain.ValueObjects.LocalizedText? text, string code)
    {
        var any = text?.Values.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? code;
        string In(string language, string otherwise)
            => text is not null && text.Values.TryGetValue(language, out var value) && !string.IsNullOrWhiteSpace(value) ? value : otherwise;

        var en = In("en", any);
        return new CatalogueNames(en, In("ru", en), In("kz", en));
    }

    /// <summary>Whether a name in any language contains the text.</summary>
    /// <param name="text">Text; the case does not matter.</param>
    public bool Contains(string text)
        => En.Contains(text, StringComparison.OrdinalIgnoreCase)
           || Ru.Contains(text, StringComparison.OrdinalIgnoreCase)
           || Kz.Contains(text, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Whether a thing can be used today.</summary>
public static class CatalogueUses
{
    /// <summary>Yes; for a dataset - as a source of rows.</summary>
    public const string Yes = "yes";

    /// <summary>In a dataset only: joined to a source, it adds columns and no rows.</summary>
    public const string Join = "join";

    /// <summary>Not yet, see the reason.</summary>
    public const string NotYet = "notYet";
}

/// <summary>Why a thing cannot be used yet.</summary>
public static class CatalogueUseReasons
{
    /// <summary>Nothing reads this kind of thing by its address yet; what is kept in a registry is read by the code of the registry.</summary>
    public const string NoReader = "noReader";

    /// <summary>Its template has several tables with this code, so the code alone does not name it: give the table a code of its own.</summary>
    public const string CodeNotSingle = "codeNotSingle";

    /// <summary>The calculation has no column of the source that is neither a key nor a text: add one to its view.</summary>
    public const string NoInput = "noInput";

    /// <summary>Rows are events: <c>period.End</c> is the start of the last day, so the events of that day would be missed without a word.</summary>
    public const string EventEnd = "eventEnd";

    /// <summary>It can be used, but as inserted it reads the newest row of any object: add pairs of a key column and its value.</summary>
    public const string NewestOfAnyKey = "newestOfAnyKey";
}

/// <summary>Use of a thing.</summary>
/// <param name="State">One of <see cref="CatalogueUses"/>.</param>
/// <param name="Insert">Text that compiles today; <c>null</c> - nothing to insert.</param>
/// <param name="Reason">One of <see cref="CatalogueUseReasons"/>: why not yet, or what to mind when it is used; <c>null</c> - nothing to say.</param>
public sealed record CatalogueUseDto(string State, string? Insert, string? Reason);

/// <summary>A thing in the list.</summary>
/// <param name="Address">Stable address by codes (<c>permit/TYPE/TABLE</c>); gas by level.</param>
/// <param name="Kind">One of <see cref="CatalogueKinds"/>.</param>
/// <param name="Code">Its own code.</param>
/// <param name="Names">Names.</param>
/// <param name="OwnerNames">Names of what it belongs to (template, type of permit); <c>null</c> - nothing.</param>
/// <param name="Grain">What one row is, one of <see cref="CatalogueGrains"/>.</param>
/// <param name="Time">One of <see cref="CatalogueTimes"/>.</param>
/// <param name="RegistryCode">Code of the registry the thing is kept in, for the functions of registries (<c>REGSUM</c>, <c>REGFIND</c>); <c>null</c> - it is not kept in one.</param>
/// <param name="Script">Use in the script of a methodology.</param>
/// <param name="Dataset">Use in a dataset.</param>
public sealed record CatalogueItemDto(
    string Address, string Kind, string Code, CatalogueNames Names, CatalogueNames? OwnerNames, string Grain, string Time, string? RegistryCode,
    CatalogueUseDto Script, CatalogueUseDto Dataset);

/// <summary>A page of the catalogue.</summary>
/// <param name="Items">Things, by address.</param>
/// <param name="NextCursor">Cursor of the next page; <c>null</c> - this is the last one.</param>
/// <param name="Total">How many things fit the request, on all pages.</param>
/// <param name="NotShown">
/// How many things of the kinds asked for the person may not see. It does not depend on the search text, so a search cannot tell whether a
/// hidden name exists.
/// </param>
/// <param name="Incomplete">There are more definitions than the catalogue lists, so a thing may be missing.</param>
public sealed record CataloguePageDto(
    IReadOnlyList<CatalogueItemDto> Items, string? NextCursor, int Total, int NotShown, bool Incomplete);

/// <summary>A field of a thing.</summary>
/// <param name="Code">Code.</param>
/// <param name="Names">Names.</param>
/// <param name="DataType">Type.</param>
/// <param name="UnitCode">
/// Unit; <c>null</c> - none. Of a PI calculation only the results have one, and only when a single methodology calculates all rows: otherwise
/// <c>null</c> means that the unit is not known.
/// </param>
/// <param name="IsKey">Part of the key that makes a row single.</param>
/// <param name="MonthNumber">Month of the column, 1..12; <c>null</c> - not a column of a month.</param>
/// <param name="LinksTo">
/// Address of the thing the field points to; <c>null</c> - to none, to one the person may not see, or to a registry the catalogue does not list
/// (a group of permits, a list of one type of permit, an inactive one, one behind a type of permit that is not published).
/// </param>
/// <param name="Role">Of a PI calculation: <c>input</c> (a column of the source), <c>result</c> (of the methodology), <c>permit</c> or <c>service</c>; <c>null</c> for other things.</param>
/// <param name="SourceName">Of a PI calculation: the name in the source, in the methodology or in the permit. A script reads an <c>input</c> by this name, a dataset reads any of them by the code.</param>
/// <param name="PerSubstance">A result of a methodology: <c>true</c> - one value for each substance of the row, <c>false</c> - one for the row; <c>null</c> for other things.</param>
public sealed record CatalogueFieldDto(
    string Code, CatalogueNames Names, string DataType, string? UnitCode, bool IsKey, byte? MonthNumber, string? LinksTo, string? Role,
    string? SourceName, bool? PerSubstance);

/// <summary>Where a field of a PI calculation comes from. Only an input is there for a script.</summary>
public static class CatalogueFieldRoles
{
    /// <summary>A column of the source.</summary>
    public const string Input = "input";

    /// <summary>A result of the methodology.</summary>
    public const string MethodologyResult = "result";

    /// <summary>A field of the permit of the row.</summary>
    public const string Permit = "permit";

    /// <summary>Added by the system.</summary>
    public const string Service = "service";
}

/// <summary>A link to another thing.</summary>
/// <param name="To">Address of the other thing.</param>
/// <param name="Many"><c>true</c> - one row here has many there, so following the link multiplies the rows.</param>
/// <param name="Field">Code of the field that makes the link: here when it leads to one, there when it leads to many.</param>
public sealed record CatalogueLinkDto(string To, bool Many, string Field);

/// <summary>The description of one address.</summary>
/// <param name="Address">The address as asked.</param>
/// <param name="Found"><c>false</c> - there is no such thing, or the person may not see it; the two are not told apart.</param>
/// <param name="Item">The thing.</param>
/// <param name="Fields">Its fields, in order.</param>
/// <param name="Links">Its links.</param>
public sealed record CatalogueDescriptionDto(
    string Address, bool Found, CatalogueItemDto? Item, IReadOnlyList<CatalogueFieldDto> Fields, IReadOnlyList<CatalogueLinkDto> Links);

/// <summary>Addresses to describe.</summary>
/// <param name="Addresses">1 to 50 addresses.</param>
public sealed record DescribeCatalogueRequest(IReadOnlyList<string?>? Addresses);
