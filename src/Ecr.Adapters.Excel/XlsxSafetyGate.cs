using System.IO.Compression;
using Ecr.Application.Errors;

namespace Ecr.Adapters.Excel;

/// <summary>
/// Zip-bomb guard for <c>.xlsx</c> workbooks coming FROM
/// THE USER (`S10`): before ClosedXML, the workbook goes through a zip directory inspection -
/// entry headers only, without decompression.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Until now the only limit was the request body ceiling (~30 MB COMPRESSED), while deflate
/// gives up to ~1000:1: a 30 MB file is tens of gigabytes of XML, which ClosedXML
/// parses faithfully. Measured in <c>XlsxZipBombTests</c>: a 48 MB sheet of spaces
/// (compressed - ~50 KB) cost 289 MB of allocations to parse, i.e. ~6 bytes of
/// memory per byte of decompressed XML. The map and document checks run only
/// AFTER parsing - they do not protect against this.
/// </para>
/// <para>
/// ⚠ The inspection trusts sizes from the zip central directory - and this is safe not
/// because the file is trusted: <see cref="ZipArchiveEntry.Open"/> in .NET truncates
/// decompression exactly at the declared <see cref="ZipArchiveEntry.Length"/>
/// (the same <see cref="ZipArchive"/> sits under <c>System.IO.Packaging</c>,
/// which ClosedXML reads with). An entry that lies about its size yields truncated XML and
/// a parse failure, not more data.
/// </para>
/// <para>
/// ⚠ The limits are constants, not configuration: this is a safety ceiling, not an
/// operations parameter, and quietly "tuning" it in appsettings would bring back the
/// vulnerability with no trace in the code.
/// </para>
/// </remarks>
public static class XlsxSafetyGate
{
    /// <summary>
    /// Ceiling for the compressed file - exactly the default Kestrel request body limit
    /// (<c>30 000 000</c>), which the import endpoint declares explicitly.
    /// </summary>
    /// <remarks>
    /// Applies only when the stream does not support seeking and has to be
    /// buffered in memory: without a ceiling this buffer would itself become a vulnerability.
    /// </remarks>
    public const long MaxPackageBytes = 30_000_000;

    /// <summary>
    /// Total decompressed size of all entries - 256 MiB.
    /// </summary>
    /// <remarks>
    /// Based on the largest real workbook: a template with 91 tables at the directive volume
    /// (91 × 500 × 60 = 2.73 million cells, fake world
    /// `ExcelExporterPerformanceTests`, EVERY row filled) after export by
    /// the system - 20 entries, 113 MiB of decompressed XML, 8.6 MB file (measured
    /// 2026-09-29; with every tenth row filled - 69 MiB). The limit gives headroom of
    /// ~2.3x for longer rows and re-saving in Excel. Above it is a workbook
    /// whose parsing would cost over one and a half gigabytes of memory (~6 bytes per
    /// byte of XML), i.e. no longer an import but a denial of service.
    /// </remarks>
    public const long MaxUncompressedBytes = 256L * 1024 * 1024;

    /// <summary>How many entries a package may have - 1,000.</summary>
    /// <remarks>
    /// A system workbook has ~10 service parts and 1-3 parts per sheet (sheet
    /// XML, relationships, comments): even 91 tables on 91 separate sheets is
    /// ~300 entries. The limit is three times higher and cuts off a package of tens of thousands
    /// of small entries, each "honest" on its own but together walking the directory and
    /// thousands of parse streams.
    /// </remarks>
    public const int MaxEntries = 1_000;

    /// <summary>Largest honest entry compression ratio - 100:1.</summary>
    /// <remarks>
    /// Sheet XML with uniform cells compresses heavily, but the measurement on the
    /// directive workbook gave a maximum of 13.3:1 (12 MiB sheet; `sharedStrings`
    /// - 9.1:1), i.e. the limit has ~7.5x headroom; a classic bomb is ~1000:1
    /// (deflate limit - ~1032:1). Checked only for entries larger than
    /// <see cref="RatioCheckFloorBytes"/>: a tiny part made of repeats
    /// (empty styles, <c>sharedStrings</c> of three rows) legitimately compresses
    /// to any degree and costs no memory.
    /// </remarks>
    public const int MaxCompressionRatio = 100;

    /// <summary>
    /// Decompressed entry size from which the ratio is checked - 1 MiB.
    /// </summary>
    public const long RatioCheckFloorBytes = 1024 * 1024;

    /// <summary>Default limits - those in effect in production.</summary>
    public static XlsxLimits DefaultLimits { get; } = new(
        MaxUncompressedBytes, MaxEntries, MaxCompressionRatio, RatioCheckFloorBytes);

