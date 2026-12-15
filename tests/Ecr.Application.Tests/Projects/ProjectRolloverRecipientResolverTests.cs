// tests/Ecr.Application.Tests/Projects/ProjectRolloverRecipientResolverTests.cs
using Ecr.Application.Ports;
using Ecr.Application.Projects.Rollover;
using Xunit;

namespace Ecr.Application.Tests.Projects;

/// <summary>
/// ✎ project-window (етап 6, §9 п.2): хто отримує сповіщення переходу року — усі гілки розв'язувача.
/// </summary>
/// <remarks>
/// Мутації (локально, перевірено 14.12): системні типові не читаються (<c>ListAsync(null)</c> → інший проєкт) — червоний
/// «Порожній перелік проєкту бере системні»; активність власника не перевіряється — червоний «Без активного власника…»;
/// канали одного користувача беруться з останнього рядка, а не «або» — червоний перший тест.
/// </remarks>
public sealed class ProjectRolloverRecipientResolverTests
{
    private const int ProjectId = 7;

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Перелік_проєкту_дає_користувачів_і_носіїв_ролей_з_обєднаними_каналами_без_неактивних()
    {
        var store = new FakeStore
        {
            Project = [new(10, null, Email: true, MyTasks: false), new(11, null, true, true), new(null, 500, false, true)],
            Users = { [10] = true, [11] = false, [12] = true, [99] = true },
            Holders = { [500] = [10, 12] },
            Owner = 99,
        };

        var result = await new ProjectRolloverRecipientResolver(store).ResolveAsync(ProjectId, CancellationToken.None);

        Assert.Equal(ProjectRolloverRecipientSource.Project, result.Source);
        Assert.Equal(
            [new ProjectRolloverRecipient(10, Email: true, MyTasks: true), new ProjectRolloverRecipient(12, false, true)],
            result.Users);

        // ⛔ Область ролі — у ЦЬОМУ проєкті.
        Assert.All(store.HolderCalls, c => Assert.Equal(ProjectId, c.ProjectId));
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Порожній_перелік_проєкту_бере_системні_типові()
    {
        var store = new FakeStore
        {
            System = [new(20, null, true, false)],
            Users = { [20] = true, [99] = true },
            Owner = 99,
        };

        var result = await new ProjectRolloverRecipientResolver(store).ResolveAsync(ProjectId, CancellationToken.None);

        Assert.Equal(ProjectRolloverRecipientSource.System, result.Source);
        Assert.Equal([new ProjectRolloverRecipient(20, true, false)], result.Users);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Без_переліків_отримує_власник_обома_каналами()
    {
        var store = new FakeStore { Users = { [99] = true }, Owner = 99, ManageRoles = [1], Holders = { [1] = [5] } };

        var result = await new ProjectRolloverRecipientResolver(store).ResolveAsync(ProjectId, CancellationToken.None);

        Assert.Equal(ProjectRolloverRecipientSource.Owner, result.Source);
        Assert.Equal([new ProjectRolloverRecipient(99, true, true)], result.Users);
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Перелік_що_нікого_активного_не_дав_переходить_на_власника()
    {
        var store = new FakeStore
        {
            Project = [new(10, null, true, true), new(null, 500, true, true)],
            Users = { [10] = false, [99] = true },
            Holders = { [500] = [] },
            Owner = 99,
        };

        var result = await new ProjectRolloverRecipientResolver(store).ResolveAsync(ProjectId, CancellationToken.None);

        Assert.Equal(ProjectRolloverRecipientSource.Owner, result.Source);
        Assert.Equal([99], result.Users.Select(u => u.UserId));
    }

    [Theory]
    [Trait("Requirement", "project-window")]
    [InlineData(true)]  // власника немає
    [InlineData(false)] // власник неактивний
    public async Task Без_активного_власника_отримують_носії_ролей_з_керуванням_проєктом(bool noOwner)
    {
        var store = new FakeStore
        {
            Users = { [99] = false },
            Owner = noOwner ? null : 99,
            ManageRoles = [1, 2],
            Holders = { [1] = [30, 31], [2] = [31, 32] },
        };

        var result = await new ProjectRolloverRecipientResolver(store).ResolveAsync(ProjectId, CancellationToken.None);

        Assert.Equal(ProjectRolloverRecipientSource.ManageRole, result.Source);
        Assert.Equal([30, 31, 32], result.Users.Select(u => u.UserId));
        Assert.All(result.Users, u => Assert.True(u.Email && u.MyTasks));
        Assert.Equal(ProjectRolloverRecipientResolver.ManagePermission, store.PermissionAsked);
        Assert.Contains(store.HolderCalls, c => c.ProjectId == ProjectId && c.RoleIds.SequenceEqual([1, 2]));
    }

    [Fact]
    [Trait("Requirement", "project-window")]
    public async Task Нікого_немає_взагалі_порожньо_без_винятку()
    {
        var result = await new ProjectRolloverRecipientResolver(new FakeStore())
            .ResolveAsync(ProjectId, CancellationToken.None);

        Assert.Equal(ProjectRolloverRecipientSource.ManageRole, result.Source);
        Assert.Empty(result.Users);
    }

    private sealed class FakeStore : IProjectRolloverRecipientStore
    {
        public List<ProjectRolloverRecipientEntry> Project { get; init; } = [];

        public List<ProjectRolloverRecipientEntry> System { get; init; } = [];

        /// <summary>Користувач → активний.</summary>
        public Dictionary<int, bool> Users { get; } = [];

        /// <summary>Роль → носії, чиє призначення діє в проєкті.</summary>
        public Dictionary<int, int[]> Holders { get; } = [];

        public int? Owner { get; init; }

        public List<int> ManageRoles { get; init; } = [];

        public string? PermissionAsked { get; private set; }

        public List<(int[] RoleIds, int ProjectId)> HolderCalls { get; } = [];

        public Task<IReadOnlyList<ProjectRolloverRecipientEntry>> ListAsync(int? projectId, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ProjectRolloverRecipientEntry>>(projectId is null ? System : Project);

        public Task<int?> OwnerAsync(int projectId, CancellationToken ct) => Task.FromResult(Owner);

        public Task<IReadOnlyList<ProjectRolloverUserCard>> UsersAsync(IReadOnlyCollection<int> userIds, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<ProjectRolloverUserCard>>(
            [
                .. userIds.Where(Users.ContainsKey)
                    .Select(id => new ProjectRolloverUserCard(id, "u" + id, "User " + id, null, Users[id])),
            ]);

        public Task<IReadOnlyList<int>> RoleHoldersAsync(IReadOnlyCollection<int> roleIds, int projectId, CancellationToken ct)
        {
            HolderCalls.Add(([.. roleIds], projectId));
            return Task.FromResult<IReadOnlyList<int>>([.. roleIds.SelectMany(r => Holders.GetValueOrDefault(r) ?? [])]);
        }

        public Task<IReadOnlyList<int>> RolesWithPermissionAsync(string permissionCode, CancellationToken ct)
        {
            PermissionAsked = permissionCode;
            return Task.FromResult<IReadOnlyList<int>>(ManageRoles);
        }

        public Task ReplaceAsync(int? projectId, IReadOnlyList<ProjectRolloverRecipientEntry> entries, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<int> CopyAsync(int fromProjectId, int toProjectId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProjectRolloverRoleCard>> RolesAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> TemplatesWithNewerVersionAsync(int projectId, CancellationToken ct)
            => throw new NotSupportedException();

        public string ProjectLink(int projectId) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProjectRolloverUserCard>> SearchUsersAsync(string? text, int limit, bool matchEmail, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
