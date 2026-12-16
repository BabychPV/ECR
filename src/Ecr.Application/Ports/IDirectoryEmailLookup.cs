// src/Ecr.Application/Ports/IDirectoryEmailLookup.cs
namespace Ecr.Application.Ports;

/// <summary>Чим скінчився пошук адреси в каталозі.</summary>
public enum DirectoryEmailOutcome
{
    /// <summary>Атрибут <c>mail</c> знайдено.</summary>
    Found,

    /// <summary>Запис є, а <c>mail</c> порожній (чи запису за SID немає).</summary>
    NotFound,

    /// <summary>Синхронізацію вимкнено конфігурацією (<c>Auth:Windows:SyncEmailFromDirectory</c>).</summary>
    Disabled,

    /// <summary>Каталог недоступний: машина не в домені, збій LDAP, тайм-аут.</summary>
    Unavailable,
}

/// <summary>Результат пошуку адреси в каталозі.</summary>
/// <param name="Outcome">Чим скінчився пошук.</param>
/// <param name="Email">Адреса (лише для <see cref="DirectoryEmailOutcome.Found"/>).</param>
public sealed record DirectoryEmailResult(DirectoryEmailOutcome Outcome, string? Email = null);

/// <summary>
/// ✎ integ-ad-email (рішення людини 16.12 «email з AD при вході»): атрибут <c>mail</c> облікового запису AD за SID.
/// </summary>
/// <remarks>
/// ⛔ Не кидає НІКОЛИ і не триває довше за свою межу (2 с): вхід не залежить від доступності каталогу. Облікових даних
/// AD не зберігає — читає під обліковим записом служби. Результат кешується на користувача.
/// </remarks>
public interface IDirectoryEmailLookup
{
    /// <summary>Шукає адресу облікового запису.</summary>
    /// <param name="sid">SID із квитка Windows.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<DirectoryEmailResult> FindEmailAsync(string sid, CancellationToken ct);
}
