// src/Ecr.Application/Permits/PermitInput.cs
using Ecr.Application.Permits.Dto;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Permits;

/// <summary>Перевірка й переклад полів шапки дозволу у значення реєстру (Permits, PM-04).</summary>
internal static class PermitInput
{
    /// <summary>Найбільша довжина номера.</summary>
    internal const int MaxNumber = 200;

    /// <summary>Найбільша довжина розташування.</summary>
    internal const int MaxLocation = 500;

    /// <summary>Номер без крайніх пробілів.</summary>
    /// <param name="raw">Номер із запиту.</param>
    internal static string Number(string? raw)
    {
        var number = raw?.Trim() ?? string.Empty;
        if (number.Length == 0)
        {
            throw PermitErrors.NumberRequired();
        }

        return number.Length > MaxNumber ? throw PermitErrors.NumberTooLong(MaxNumber) : number;
    }

    /// <summary>Розташування без крайніх пробілів; порожнє - <c>null</c>.</summary>
    /// <param name="raw">Розташування із запиту.</param>
    internal static string? Location(string? raw)
    {
        var location = raw?.Trim();
        if (string.IsNullOrEmpty(location))
        {
            return null;
        }

        return location.Length > MaxLocation ? throw PermitErrors.LocationTooLong(MaxLocation) : location;
    }

    /// <summary>Кінець суворо пізніший за початок (порожнє вікно не чинне ніколи).</summary>
    /// <param name="from">Початок.</param>
    /// <param name="to">Кінець (виключний).</param>
    internal static void Validity(DateOnly from, DateOnly to)
    {
        if (to <= from)
        {
            throw PermitErrors.ValidityOrder(from, to);
        }
    }

    /// <summary>Header field values by registry field code; the role gives the code.</summary>
    /// <param name="header">Header registry of the type.</param>
    /// <param name="number">Номер.</param>
    /// <param name="location">Розташування.</param>
    /// <param name="issueDate">Дата видачі.</param>
    /// <param name="actualEnd">Фактична дата закінчення.</param>
    /// <param name="flags">Прапорці звітних форм.</param>
    /// <param name="clearEmpty"><c>true</c> - порожнє очищає поле (зміна); <c>false</c> - порожнє не пишеться (створення).</param>
    /// <exception cref="Errors.BusinessRuleException"><c>ECR-PRM-0422 headerRoleMissing</c>: the value has no field to go to.</exception>
    internal static Dictionary<string, object?> HeaderValues(
        RegistryDef header, string number, string? location, DateOnly? issueDate, DateOnly? actualEnd, PermitReportingFlags? flags,
        bool clearEmpty)
    {
        var roles = PermitHeaderRoles.Of(header);
        var values = new Dictionary<string, object?> { [roles.CodeToWrite(PermitFieldRoles.Number)] = number };

        void Put(string role, object? value)
        {
            if (value is not null)
            {
                values[roles.CodeToWrite(role)] = value;
            }
            else if (clearEmpty && roles.Find(role) is { } field)
            {
                values[field.Code] = null;
            }
        }

        // A cleared flag without a field means "no such field", not a lost value; a set flag without a field is refused.
        void PutFlag(string role, bool value)
        {
            if (value || roles.Find(role) is not null)
            {
                values[roles.CodeToWrite(role)] = value;
            }
        }

        Put(PermitFieldRoles.Location, location);
        Put(PermitFieldRoles.IssueDate, issueDate);
        Put(PermitFieldRoles.ActualEnd, actualEnd);
        PutFlag(PermitFieldRoles.Form300, flags?.Form300 ?? false);
        PutFlag(PermitFieldRoles.Form301, flags?.Form301 ?? false);
        PutFlag(PermitFieldRoles.Form302, flags?.Form302 ?? false);
        PutFlag(PermitFieldRoles.Tox, flags?.Tox ?? false);
        return values;
    }
}
