// src/Ecr.Infrastructure/Integration/DataSourceCredentialResolver.cs
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Integration;

/// <summary>
/// Source credentials under DataProtection (P-1126-SRCCRED, R-23): its own purpose, the key ring is the same as in
/// the application (<c>sec.DataProtectionKey</c>).
/// </summary>
/// <remarks>
/// ⛔ Do not rename <see cref="Purpose"/>: blobs encrypted under the old purpose would stop being readable, and
/// all UserPassword sources would become <c>credentialsUnreadable</c>.
/// </remarks>
public sealed class DataSourceCredentialResolver(IDataProtectionProvider provider) : IDataSourceCredentialResolver
{
    /// <summary>DataProtection purpose — separate from SMTP and channel secrets.</summary>
    public const string Purpose = "Ecr.DataSource.Credential.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    /// <inheritdoc />
    public byte[] Protect(SecretString password)
    {
        ArgumentNullException.ThrowIfNull(password);

        return _protector.Protect(Encoding.UTF8.GetBytes(password.Reveal()));
    }

    /// <inheritdoc />
    public ResolvedCredentials? Resolve(DataSource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        // ⛔ Windows (and rows existing before the migration) — no Unprotect at all (AC-R).
        if (source.AuthMode != SourceAuthMode.UserPassword)
        {
            return null;
        }

        if (source.PasswordProtected is not { Length: > 0 } blob || string.IsNullOrEmpty(source.UserName))
        {
            throw new CredentialsUnreadableException(source.Code);
        }

        try
        {
            return new ResolvedCredentials(source.UserName, new SecretString(Encoding.UTF8.GetString(_protector.Unprotect(blob))));
        }
        catch (CryptographicException)
        {
            // ⛔ Neither the blob nor the DataProtection exception text goes outside: only "re-enter the password" (R-03).
            throw new CredentialsUnreadableException(source.Code);
        }
    }
}

/// <summary>
/// Marker of authentication failure with a stored password (R-03): a single <c>UPDATE</c>, only for a UserPassword source.
/// </summary>
/// <remarks>⚠ Outside EF tracking: the adapter sets the marker in the middle of a collection, not in the source save transaction.</remarks>
public sealed class DataSourceCredentialRejections(Persistence.EcrDbContext db, Domain.Abstractions.IClock clock)
    : IDataSourceCredentialRejections
{
    /// <inheritdoc />
    public async Task ReportRejectedAsync(DataSource source, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);

        var now = clock.UtcNow;
        var id = source.Id;
        var version = source.RowVersion;

        // ⛔ L3: and the row version — a password replaced while the run was in progress does not get the marker.
        await db.DataSources
            .Where(s => s.Id == id && s.RowVersion == version && s.AuthMode == SourceAuthMode.UserPassword)
            .ExecuteUpdateAsync(setters => setters.SetProperty(s => s.CredentialsRejectedAt, now), ct)
            .ConfigureAwait(false);
    }
}
