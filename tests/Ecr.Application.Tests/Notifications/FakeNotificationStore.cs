// tests/Ecr.Application.Tests/Notifications/FakeNotificationStore.cs
using Ecr.Application.Common;
using Ecr.Application.Notifications;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Notifications;

namespace Ecr.Application.Tests.Notifications;

/// <summary>
/// Сховище сповіщень у пам'яті — спільне для тестів каналів і правил
/// (<c>BE-33</c>).
/// </summary>
/// <remarks>
/// ⚠ Спільне навмисно: два майже однакові подвійники розходяться на третьому
/// методі, і тоді один із двох наборів перевіряє вже не ту поведінку.
/// </remarks>
internal sealed class FakeNotificationStore : INotificationStore
{
    public List<NotificationChannel> Channels { get; } = [];

    public List<NotificationRule> Rules { get; } = [];

    public List<NotificationDeliveryView> Deliveries { get; } = [];

    /// <summary>Скільки правил «прибрало» видалення каналу.</summary>
    public int RuleCount { get; set; }

    public Task<IReadOnlyList<NotificationChannel>> ListChannelsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<NotificationChannel>>(Channels);

    public Task<NotificationChannel?> FindChannelAsync(int id, CancellationToken ct)
        => Task.FromResult(Channels.Find(c => c.Id == id));

    public Task<bool> IsChannelNameTakenAsync(string name, int? exceptChannelId, CancellationToken ct)
        => Task.FromResult(Channels.Exists(c => c.Name == name && c.Id != exceptChannelId));

    public void AddChannel(NotificationChannel channel)
    {
        typeof(NotificationChannel).GetProperty(nameof(NotificationChannel.Id))!.SetValue(channel, Channels.Count + 1);
        Channels.Add(channel);
    }

    /// <summary>Ролі-адресати каналів у пам'яті.</summary>
    public Dictionary<int, List<int>> ChannelRoles { get; } = [];

    /// <summary>Які ролі «існують» для перевірки в обробнику.</summary>
    public HashSet<int> ExistingRoles { get; } = [1, 2, 3];

    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListChannelRolesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<int, IReadOnlyList<int>>>(
            ChannelRoles.ToDictionary(p => p.Key, p => (IReadOnlyList<int>)[.. p.Value]));

    public Task<IReadOnlyList<int>> ChannelRoleIdsAsync(int channelId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<int>>(ChannelRoles.TryGetValue(channelId, out var ids) ? [.. ids] : []);

    public Task<int> CountExistingRolesAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct)
        => Task.FromResult(roleIds.Count(ExistingRoles.Contains));

    public Task ReplaceChannelRolesAsync(int channelId, IReadOnlyCollection<int> roleIds, CancellationToken ct)
    {
        ChannelRoles[channelId] = [.. roleIds];

        return Task.CompletedTask;
    }

    public Task<int> RemoveChannelWithRulesAsync(NotificationChannel channel, CancellationToken ct)
    {
        Channels.Remove(channel);

        return Task.FromResult(RuleCount);
    }

    public Task<IReadOnlyList<NotificationRule>> ListRulesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<NotificationRule>>([.. Rules]);

    public void AddRule(NotificationRule rule) => Rules.Add(rule);

    /// <summary>✎ fx-workflow-mail-silent: що повертає «адресати без пошти».</summary>
    public NotificationMailAudience Audience { get; set; } = new(0, 0);

    public Task<NotificationMailAudience> MailAudienceAsync(CancellationToken ct) => Task.FromResult(Audience);

    /// <remarks>
    /// ⚠ Порівняння за ПОСИЛАННЯМ, не через <c>Contains</c>: <c>Entity.Equals</c>
    /// віддає <c>false</c> усьому незбереженому (<c>IsPersisted</c>), тож
    /// подвійник із нульовими ідентифікаторами не видалив би нічого — і тест на
    /// ідемпотентність падав би з вини подвійника, а не коду.
    /// </remarks>
    public void RemoveRules(IEnumerable<NotificationRule> rules)
    {
        var doomed = rules.ToList();

        Rules.RemoveAll(r => doomed.Exists(d => ReferenceEquals(d, r)));
    }

    /// <summary>Сторінка журналу: курсор у подвійнику не потрібен — його стереже тест бази.</summary>
    /// <remarks>
    /// ⚠ Фільтр подвійник застосовує САМ — інакше тест обробника доводив би
    /// фільтрацію власною заглушкою. Що фільтр справді доходить до бази,
    /// стереже <c>NotificationRulesControllerTests</c> на живому SQL Server.
    /// </remarks>
    public Task<PagedResult<NotificationDeliveryView>> ReadDeliveriesAsync(
        CursorRequest page, NotificationDeliveryFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(filter);

        var matching = Deliveries
            .Where(d => filter.ChannelId is not { } channel || d.ChannelId == channel)
            .Where(d => filter.Status is not { } status || d.Status == status);

        return Task.FromResult(new PagedResult<NotificationDeliveryView>(
            [.. matching.Take(page.Limit)], NextCursor: null, TotalCount: null));
    }
}
