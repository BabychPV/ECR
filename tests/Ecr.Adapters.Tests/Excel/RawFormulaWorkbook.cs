using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using ClosedXML.Excel;

namespace Ecr.Adapters.Tests.Excel;

/// <summary>
/// Книга, у комірках якої лежить рівно та формула й рівно той збережений результат (<c>&lt;v&gt;</c>), що задав тест.
/// </summary>
/// <remarks>
/// ⚠ ClosedXML сам такої книги не пише: формулу він зберігає без результату, а обраний результат записати не дає. Тому
/// книга будується звичайно (у комірці — текст-заглушка), а потім XML аркуша правиться в архіві — так само, як у
/// <c>ClosedXmlImportGridTests</c>. Саме таку книгу може надіслати будь-хто, хто пише .xlsx програмою (CNT-1).
/// </remarks>
internal static class RawFormulaWorkbook
{
    /// <summary>Замінює комірки першого аркуша формулами.</summary>
    /// <param name="build">Наповнює книгу; комірки з <paramref name="formulas"/> мусять бути непорожніми.</param>
    /// <param name="formulas">Адреса → формула (без «=») і збережений результат (<c>null</c> — без <c>&lt;v&gt;</c>).</param>
    /// <param name="sheetIndex">Номер аркуша в архіві (<c>sheetN.xml</c>).</param>
    /// <returns>Байти .xlsx.</returns>
    public static byte[] Create(
        Action<XLWorkbook> build,
        IReadOnlyDictionary<string, (string Formula, string? Saved)> formulas,
        int sheetIndex = 1)
    {
        byte[] plain;
        using (var workbook = new XLWorkbook())
        {
            build(workbook);
            using var stream = new MemoryStream();
            workbook.SaveAs(stream);
            plain = stream.ToArray();
        }

        using var output = new MemoryStream();
        output.Write(plain);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Update, leaveOpen: true))
        {
            var entry = zip.GetEntry($"xl/worksheets/sheet{sheetIndex}.xml")
                        ?? throw new InvalidOperationException("sheet xml not found");
            string xml;
            using (var reader = new StreamReader(entry.Open(), Encoding.UTF8))
            {
                xml = reader.ReadToEnd();
            }

            foreach (var (address, (formula, saved)) in formulas)
            {
                var pattern = CellOf(address);
                var match = pattern.Match(xml);
                if (!match.Success)
                {
                    throw new InvalidOperationException($"cell {address} must hold a placeholder value");
                }

                var p = match.Groups["p"].Value;
                var value = saved is null ? string.Empty : $"<{p}v>{System.Security.SecurityElement.Escape(saved)}</{p}v>";

                // Нечисловий збережений результат — рядок формули (`t="str"`), як його пише Excel.
                var type = saved is not null && !double.TryParse(
                    saved, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)
                    ? " t=\"str\""
                    : string.Empty;
                xml = pattern.Replace(
                    xml, $"<{p}c r=\"{address}\"{type}><{p}f>{System.Security.SecurityElement.Escape(formula)}</{p}f>{value}</{p}c>", 1);
            }

            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry($"xl/worksheets/sheet{sheetIndex}.xml").Open(), new UTF8Encoding(false));
            writer.Write(xml);
        }

        return output.ToArray();
    }

    private static Regex CellOf(string address)
        => new($"<(?<p>\\w+:|)c r=\"{address}\"[^>]*>.*?</\\k<p>c>", RegexOptions.Singleline, TimeSpan.FromSeconds(5));
}
