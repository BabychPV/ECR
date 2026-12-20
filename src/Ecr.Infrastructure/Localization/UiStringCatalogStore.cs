using System.Data;
using System.Runtime.CompilerServices;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Caching;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Infrastructure.Localization;

/// <summary>
/// UI string catalog over <c>sys_ecr.UiString</c> (FV-14.9, D-95).
/// </summary>
/// <remarks>
/// ⚠ The table lives outside the EF model: it is not a domain model but a string reference,
/// read as a per-language slice and cached by <c>ETag</c>. So direct
/// ADO is used here, and the table is created by the <c>08-system-tables.sql</c> script, not a migration.
/// </remarks>
public sealed class UiStringCatalogStore(EcrDbContext db, IMemoryCache memory) : IUiStringCatalog
{
    /// <summary>
    /// Cache entry lifetime ceiling.
    /// </summary>
    /// <remarks>
    /// Invalidation is not needed: the version is part of the key, so an edit changes the key
    /// rather than corrupting an existing one (the same scheme as with metadata, D-16). The ceiling is needed
    /// only so that slices of old versions do not live in memory until restart.
    /// </remarks>
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>Cache key of the list of enabled languages (L1-02; PSS-29 — also for the public initial state).</summary>
    internal const string EnabledLanguagesKey = "ui:languages:enabled";

    /// <summary>Memo key of the current catalog revision (PSS-29).</summary>
    internal const string RevisionKey = "ui:revision";

    /// <summary>
    /// How long the list of enabled languages lives in the cache.
    /// </summary>
    /// <remarks>
    /// A minute: languages are enabled rarely (only by seed — the application does not write the language registry), and without a cache every anonymous
    /// request with a made-up language would hit the database again — exactly what L1-02 protects against.
    /// </remarks>
    private static readonly TimeSpan EnabledLanguagesLifetime = TimeSpan.FromMinutes(1);

    /// <summary>Revision memo window — the same 5 s as in <c>MetadataCache</c> and <c>SecurityStampValidator</c> (`RD-05`).</summary>
    internal static readonly TimeSpan RevisionWindow = CacheLifetimes.DefaultRevision;

    /// <summary>Flights per cache store: test hosts each have their own store and must not share builds.</summary>
    private static readonly ConditionalWeakTable<IMemoryCache, SingleFlight<object>> Flights = new();

    /// <summary>Compare-and-write of the revision memo (<see cref="RememberRevision"/>).</summary>
    private static readonly Lock RevisionGate = new();

    /// <inheritdoc />
    public Task<UiStringCatalog> GetAsync(string languageCode, CancellationToken ct)
        => LoadAsync(languageCode, scope: null, ct);

    /// <inheritdoc />
    public Task<UiStringCatalog> GetScopedAsync(string languageCode, UiStringScope scope, CancellationToken ct)
        => LoadAsync(languageCode, scope, ct);

    /// <inheritdoc />
    /// <remarks>⚠ A fresh read (the translation import checks the revision) — and incidentally refreshes the hot-path memo.</remarks>
    public async Task<int> GetRevisionAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var revision = await ReadRevisionAsync(connection, ct).ConfigureAwait(false);
        RememberRevision(revision);
        return revision;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ PSS-29: from the cache for <see cref="EnabledLanguagesLifetime"/> and with a single flight. This is the read of the anonymous
    /// <c>GET /api/v1/public/bootstrap</c> (every opening of the sign-in screen) — without a cache it went to the database every time.
    /// </remarks>
    public async Task<IReadOnlyList<LanguageDto>> ListLanguagesAsync(CancellationToken ct)
    {
        if (memory.TryGetValue(EnabledLanguagesKey, out IReadOnlyList<LanguageDto>? cached) && cached is not null)
        {
            return cached;
        }

        var connectionString = ConnectionString;
        var built = await Flight
            .RunAsync(
                EnabledLanguagesKey,
                async token =>
                {
                    if (memory.TryGetValue(EnabledLanguagesKey, out IReadOnlyList<LanguageDto>? ready)
                        && ready is not null)
                    {
                        return ready;
                    }

                    var languages = await ReadLanguagesAsync(connectionString, token).ConfigureAwait(false);
                    memory.Set(EnabledLanguagesKey, languages, EnabledLanguagesLifetime);
                    return languages;
                },
                ct)
            .ConfigureAwait(false);

        return (IReadOnlyList<LanguageDto>)built;
    }

