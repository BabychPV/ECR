// src/Ecr.Application/Permits/PermitHeaderRoles.cs
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Permits;

/// <summary>Roles of the header fields of a permit type (<c>cfg.RegistryFieldDef.SystemRole</c>).</summary>
/// <remarks>
/// integ-permit-field-roles (human 21.12, no hard-coding): what a field MEANS for the application is its role; its code and name
/// belong to the type. The four report roles name a column of the permit report, not a field.
/// </remarks>
public static class PermitFieldRoles
{
    /// <summary>Permit number.</summary>
    public const string Number = "permit.number";

    /// <summary>Location, compared with the facility of a document.</summary>
    public const string Location = "permit.location";

    /// <summary>Issue date.</summary>
    public const string IssueDate = "permit.issueDate";

    /// <summary>Actual end date.</summary>
    public const string ActualEnd = "permit.actualEnd";

    /// <summary>Flag shown in the first flag column of the permit report.</summary>
    public const string Form300 = "report.form300";

    /// <summary>Flag shown in the second flag column of the permit report.</summary>
    public const string Form301 = "report.form301";

    /// <summary>Flag shown in the third flag column of the permit report.</summary>
    public const string Form302 = "report.form302";

    /// <summary>Flag shown in the fourth flag column of the permit report.</summary>
    public const string Tox = "report.tox";

    /// <summary>Roles a type can't do without: a permit has a number, and ending it writes the date.</summary>
    public static IReadOnlyCollection<string> Required { get; } = [Number, ActualEnd];

    /// <summary>All roles of a permit header: such a field has a place of its own in the permit; every other one is a further field.</summary>
    public static IReadOnlySet<string> All { get; } =
        new HashSet<string>(StringComparer.Ordinal) { Number, Location, IssueDate, ActualEnd, Form300, Form301, Form302, Tox };

    /// <summary>Roles <c>rpt.fn_PermitWindows</c> reads: which permit, under which number, a day of a report belongs to.</summary>
    public static IReadOnlyList<string> ReadByReportPeriods { get; } = [Number, IssueDate, ActualEnd];
}

/// <summary>The header fields of one permit type by role. Built from an already loaded definition: no query of its own.</summary>
internal sealed class PermitHeaderRoles
{
    private readonly RegistryDef _header;
    private readonly Dictionary<string, RegistryFieldDef> _byRole;

    private PermitHeaderRoles(RegistryDef header)
    {
        _header = header;
        _byRole = header.Fields.Where(f => f.SystemRole is not null).ToDictionary(f => f.SystemRole!, StringComparer.Ordinal);
    }

    /// <summary>Roles of a header.</summary>
    /// <param name="header">Header registry with its fields.</param>
    internal static PermitHeaderRoles Of(RegistryDef header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return new PermitHeaderRoles(header);
    }

    /// <summary>The field of a role; <c>null</c> when the type has none.</summary>
    /// <param name="role">Role (<see cref="PermitFieldRoles"/>).</param>
    internal RegistryFieldDef? Find(string role) => _byRole.GetValueOrDefault(role);

    /// <summary>Code of the field to WRITE to: a value without a place is refused, never dropped.</summary>
    /// <param name="role">Role (<see cref="PermitFieldRoles"/>).</param>
    /// <exception cref="Errors.BusinessRuleException"><c>ECR-PRM-0422 headerRoleMissing</c>.</exception>
    internal string CodeToWrite(string role) => Find(role)?.Code ?? throw PermitErrors.HeaderRoleMissing(_header.Code, role);
}
