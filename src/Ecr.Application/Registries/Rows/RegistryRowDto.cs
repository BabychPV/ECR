// src/Ecr.Application/Registries/Rows/RegistryRowDto.cs
using System.Buffers.Binary;
using Ecr.Application.Ports;

namespace Ecr.Application.Registries.Rows;

/// <summary>
/// Рядок довідника зі значеннями полів (RT-13, FEATURE-REGISTRY-TABLES §7.1).
/// </summary>
/// <param name="Id">Запис.</param>
/// <param name="Code">Код запису.</param>
/// <param name="Display">Назва мовою користувача; немає — код.</param>
/// <param name="ParentEntryId">Батько ієрархії (<c>ParentEntryId</c>), не композиції.</param>
/// <param name="ValidFrom">Перший чинний день; <c>null</c> — від початку.</param>
/// <param name="ValidTo">Перший НЕчинний день; <c>null</c> — без обмеження.</param>
/// <param name="Version">
/// Жетон конкуренції (<c>D-166</c>): найпізніший <c>PeriodStart</c> запису та його значень. Непрозорий
/// рядок — клієнт повертає його як <c>baseVersion</c> (RT-14), а не розбирає.
/// </param>
/// <param name="Values">Код поля → значення; поля без значення відсутні.</param>
public sealed record RegistryRowDto(
    long Id,
    string Code,
    string Display,
    long? ParentEntryId,
    DateOnly? ValidFrom,
    DateOnly? ValidTo,
    string Version,
    IReadOnlyDictionary<string, RegistryRowValueDto> Values);

/// <summary>Значення поля рядка.</summary>
/// <param name="Value">
/// Значення рядком: число — інваріантно й без втрати знаків (D-30), дата — <c>yyyy-MM-dd</c>,
/// логічне — <c>true</c>/<c>false</c>, <c>Lookup</c> — ідентифікатор запису-цілі, <c>Unit</c> — ідентифікатор одиниці.
/// </param>
/// <param name="Display">Назва цілі <c>Lookup</c> або код одиниці поля <c>Unit</c>; інакше <c>null</c>.</param>
/// <param name="Unit">Код одиниці числового значення; <c>null</c> — безрозмірне.</param>
public sealed record RegistryRowValueDto(string? Value, string? Display, string? Unit);

/// <summary>The version of a record as text (<see cref="RegistryRowDto.Version"/>).</summary>
/// <remarks>
/// Base64 of sixteen bytes: the number and the ticks of the moment, big-endian. Not a protection, only a sign that it is opaque, as in a cursor.
/// A page opened before F405 sends eight bytes: not a version of this server, so whoever compares it answers "changed" (<c>ECR-REG-4093</c>).
/// </remarks>
public static class RegistryRowVersion
{
    private const int Length = 16;

    /// <summary>Writes a version as text.</summary>
    /// <param name="version">Version.</param>
    public static string Encode(RegistryRowStamp version)
    {
        Span<byte> bytes = stackalloc byte[Length];
        BinaryPrimitives.WriteInt64BigEndian(bytes, version.Number);
        BinaryPrimitives.WriteInt64BigEndian(bytes[8..], version.SinceUtc.Ticks);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Reads a version that this server has given out.</summary>
    /// <param name="version">Text of the client.</param>
    /// <param name="stamp">Version.</param>
    /// <returns><c>false</c> - not a version of this server.</returns>
    public static bool TryDecode(string? version, out RegistryRowStamp stamp)
    {
        stamp = default;
        Span<byte> bytes = stackalloc byte[Length];

        if (string.IsNullOrWhiteSpace(version)
            || !Convert.TryFromBase64String(version, bytes, out var written)
            || written != Length)
        {
            return false;
        }

        var number = BinaryPrimitives.ReadInt64BigEndian(bytes);
        var ticks = BinaryPrimitives.ReadInt64BigEndian(bytes[8..]);
        if (number <= 0 || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
        {
            return false;
        }

        stamp = new RegistryRowStamp(number, new DateTime(ticks, DateTimeKind.Utc));
        return true;
    }
}
