using System.Data;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The SQL side of "which texts name this registry": a cheap binary filter that lets through every text the application could recognise
/// as a use (<c>RegistryDeletionHandler</c>: the code as a whole word, the code in a compiled script, <c>RegistryDefId: 54</c> in JSON).
/// </summary>
/// <remarks>
/// <para>
/// ⛔ The filter may let through too much, never too little: a text it drops is a use nobody sees, and the registry gets deleted. The
/// application compares without case and one character to one character, so the filter compares <c>UPPER(text)</c> in binary with a
/// pattern in which every character stands for all characters the application takes as equal to it. The proof is
/// <c>RegistryMentionSqlTests</c> (every character of the basic plane) and <c>RegistryUseSearchTests</c> (every source of texts).
/// </para>
/// <para>
/// A <c>LIKE</c> by the linguistic collation of the column costs about ten times more processor time per character. What it finds
/// beyond this filter (full-width letters, ignorable characters inside the code) the application has never taken as a use.
/// </para>
/// </remarks>
internal static class RegistryMentionSql
{
    /// <summary>Binary collation of the comparison; its <c>UPPER</c> does not depend on the collation of the database.</summary>
    internal const string Collation = "Latin1_General_100_BIN2";

    private static readonly string IdNamePattern = CodePattern("RegistryDefId");

    /// <summary>The condition "this text may name the registry" for a text expression; the values are <see cref="Parameters"/>.</summary>
    /// <param name="text">SQL expression of the text: exactly the one the application gets. Never user input.</param>
    internal static string Names(string text)
        => $"({text}) IS NOT NULL" // Most lookup filters, cell defaults and dependency filters are NULL: they are not converted.
           + $" AND (UPPER(({text}) COLLATE {Collation}) LIKE @code"
           + $" OR (({text}) COLLATE {Collation} LIKE @digits AND UPPER(({text}) COLLATE {Collation}) LIKE @idName))";

    /// <summary>The parameters of <see cref="Names"/> and <c>@registry</c>, the registry itself.</summary>
    /// <param name="registryDefId">The registry.</param>
    /// <param name="codePattern"><see cref="CodePattern"/> of its code.</param>
    internal static object[] Parameters(int registryDefId, string codePattern) =>
    [
        new SqlParameter("@registry", SqlDbType.Int) { Value = registryDefId },
        new SqlParameter("@code", SqlDbType.NVarChar, 4000) { Value = codePattern },
        new SqlParameter("@digits", SqlDbType.NVarChar, 4000) { Value = "%" + registryDefId.ToString(CultureInfo.InvariantCulture) + "%" },
        new SqlParameter("@idName", SqlDbType.NVarChar, 4000) { Value = IdNamePattern },
    ];

    /// <summary>The <c>LIKE</c> pattern for <c>UPPER(text)</c> in binary: the text contains the code, in any letter case.</summary>
    /// <param name="code">Registry code.</param>
    internal static string CodePattern(string code)
    {
        var pattern = new StringBuilder("%");
        foreach (var c in code)
        {
            pattern.Append(char.ToUpperInvariant(c) switch
            {
                // UPPER leaves these three look-alikes as they are, and .NET takes them (or may take them) as I, K and S.
                'I' => "[I\u0130]",
                'K' => "[K\u212A]",
                'S' => "[S\u017F]",
                '%' => "[%]",
                '_' => "[_]",
                '[' => "[[]",

                // Upper case outside ASCII differs between SQL Server and .NET: any character. EcrCode does not allow such codes.
                > '\u007F' => "_",
                var upper => upper.ToString(),
            });
        }

        return pattern.Append('%').ToString();
    }
}
