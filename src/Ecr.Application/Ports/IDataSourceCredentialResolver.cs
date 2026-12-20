// src/Ecr.Application/Ports/IDataSourceCredentialResolver.cs
using Ecr.Application.Common;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>Source login and password at connection time (P-1126-SRCCRED, AC-3).</summary>
/// <remarks>⛔ The password is a <see cref="SecretString"/>: printing the record gives <c>***</c>, not the value.</remarks>
/// <param name="UserName">Login.</param>
/// <param name="Password">Password.</param>
public sealed record ResolvedCredentials(string UserName, SecretString Password);

/// <summary>
/// Source credentials: encrypting the password before writing and decrypting at connection time (P-1126-SRCCRED, R-23).
/// </summary>
/// <remarks>
/// ⛔ A port, not DataProtection in adapters: adapters (<c>Ecr.Adapters.*</c>) do not know ASP.NET DataProtection, just as
/// today they do not know where <see cref="ISecretProvider"/> gets values. The implementation is in Infrastructure, with a separate
/// purpose (<c>Ecr.DataSource.Credential.v1</c>), not the one used for SMTP or channels.
/// <para>
/// ⛔ Decryption only at connection time (adapter, connection check). The API never decrypts: it only needs
/// <see cref="DataSource.HasPassword"/>.
/// </para>
/// </remarks>
public interface IDataSourceCredentialResolver
{
    /// <summary>Encrypts the password before writing to <c>ext.DataSource.PasswordProtected</c>.</summary>
    /// <param name="password">Password.</param>
    public byte[] Protect(SecretString password);

    /// <summary>
    /// Credentials for the connection: <c>null</c> — the source uses Windows login (no credentials needed).
    /// </summary>
    /// <param name="source">Source.</param>
    /// <exception cref="CredentialsUnreadableException">
    /// UserPassword, and there is no password or it cannot be decrypted (key ring after a database restore).
    /// </exception>
    public ResolvedCredentials? Resolve(DataSource source);
}

/// <summary>
/// The stored source password cannot be read: there is no blob or DataProtection cannot decrypt it (R-03,
/// <c>credentialsUnreadable</c>). Not a 500 and not "other": the person must enter the password again.
/// </summary>
/// <param name="code">Код джерела.</param>
public sealed class CredentialsUnreadableException(string code)
    : Errors.SourceAuthenticationException(
        Domain.Errors.ErrorCodes.SourceAuthenticationRefused,
        $"Збережений пароль джерела «{code}» не читається: введіть його заново.",
        new Dictionary<string, object?> { ["messageKey"] = MessageKey, ["code"] = code })
{
    /// <summary>Ключ каталогу.</summary>
    public const string MessageKey = "err.ECR-INT-0502.credentialsUnreadable";
}

/// <summary>
/// The source has already refused authentication with the stored password (<c>CredentialsRejectedAt</c>, R-03,
/// <c>credentialsRejected</c>): collection and check by id do not open a connection until the password is replaced — protecting the
/// account from lockout.
/// </summary>
/// <param name="code">Код джерела.</param>
public sealed class CredentialsRejectedException(string code)
    : Errors.SourceAuthenticationException(
        Domain.Errors.ErrorCodes.SourceAuthenticationRefused,
        $"Джерело «{code}» уже відхилило збережений пароль: до заміни пароля з'єднання не відкривається.",
        new Dictionary<string, object?> { ["messageKey"] = MessageKey, ["code"] = code })
{
    /// <summary>Ключ каталогу.</summary>
    public const string MessageKey = "err.ECR-INT-0502.credentialsRejected";
}

/// <summary>Marks an authentication refusal with the stored password (<c>CredentialsRejectedAt</c>, R-03).</summary>
public interface IDataSourceCredentialRejections
{
    /// <summary>
    /// Sets the refusal mark on a source in UserPassword mode — only if the row is THE SAME one the run loaded (L3):
    /// an in-flight run does not mark a password that was just replaced.
    /// </summary>
    /// <param name="source">Source the connection was opened with (its <c>Id</c> and <c>RowVersion</c>).</param>
    /// <param name="ct">Cancellation.</param>
    public Task ReportRejectedAsync(DataSource source, CancellationToken ct);
}

/// <summary>
/// Resets the driver's connection pools after credentials are replaced or erased (R-20): an open connection with the old password
/// must not live on in the process pool.
/// </summary>
public interface IConnectionPoolReset
{
    /// <summary>Resets the pool.</summary>
    public void Reset();
}

/// <summary>
/// Connection check from an UNSAVED configuration (P-1126-SRCCRED §13.1): the adapter opens a connection by an ephemeral
/// entity and credentials from the body — through the same substitution point as collection.
/// </summary>
public interface IExternalConnectionProbe
{
    /// <summary>Adapter transport.</summary>
    public Domain.Enums.ExternalTransport Transport { get; }

    /// <summary>Opens and closes a connection; a refusal is an exception, as in collection.</summary>
    /// <param name="spec">Ephemeral (unsaved) entity.</param>
    /// <param name="credentials">Credentials; <c>null</c> — Windows.</param>
    /// <param name="ct">Cancellation.</param>
    public Task ProbeAsync(DataSource spec, ResolvedCredentials? credentials, CancellationToken ct);
}
