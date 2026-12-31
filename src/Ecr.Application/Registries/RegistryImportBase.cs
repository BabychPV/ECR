using System.Buffers.Binary;

namespace Ecr.Application.Registries;

/// <summary>
/// What the check of a file has seen (F404): row of the file - the record it leads to and the version of that record. The check gives it to the client as
/// text, applying the file brings it back.
/// </summary>
/// <remarks>
/// By rows and not by records: a row whose record is gone, or is found by another key now, is noticed too. One byte of the format, then twenty bytes for each
/// row, so the size follows the file. Not a protection: whoever may import may also apply without a check.
/// </remarks>
internal sealed class RegistryImportBase
{
    private const byte Format = 1;
    private const int RowLength = 20;

    private readonly Dictionary<int, (long EntryId, long Number)> _rows = [];

    /// <summary>Remembers a row that leads to an existing record.</summary>
    /// <param name="row">Row of the file.</param>
    /// <param name="entryId">Record.</param>
    /// <param name="number">Its version (<see cref="Ports.RegistryRowStamp.Number"/>).</param>
    public void Add(int row, long entryId, long number) => _rows[row] = (entryId, number);

    /// <summary>Whether the row led to a record when the file was checked.</summary>
    /// <param name="row">Row of the file.</param>
    public bool Knows(int row) => _rows.ContainsKey(row);

    /// <summary>Whether the row leads to something else than the check has seen.</summary>
    /// <param name="row">Row of the file.</param>
    /// <param name="entryId">Record the row leads to now; <c>null</c> - none.</param>
    /// <param name="number">Version of that record now.</param>
    public bool IsOther(int row, long? entryId, long number)
        => _rows.TryGetValue(row, out var seen) ? seen.EntryId != entryId || seen.Number != number : entryId is not null;

    /// <summary>The text for the client; never empty, also for a file of new records only.</summary>
    public string Encode()
    {
        var bytes = new byte[1 + (_rows.Count * RowLength)];
        bytes[0] = Format;
        var at = 1;
        foreach (var (row, seen) in _rows)
        {
            BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at), row);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(at + 4), seen.EntryId);
            BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(at + 12), seen.Number);
            at += RowLength;
        }

        return Convert.ToBase64String(bytes);
    }

    /// <summary>Reads the text of the client.</summary>
    /// <param name="text">Text; <c>null</c> or empty - the file is applied without a check.</param>
    /// <returns>
    /// <c>null</c> - nothing to compare with. A text this server has not given out is a check that has seen nothing: every existing record counts as changed.
    /// </returns>
    public static RegistryImportBase? Decode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var result = new RegistryImportBase();
        var bytes = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, bytes, out var written) || written < 1 || bytes[0] != Format || (written - 1) % RowLength != 0)
        {
            return result;
        }

        for (var at = 1; at < written; at += RowLength)
        {
            result.Add(
                BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at)),
                BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(at + 4)),
                BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(at + 12)));
        }

        return result;
    }
}
