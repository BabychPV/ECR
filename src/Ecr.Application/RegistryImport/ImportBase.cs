using System.Text;

namespace Ecr.Application.RegistryImport;

/// <summary>
/// What a preview has seen (F418): every stored row the import may replace, with its version. The preview gives it to the client as text, the apply
/// brings it back.
/// </summary>
/// <remarks>By owner, key and bucket: a row that was created or deleted since is noticed too. Not a protection: an apply without it is allowed.</remarks>
internal sealed class ImportBase
{
    private const char Part = '\u001f';
    private const char Line = '\n';

    private readonly Dictionary<(string Owner, string Key, string Scope), string> _rows = [];

    /// <summary>The rows that are stored now.</summary>
    /// <param name="stored">Rows.</param>
    public static ImportBase Of(IEnumerable<ExistingParent> stored)
    {
        var result = new ImportBase();
        foreach (var rows in stored.GroupBy(r => (r.OwnerKey, r.Key, r.Scope ?? string.Empty)))
        {
            // Two stored rows of one key: both count.
            result._rows[rows.Key] = string.Join('+', rows.Select(r => r.Version ?? string.Empty).Order(StringComparer.Ordinal));
        }

        return result;
    }

    /// <summary>The text for the client.</summary>
    public string Encode()
    {
        var text = new StringBuilder();
        foreach (var ((owner, key, scope), version) in _rows)
        {
            text.Append(Line).Append(owner).Append(Part).Append(key).Append(Part).Append(scope).Append(Part).Append(version);
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text.Append(Line).ToString()));
    }

    /// <summary>Reads the text of the client.</summary>
    /// <param name="text">Text; <c>null</c> or empty - applied without a preview.</param>
    /// <returns><c>null</c> - nothing to compare with. A text this server has not given out is a preview that has seen no row.</returns>
    public static ImportBase? Decode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var result = new ImportBase();
        var bytes = new byte[text.Length];
        if (!Convert.TryFromBase64String(text, bytes, out var written))
        {
            return result;
        }

        foreach (var line in Encoding.UTF8.GetString(bytes, 0, written).Split(Line, StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Split(Part) is [var owner, var key, var scope, var version])
            {
                result._rows[(owner, key, scope)] = version;
            }
        }

        return result;
    }

    /// <summary>Keys of the rows this import replaces that are not what was seen: changed, created or deleted since.</summary>
    /// <param name="now">What is stored now.</param>
    /// <param name="ownerKey">Owner of the import: all its rows are replaced.</param>
    /// <param name="insertKeys">Keys of the file: the rows of other owners with one of them are replaced.</param>
    public IReadOnlyList<string> ChangedIn(ImportBase now, string ownerKey, IReadOnlySet<string> insertKeys)
        => [.. _rows.Keys.Union(now._rows.Keys)
            .Where(r => r.Owner == ownerKey || insertKeys.Contains(r.Key))
            .Where(r => !_rows.TryGetValue(r, out var seen) || !now._rows.TryGetValue(r, out var stored) || seen != stored)
            .Select(r => r.Key)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)];
}
