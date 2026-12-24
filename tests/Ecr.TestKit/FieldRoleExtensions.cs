using Ecr.Domain.Entities.Configuration;

namespace Ecr.TestKit;

/// <summary>Role of a field made in a test: <c>new RegistryFieldDef(…).InRole("substance.code")</c>.</summary>
public static class FieldRoleExtensions
{
    /// <summary>Gives a registry field its role.</summary>
    /// <param name="field">Field.</param>
    /// <param name="role">Role.</param>
    public static RegistryFieldDef InRole(this RegistryFieldDef field, string role)
    {
        ArgumentNullException.ThrowIfNull(field);
        field.AssignSystemRole(role);
        return field;
    }

    /// <summary>Gives a document header field its role.</summary>
    /// <param name="field">Field.</param>
    /// <param name="role">Role.</param>
    public static HeaderFieldDef InRole(this HeaderFieldDef field, string role)
    {
        ArgumentNullException.ThrowIfNull(field);
        field.AssignSystemRole(role);
        return field;
    }
}
