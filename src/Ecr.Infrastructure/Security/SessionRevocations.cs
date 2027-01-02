using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Ecr.Infrastructure.Security;

/// <summary>
/// Відкликання ОДНОГО сеансу входу (PT2-1): після виходу через бездіяльність cookie цього сеансу і всі її копії
/// сервер відкидає, а інші сеанси того самого користувача живуть далі (D-471).
/// </summary>
/// <remarks>
/// ⚠ Власне з'єднання, а не <see cref="EcrDbContext"/> запиту: відкликання пишеться з перевірки cookie й з виходу,
/// поза транзакцією обробника, і не має відкотитися разом із нею.
///
/// ⚠ Кеш: «не відкликано» пам'ятається стільки ж, скільки штамп (<c>Auth:StampCacheSeconds</c>, 5 с) — інший вузол
/// дізнається про відкликання не пізніше цього строку; «відкликано» — до межі сеансу (назад воно не стає). Вузол, що
/// відкликав, знає одразу.
/// </remarks>
public sealed class SessionRevocations(
    EcrDbContext db, IMemoryCache cache, IConfiguration configuration, Domain.Abstractions.IClock clock)
{
    private static readonly TimeSpan DefaultCacheLifetime = TimeSpan.FromSeconds(5);

    private TimeSpan CacheLifetime
        => int.TryParse(configuration["Auth:StampCacheSeconds"], CultureInfo.InvariantCulture, out var seconds)
           && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : DefaultCacheLifetime;

    /// <summary>Чи відкликано сеанс.</summary>
    /// <param name="sessionId">Ідентифікатор сеансу з cookie.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<bool> IsRevokedAsync(Guid sessionId, CancellationToken ct)
    {
        var key = CacheKey(sessionId);
        if (cache.TryGetValue(key, out bool cached))
        {
            return cached;
        }

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ExpiresAt FROM sec.RevokedSession WHERE SessionId = @id;";
        command.Parameters.AddWithValue("@id", sessionId);

        var raw = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        if (raw is DateTime expiresAt)
        {
            Remember(key, expiresAt);
            return true;
        }

        var lifetime = CacheLifetime;
        if (lifetime > TimeSpan.Zero)
        {
            cache.Set(key, false, lifetime);
        }

        return false;
    }

    /// <summary>Відкликає сеанс; повторний виклик нічого не міняє. Заодно прибирає прострочені рядки.</summary>
    /// <param name="sessionId">Ідентифікатор сеансу з cookie.</param>
    /// <param name="userId">Власник сеансу.</param>
    /// <param name="expiresAt">Абсолютна межа сеансу (UTC).</param>
    /// <param name="reason">Причина: <c>idle-client</c> або <c>idle-server</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task RevokeAsync(Guid sessionId, int userId, DateTime expiresAt, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // ⚠ Прибирання тут же, малою порцією: окрема задача заради таблиці на десятки рядків була б зайвою.
        command.CommandText = """
            DELETE TOP (500) FROM sec.RevokedSession WHERE ExpiresAt < @now;

            INSERT sec.RevokedSession (SessionId, UserId, RevokedAt, ExpiresAt, Reason)
            SELECT @id, @user, @now, @expires, @reason
             WHERE NOT EXISTS (SELECT 1 FROM sec.RevokedSession WITH (UPDLOCK, HOLDLOCK) WHERE SessionId = @id);
            """;
        command.Parameters.AddWithValue("@id", sessionId);
        command.Parameters.AddWithValue("@user", userId);

        // The lifetime of a session is counted by the clock of the application: by that of the server a row could go while its cookie is valid.
        command.Parameters.Add("@now", System.Data.SqlDbType.DateTime2).Value = clock.UtcNow;
        command.Parameters.Add("@expires", System.Data.SqlDbType.DateTime2).Value = expiresAt;
        command.Parameters.AddWithValue("@reason", reason);

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        Remember(CacheKey(sessionId), expiresAt);
    }

    /// <summary>Ключ кешу стану сеансу.</summary>
    /// <param name="sessionId">Ідентифікатор сеансу.</param>
    public static string CacheKey(Guid sessionId) => "revoked-session:" + sessionId.ToString("N");

    private void Remember(string key, DateTime expiresAt)
    {
        var left = DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc) - clock.UtcNow;
        cache.Set(key, true, left > TimeSpan.FromMinutes(1) ? left : TimeSpan.FromMinutes(1));
    }
}