    /// <summary>Reads enabled languages from the registry.</summary>
    private static async Task<IReadOnlyList<LanguageDto>> ReadLanguagesAsync(
        string connectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();

        // ⚠ Only enabled ones: a disabled language stays in the table together with its
        // translations, but offering it in the name field would mean creating
        // texts nobody will see.
        command.CommandText =
            "SELECT Code, NameNative, IsDefault FROM sys_ecr.Language "
            + "WHERE IsActive = 1 ORDER BY Ordinal;";

        var result = new List<LanguageDto>();

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(new LanguageDto(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2)));
        }

        // An instance shared by all requests — read-only.
        return result.AsReadOnly();
    }

    /// <inheritdoc />
    /// <remarks>
    /// The same rule that the client applied to catalogs (<c>useTranslatedLanguages</c>): the language has a row that
    /// the default language does not, or whose text differs from it. ⚠ The comparison is byte-wise
    /// (<c>Latin1_General_BIN2</c>): an edit of case only is also a translation, as with string comparison in the client.
    /// </remarks>
    public async Task<IReadOnlySet<string>?> ListTranslatedLanguagesAsync(CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT l.Code FROM sys_ecr.Language l "
            + "WHERE l.IsActive = 1 AND l.IsDefault = 0 AND EXISTS ("
            + "SELECT 1 FROM sys_ecr.UiString s "
            + "LEFT JOIN sys_ecr.UiString d ON d.[Key] = s.[Key] "
            + "AND d.LanguageCode = (SELECT TOP (1) Code FROM sys_ecr.Language WHERE IsDefault = 1) "
            + "WHERE s.LanguageCode = l.Code "
            + "AND (d.[Key] IS NULL OR s.Value COLLATE Latin1_General_BIN2 <> d.Value COLLATE Latin1_General_BIN2));";

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result.Add(reader.GetString(0));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<string> ResolveLanguageAsync(string languageCode, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(languageCode))
        {
            return UiStringResolver.DefaultLanguage;
        }

        // ⚠ The same cached list as in the public initial state: one entry, one freshness window.
        var enabled = await ListLanguagesAsync(ct).ConfigureAwait(false);

        // The code from the REGISTRY is returned, not from the request: "RU" and "ru" — one cache entry.
        return enabled
                   .Select(l => l.Code)
                   .FirstOrDefault(code => string.Equals(code, languageCode, StringComparison.OrdinalIgnoreCase))
               ?? UiStringResolver.DefaultLanguage;
    }

    /// <inheritdoc />
    public async Task<string?> FindKeyAsync(string key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // The same comparison (column collation) as in the UPDATE in SetAsync.
        command.CommandText = "SELECT TOP (1) [Key] FROM sys_ecr.UiString WHERE [Key] = @key;";
        command.Parameters.AddWithValue("@key", key);

        var raw = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);

        return raw as string;
    }

    /// <inheritdoc />
    public async Task<UiStringWriteResult> SetAsync(UiStringWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);

        UiStringScope? previous;
        await using (var upsert = connection.CreateCommand())
        {
            upsert.Transaction = transaction;

            // OUTPUT deleted.Scope gives the PREVIOUS scope in the same statement:
            // a separate read before the write would show a state that by the time of
            // the write might already have changed.
            upsert.CommandText = """
                DECLARE @prev TABLE (Scope tinyint NOT NULL);

                -- UPDLOCK+SERIALIZABLE: діапазонне блокування ключа — два одночасні записи НОВОГО ключа інакше проходять
                -- обидва повз UPDATE до INSERT (порушення PK_UiString, 500); тепер другий чекає й оновлює наявний рядок.
                UPDATE sys_ecr.UiString WITH (UPDLOCK, SERIALIZABLE)
                   SET Value = @value, Scope = @scope,
                       ModifiedAt = @at, ModifiedByUserId = @user
                OUTPUT deleted.Scope INTO @prev
                 WHERE [Key] = @key AND LanguageCode = @lang;

                IF NOT EXISTS (SELECT 1 FROM @prev)
                    INSERT sys_ecr.UiString ([Key], LanguageCode, Value, Scope, ModifiedAt, ModifiedByUserId)
                    VALUES (@key, @lang, @value, @scope, @at, @user);

                SELECT TOP (1) Scope FROM @prev;
                """;

            upsert.Parameters.AddWithValue("@key", write.Key);
            upsert.Parameters.AddWithValue("@lang", write.LanguageCode);
            upsert.Parameters.AddWithValue("@value", write.Value);
            upsert.Parameters.AddWithValue("@scope", (byte)write.Scope);
            upsert.Parameters.AddWithValue("@at", write.ModifiedAt);
            upsert.Parameters.AddWithValue("@user", (object?)write.ModifiedByUserId ?? DBNull.Value);

            var raw = await upsert.ExecuteScalarAsync(ct).ConfigureAwait(false);
            previous = raw is null or DBNull ? null : (UiStringScope)Convert.ToByte(raw, provider: null);
        }

        int revision;
        await using (var bump = connection.CreateCommand())
        {
            bump.Transaction = transaction;

            // ⚠ The increment and reading of the new version — ONE statement with OUTPUT
            // (R-B7). Two administrators editing a translation at the same time would otherwise
            // get the same version, and the second ETag would match the first with
            // different content.
            bump.CommandText = """
                UPDATE sys_ecr.UiStringRevision
                   SET Revision = Revision + 1, ModifiedAt = @at
                OUTPUT inserted.Revision
                 WHERE Id = 1;
                """;
            bump.Parameters.AddWithValue("@at", write.ModifiedAt);

            var raw = await bump.ExecuteScalarAsync(ct).ConfigureAwait(false);
            revision = raw is null or DBNull ? 0 : Convert.ToInt32(raw, provider: null);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);

        // ⚠ The hot-path memo — immediately: the terminologist sees their edit without the freshness window.
        RememberRevision(revision);

        return new UiStringWriteResult(revision, previous);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ No cache: this is the terminologist's screen, not the path of every request, and it
    /// is obliged to show the just-saved translation.
    /// </remarks>
    public async Task<IReadOnlyList<UiStringRawRow>> ListRawAsync(string languageCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var defaults = await ReadStringsAsync(connection, UiStringResolver.DefaultLanguage, scope: null, ct)
            .ConfigureAwait(false);
        var requested =
            string.Equals(languageCode, UiStringResolver.DefaultLanguage, StringComparison.OrdinalIgnoreCase)
                ? defaults
                : await ReadStringsAsync(connection, languageCode, scope: null, ct).ConfigureAwait(false);

        // ✎ C-01: "changed" — only for a translation (not the default language) written by a human.
        IReadOnlySet<string>? customized = null;
        if (!string.Equals(languageCode, UiStringResolver.DefaultLanguage, StringComparison.OrdinalIgnoreCase))
        {
            await using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT [Key] FROM sys_ecr.UiString WHERE LanguageCode = @lang AND ModifiedByUserId IS NOT NULL AND Value <> N'';";
            command.Parameters.AddWithValue("@lang", languageCode);

            var keys = new HashSet<string>(StringComparer.Ordinal);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                keys.Add(reader.GetString(0));
            }

            customized = keys;
        }

        return UiStringResolver.ComposeRaw(defaults, requested, customized);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UiStringExportRow>> ListForExportAsync(string languageCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        // An empty translation = absent, as in ComposeRaw.
        command.CommandText = """
            SELECT e.[Key], e.Scope, e.Value, NULLIF(t.Value, N''),
                   CASE WHEN t.Value <> N'' THEN t.ModifiedAt END
              FROM sys_ecr.UiString e
              LEFT JOIN sys_ecr.UiString t ON t.[Key] = e.[Key] AND t.LanguageCode = @lang
             WHERE e.LanguageCode = @default
             ORDER BY e.[Key];
            """;
        command.Parameters.AddWithValue("@lang", languageCode);
        command.Parameters.AddWithValue("@default", UiStringResolver.DefaultLanguage);

        var rows = new List<UiStringExportRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new UiStringExportRow(
                reader.GetString(0),
                (UiStringScope)reader.GetByte(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetDateTime(4)));
        }

        // The order is ordinal, as in ComposeRaw, not by the database collation.
        return [.. rows.OrderBy(r => r.Key, StringComparer.Ordinal)];
    }

    /// <inheritdoc />
    public async Task<int> SetManyAsync(IReadOnlyList<UiStringWrite> writes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(writes);

        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);

        if (writes.Count == 0)
        {
            var current = await ReadRevisionAsync(connection, ct).ConfigureAwait(false);
            RememberRevision(current);
            return current;
        }

        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.ReadCommitted, ct).ConfigureAwait(false);

        foreach (var write in writes)
        {
            await using var upsert = connection.CreateCommand();
            upsert.Transaction = transaction;
            upsert.CommandText = """
                UPDATE sys_ecr.UiString WITH (UPDLOCK, SERIALIZABLE)
                   SET Value = @value, Scope = @scope, ModifiedAt = @at, ModifiedByUserId = @user
                 WHERE [Key] = @key AND LanguageCode = @lang;
                IF @@ROWCOUNT = 0
                    INSERT sys_ecr.UiString ([Key], LanguageCode, Value, Scope, ModifiedAt, ModifiedByUserId)
                    VALUES (@key, @lang, @value, @scope, @at, @user);
                """;
            upsert.Parameters.AddWithValue("@key", write.Key);
            upsert.Parameters.AddWithValue("@lang", write.LanguageCode);
            upsert.Parameters.AddWithValue("@value", write.Value);
            upsert.Parameters.AddWithValue("@scope", (byte)write.Scope);
            upsert.Parameters.AddWithValue("@at", write.ModifiedAt);
            upsert.Parameters.AddWithValue("@user", (object?)write.ModifiedByUserId ?? DBNull.Value);
            await upsert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        int revision;
        await using (var bump = connection.CreateCommand())
        {
            bump.Transaction = transaction;
            bump.CommandText = """
                UPDATE sys_ecr.UiStringRevision
                   SET Revision = Revision + 1, ModifiedAt = @at
                OUTPUT inserted.Revision
                 WHERE Id = 1;
                """;
            bump.Parameters.AddWithValue("@at", writes[0].ModifiedAt);
            var raw = await bump.ExecuteScalarAsync(ct).ConfigureAwait(false);
            revision = raw is null or DBNull ? 0 : Convert.ToInt32(raw, provider: null);
        }

        await transaction.CommitAsync(ct).ConfigureAwait(false);
        RememberRevision(revision);
        return revision;
    }

    /// <inheritdoc />
    public async Task<bool> LanguageExistsAsync(string languageCode, CancellationToken ct)
    {
        await using var connection = new SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sys_ecr.Language WHERE Code = @lang;";
        command.Parameters.AddWithValue("@lang", languageCode);
        return Convert.ToInt32(await command.ExecuteScalarAsync(ct).ConfigureAwait(false), provider: null) > 0;
    }

    /// <summary>Reads a language slice from the cache or the database.</summary>
    /// <remarks>
    /// ⛔ PSS-29 (e2e RC #988): the hot path — WITHOUT the database. A connection was opened here and the revision read on EVERY
    /// request, even when the slice was in the cache; the anonymous sign-in screen pulls 3–5 such requests per load, so
    /// the database was "held" only by the per-address rate limit — which also took down the sign-in screen for everyone behind NAT. Now the revision is
    /// a memo for <see cref="RevisionWindow"/>, languages — for a minute, the slice — until the revision changes, and every read from the database
    /// goes in one flight (<see cref="SingleFlight{T}"/>) per key: however many requests come from any number of
    /// addresses, the database sees ≤ 1 revision read per window and ≤ 1 slice build per (language, scope, revision).
    /// </remarks>
    private async Task<UiStringCatalog> LoadAsync(string languageCode, UiStringScope? scope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageCode);

        // ⛔ L1-02: the cache key is only the code of an enabled language. An unknown language
        // is served with the default language record, not a new key.
        languageCode = await ResolveLanguageAsync(languageCode, ct).ConfigureAwait(false);

        var revision = await CurrentRevisionAsync(ct).ConfigureAwait(false);

        // The key {lang}:{scope}:{revision} — a new version gives a new key, so
        // invalidation is not needed and two instances will not diverge.
        var key = $"ui:{languageCode}:{scope?.ToString() ?? "all"}:{revision}";
        if (memory.TryGetValue(key, out UiStringCatalog? cached) && cached is not null)
        {
            return cached;
        }

        var connectionString = ConnectionString;
        var built = await Flight
            .RunAsync(
                key,
                async token =>
                {
                    if (memory.TryGetValue(key, out UiStringCatalog? ready) && ready is not null)
                    {
                        return ready;
                    }

                    await using var connection = new SqlConnection(connectionString);
                    await connection.OpenAsync(token).ConfigureAwait(false);

                    var requested = await ReadStringsAsync(connection, languageCode, scope, token)
                        .ConfigureAwait(false);

                    // The fallback is read only when the language is NOT the default —
                    // otherwise every English request would cost two queries.
                    var defaults =
                        string.Equals(languageCode, UiStringResolver.DefaultLanguage, StringComparison.OrdinalIgnoreCase)
                            ? requested
                            : await ReadStringsAsync(connection, UiStringResolver.DefaultLanguage, scope, token)
                                .ConfigureAwait(false);

                    var catalog = new UiStringCatalog(
                        languageCode, revision, UiStringResolver.Compose(defaults, requested));

                    memory.Set(key, catalog, Lifetime);
                    return catalog;
                },
                ct)
            .ConfigureAwait(false);

        return (UiStringCatalog)built;
    }

    /// <summary>The current catalog revision — memoized for <see cref="RevisionWindow"/>.</summary>
    /// <remarks>
    /// ⚠ The cost is stated plainly (as in <c>MetadataCache</c>, `RD-05`): a translation edit on ANOTHER node reaches here
    /// within ≤ 5 s. On this node — immediately: the write puts the new revision into the memo itself (<see cref="RememberRevision"/>).
    /// </remarks>
    private async Task<int> CurrentRevisionAsync(CancellationToken ct)
    {
        if (memory.TryGetValue(RevisionKey, out int memoized))
        {
            return memoized;
        }

        var connectionString = ConnectionString;
        var built = await Flight
            .RunAsync(
                RevisionKey,
                async token =>
                {
                    if (memory.TryGetValue(RevisionKey, out int ready))
                    {
                        return ready;
                    }

                    await using var connection = new SqlConnection(connectionString);
                    await connection.OpenAsync(token).ConfigureAwait(false);
                    return RememberRevision(await ReadRevisionAsync(connection, token).ConfigureAwait(false));
                },
                ct)
            .ConfigureAwait(false);

        return (int)built;
    }

    /// <summary>Puts the revision into the memo if it is not older than the one already there.</summary>
    /// <remarks>
    /// ⛔ The revision only grows, so the merge is "the larger wins". Without this a read that started BEFORE a write and
    /// ended AFTER it would put the old revision back into the memo for a whole window — and the just-saved translation would not
    /// be visible even on the node where it was saved.
    /// </remarks>
    /// <param name="revision">The revision read or just written.</param>
    /// <returns>The revision lying in the memo after the merge.</returns>
    private int RememberRevision(int revision)
    {
        lock (RevisionGate)
        {
            if (memory.TryGetValue(RevisionKey, out int known) && known >= revision)
            {
                return known;
            }

            memory.Set(RevisionKey, revision, RevisionWindow);
            return revision;
        }
    }

    /// <summary>The connection string — a string, not a <c>DbContext</c>: a shared build may outlive the owner's scope.</summary>
    private string ConnectionString => db.Database.GetConnectionString()
        ?? throw new InvalidOperationException("Рядок з'єднання з базою не задано.");

    /// <summary>One flight per key — its own for each cache store (test hosts do not share builds among themselves).</summary>
    private SingleFlight<object> Flight => Flights.GetValue(memory, static _ => new SingleFlight<object>());

    private static async Task<int> ReadRevisionAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Revision FROM sys_ecr.UiStringRevision WHERE Id = 1;";

        var raw = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return raw is null or DBNull ? 0 : Convert.ToInt32(raw, provider: null);
    }

    private static async Task<Dictionary<string, string>> ReadStringsAsync(
        SqlConnection connection, string languageCode, UiStringScope? scope, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();

        // ⛔ `Private` is NOT "rows marked Private" but "everything visible
        // after sign-in", i.e. together with the public ones. Exact equality `Scope = 1`
        // (as it was before `A7-12`) meant that after a page reload by an already
        // authorized user `common.save` and error texts vanished:
        // nobody requests the public catalog in this scenario, and duplicating a
        // key in two scopes is prevented by `PK_UiString ([Key], LanguageCode)`.
        command.CommandText = scope is UiStringScope.Public
            ? "SELECT [Key], Value FROM sys_ecr.UiString WHERE LanguageCode = @lang AND Scope = 0;"
            : "SELECT [Key], Value FROM sys_ecr.UiString WHERE LanguageCode = @lang;";

        command.Parameters.AddWithValue("@lang", languageCode);

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            result[reader.GetString(0)] = reader.GetString(1);
        }

        return result;
    }
}
