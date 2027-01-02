// tests/Ecr.Application.Tests/Security/AccessProfileSimulationCopyTests.cs
using System.Collections;
using System.Reflection;
using System.Text.Json;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Xunit;

namespace Ecr.Application.Tests.Security;

/// <summary>
/// «View as» gives exactly the access of the subject's real login: the simulation profile carries every stored field of
/// the subject's profile. Reflection over the profile type, so a field added later cannot be forgotten in the copy.
/// </summary>
/// <remarks>
/// ⛔ MUTATION (red, 21.12): <c>ForSimulation</c> passing <c>hasDocumentParticipations: false</c> — the defect where «view as»
/// refused a document that the recipient's real login opened.
/// </remarks>
public sealed class AccessProfileSimulationCopyTests
{
    private const int SubjectUserId = 41;
    private const int ActorUserId = 7;
    private const string SessionKey = "sim:913";

    /// <summary>Fields that differ by design, with the value the simulation profile must have.</summary>
    private static readonly Dictionary<string, Func<AccessProfile, object?>> SimulationOnly = new(StringComparer.Ordinal)
    {
        [nameof(AccessProfile.CacheKey)] = _ => SessionKey,
        [nameof(AccessProfile.IsSimulation)] = _ => true,
        [nameof(AccessProfile.SimulatedForUserId)] = subject => subject.UserId,
        [nameof(AccessProfile.SimulationActorUserId)] = _ => ActorUserId,

        // A request's bypass journal belongs to the request that built the subject, never to a session profile.
        [nameof(AccessProfile.BypassJournal)] = _ => null,
    };

    public static TheoryData<string> Subjects => [nameof(Member), nameof(AdministratorOfAll)];

    [Theory]
    [MemberData(nameof(Subjects))]
    [Trait("Requirement", "D-96")]
    public void Simulation_profile_carries_every_stored_field_of_the_subject(string kind)
    {
        var subject = Subject(kind);
        var simulated = subject.ForSimulation(SessionKey, ActorUserId);

        foreach (var property in StoredProperties())
        {
            var expected = SimulationOnly.TryGetValue(property.Name, out var value) ? value(subject) : property.GetValue(subject);
            Assert.True(
                Json(expected) == Json(property.GetValue(simulated)),
                $"{kind}: {property.Name} of the simulation profile differs from the subject's: {Json(property.GetValue(simulated))} vs {Json(expected)}");
        }
    }

    [Fact]
    public void Every_stored_field_is_set_in_some_subject_so_the_comparison_means_something()
    {
        var subjects = new[] { Member(), AdministratorOfAll() };
        foreach (var property in StoredProperties().Where(p => !SimulationOnly.ContainsKey(p.Name)))
        {
            Assert.True(
                subjects.Any(s => !IsDefault(property.GetValue(s))),
                $"{property.Name} has its default value in every subject: set it in {nameof(Member)} or {nameof(AdministratorOfAll)}, "
                + "otherwise a copy that drops it would still pass");
        }
    }

    /// <summary>Every property with a setter (public or private init) is stored state; computed getters follow from them.</summary>
    private static IEnumerable<PropertyInfo> StoredProperties()
        => typeof(AccessProfile)
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.GetSetMethod(nonPublic: true) is not null && p.GetIndexParameters().Length == 0);

    private static AccessProfile Subject(string kind) => kind == nameof(Member) ? Member() : AdministratorOfAll();

    private static AccessProfile Member() => new AccessProfile
    {
        CacheKey = "u:41|stamp-a|p1",
        UserId = SubjectUserId,
        SecurityStamp = "stamp-a",
        Permissions = Set("Document.View", "Document.Submit"),
        Grants = new Dictionary<string, GrantLevel> { ["Project:3"] = GrantLevel.Submit },
        Denies = Set("Sheet:9"),
        RoleIds = new HashSet<int> { 5, 6 },
        UnscopedRoleIds = new HashSet<int> { 5 },
        Scoped = new Dictionary<int, ScopedProjectAccess>
        {
            [3] = new(new Dictionary<string, GrantLevel> { ["Sheet:4"] = GrantLevel.Write }, Set("Table:2"), new HashSet<int> { 6 }, Set("Document.Create")),
        },
        HasDocumentParticipations = true,
        OwnerScopedProjectIds = new HashSet<int> { 3 },
        IsIntegrationWriter = true,
        BringsSourceValues = true,
    }.WithStandIns([new StandInRight(1, "v1", 3, 55, new HashSet<long> { 9 }, MayApprove: true, new DateOnly(2027, 1, 15), StoodInFor())])
        .WithChoiceOf(StoodInFor());

    private static AccessProfile StoodInFor() => new()
    {
        CacheKey = "u:55|stamp-c|p0",
        UserId = 55,
        SecurityStamp = "stamp-c",
        Permissions = Set("Document.View"),
        Grants = new Dictionary<string, GrantLevel> { ["Project:3"] = GrantLevel.Submit },
        Denies = Set(),
        RoleIds = new HashSet<int> { 5 },
        OwnerScopedProjectIds = new HashSet<int> { 3 },
    };

    private static AccessProfile AdministratorOfAll() => new AccessProfile
    {
        CacheKey = "u:41|stamp-b|p0",
        UserId = SubjectUserId,
        SecurityStamp = "stamp-b",
        Permissions = Set(AccessProfile.AdministerAllPermission),
        Grants = new Dictionary<string, GrantLevel>(),
        Denies = Set("Project:8"),
        RoleIds = new HashSet<int> { 1 },
        OwnerScopedProjectIds = new HashSet<int>(),
    }.ForAdministrator(new HashSet<int> { 3, 8 }, new AdminBypassJournal());

    private static HashSet<string> Set(params string[] items) => new(items, StringComparer.Ordinal);

    private static bool IsDefault(object? value) => value switch
    {
        null => true,
        bool b => !b,
        int i => i == 0,
        string s => s.Length == 0,
        IEnumerable e => !e.GetEnumerator().MoveNext(),
        _ => false,
    };

    private static string Json(object? value) => value is AdminBypassJournal ? "journal" : JsonSerializer.Serialize(value);
}