    /// <summary>
    /// Inspects the zip directory without decompression. The stream position is returned to
    /// where it was.
    /// </summary>
    /// <param name="file">Stream that supports seeking.</param>
    /// <param name="limits">Limits; <c>null</c> - <see cref="DefaultLimits"/>.</param>
    /// <returns>Verdict; <see cref="XlsxVerdict.Safe"/> - the workbook may be parsed.</returns>
    public static XlsxVerdict Inspect(Stream file, XlsxLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanSeek)
        {
            throw new ArgumentException("Огляд потребує потоку з позиціюванням.", nameof(file));
        }

        limits ??= DefaultLimits;
        var start = file.Position;

        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);

            // ⚠ `Entries` reads ONLY the central directory: no entry is
            // decompressed here.
            var entries = zip.Entries;
            if (entries.Count > limits.MaxEntries)
            {
                return XlsxVerdict.TooManyEntries;
            }

            long total = 0;
            foreach (var entry in entries)
            {
                if (entry.Length < 0 || entry.CompressedLength < 0)
                {
                    return XlsxVerdict.Corrupt;
                }

                // The sum does not overflow: each addend is already no greater than the limit.
                if (entry.Length > limits.MaxUncompressedBytes
                    || (total += entry.Length) > limits.MaxUncompressedBytes)
                {
                    return XlsxVerdict.TooLarge;
                }

                if (entry.Length > limits.RatioCheckFloorBytes
                    && entry.Length > Math.Max(entry.CompressedLength, 1) * limits.MaxCompressionRatio)
                {
                    return XlsxVerdict.SuspiciousCompression;
                }
            }

            return XlsxVerdict.Safe;
        }
        catch (InvalidDataException)
        {
            // No central directory, corrupted header, not a zip at all.
            return XlsxVerdict.Corrupt;
        }
        catch (ArgumentOutOfRangeException)
        {
            // ⛔ A file shorter than the end-of-directory record (22 bytes): `ZipArchive`
            // looks for it by an offset from the end, and the ASP.NET upload stream
            // (`IFormFile.OpenReadStream`) throws THIS on a negative position, not
            // `IOException` like `MemoryStream`. An empty or text file gave a 500.
            return XlsxVerdict.Corrupt;
        }
        finally
        {
            file.Position = start;
        }
    }

    /// <summary>
    /// The same inspection with a rejection: an unusable package is <c>ECR-IMP-0422</c>
    /// with key <c>notAWorkbook</c>, the same rejection as for a file that
    /// ClosedXML failed to parse.
    /// </summary>
    /// <param name="file">Stream that supports seeking.</param>
    /// <exception cref="BusinessRuleException">The package failed inspection.</exception>
    /// <remarks>
    /// ⚠ There is deliberately no separate code or key: for the user this is the same
    /// case of "the file cannot be read as a workbook", and the distinction "bomb or merely
    /// corrupted zip" is needed by the log, not the person - it is in the exception text.
    /// </remarks>
    public static void EnsureSafe(Stream file)
    {
        var verdict = Inspect(file);
        if (verdict == XlsxVerdict.Safe)
        {
            return;
        }

        throw Rejection($"огляд пакета — {verdict}");
    }

    /// <summary>Rejection "the file cannot be read as a workbook" with a reason for the log.</summary>
    /// <param name="reason">The reason - in the exception text, not in the response details.</param>
    /// <returns>Exception for <c>throw</c>.</returns>
    public static BusinessRuleException Rejection(string reason)
        => new(
            "ECR-IMP-0422",
            $"Файл не читається як книга .xlsx: {reason}.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-IMP-0422.notAWorkbook" });

    /// <summary>
    /// A stream with seeking: <paramref name="file"/> itself if it can, or
    /// an in-memory buffer no larger than <see cref="MaxPackageBytes"/>.
    /// </summary>
    /// <param name="file">Input stream.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Stream for inspection and parsing; <c>null</c> - the file is larger than the ceiling.</returns>
    public static async Task<Stream?> SeekableAsync(Stream file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.CanSeek)
        {
            return file;
        }

        var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;

        while ((read = await file.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxPackageBytes)
            {
                await buffer.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        return buffer;
    }
}

/// <summary>Limits of the <c>.xlsx</c> package inspection.</summary>
/// <param name="MaxUncompressedBytes">Total decompressed size.</param>
/// <param name="MaxEntries">Number of entries.</param>
/// <param name="MaxCompressionRatio">Entry compression ratio.</param>
/// <param name="RatioCheckFloorBytes">Entry size from which to check the ratio.</param>
public sealed record XlsxLimits(
    long MaxUncompressedBytes, int MaxEntries, int MaxCompressionRatio, long RatioCheckFloorBytes);

/// <summary>Verdict of the <c>.xlsx</c> package inspection.</summary>
public enum XlsxVerdict
{
    /// <summary>May be parsed.</summary>
    Safe,

    /// <summary>Not a zip or a corrupted directory.</summary>
    Corrupt,

    /// <summary>More entries than the limit.</summary>
    TooManyEntries,

    /// <summary>Decompressed size greater than the limit.</summary>
    TooLarge,

    /// <summary>Entry compression ratio higher than honest.</summary>
    SuspiciousCompression,
}
