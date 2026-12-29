// src/Ecr.Application/Calculations/MethodologySourceChecks.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Expressions;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Calculations;

/// <summary>
/// ✎ hse400-direct-ref P2 (AC-14): перевірка <c>DOCVALUE</c> при публікації методології — формули й скрипт. Ті самі правила,
/// що для формул шаблону (<see cref="TypeChecker"/>, P1): шаблон-джерело — літерал і відомий шаблон «один документ на
/// проєкт» з таблицями-потоками; таблиця й рядок, коли літерали, — є в поточній версії шаблону-джерела.
/// </summary>
/// <remarks>
/// ⚠ Без цієї перевірки описка в коді таблиці чи рядка в методології публікувалась і в розрахунку давала мовчазне
/// «немає даних» (#N/A) на кожному рядку. Відмова — <c>422</c> з першою знахідкою (<c>messageKey</c>, позиція) і переліком
/// усіх (<c>diagnostics</c>), як у перевірці довідників (<see cref="MethodologyRegistryChecks.RequireValidReferences"/>).
/// </remarks>
public static class MethodologySourceChecks
{
    /// <summary>Ключі знахідок <c>DOCVALUE</c>, що відмовляють публікацію.</summary>
    public static IReadOnlySet<string> SourceKeys { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "expr.sourceTemplateMustBeLiteral",
        "expr.sourceTemplateUnknown",
        "expr.sourceTableUnknown",
        "expr.sourceTableNoMonthColumns",
        "expr.sourceTableResultColumns",
        "expr.sourceRowUnknown",
    };

    /// <summary>Знахідки <c>DOCVALUE</c> у виразах (корені формул чи опущені виклики скрипта).</summary>
    /// <param name="roots">Місце (код формули чи «script») і корінь виразу.</param>
    /// <param name="sources">Шаблони-джерела з поточною структурою.</param>
    /// <returns>Знахідки за порядком виразів.</returns>
    public static List<(string Where, ExpressionDiagnostic Diagnostic)> Find(
        IEnumerable<(string Where, AstNode Root)> roots, ISourceTemplateShapes sources)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(sources);

        var context = new SourceOnlyContext(sources);
        var checker = new TypeChecker();
        var found = new List<(string, ExpressionDiagnostic)>();
        foreach (var (where, root) in roots)
        {
            if (!SourceDocumentForms.Uses(root))
            {
                continue;
            }

            var diagnostics = new List<ExpressionDiagnostic>();
            checker.Check(root, context, diagnostics, []);
            found.AddRange(diagnostics.Where(d => d.MessageKey is { } key && SourceKeys.Contains(key)).Select(d => (where, d)));
        }

        return found;
    }

    /// <summary>Відмова публікації з першою знахідкою; без знахідок — нічого.</summary>
    /// <param name="found">Знахідки <see cref="Find"/>.</param>
    /// <exception cref="BusinessRuleException">Код першої знахідки, 422.</exception>
    public static void Require(IReadOnlyList<(string Where, ExpressionDiagnostic Diagnostic)> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        if (found.Count == 0)
        {
            return;
        }

        var (first, diagnostic) = found[0];
        var details = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in diagnostic.MessageParams ?? new Dictionary<string, string>())
        {
            details[name] = value;
        }

        details["messageKey"] = diagnostic.MessageKey;
        details["formula"] = first;
        details["position"] = diagnostic.Position.ToString(CultureInfo.InvariantCulture);
        details["length"] = diagnostic.Length.ToString(CultureInfo.InvariantCulture);
        details["count"] = found.Count.ToString(CultureInfo.InvariantCulture);
        details["diagnostics"] = found
            .Select(f => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["formula"] = f.Where,
                ["code"] = f.Diagnostic.Code,
                ["message"] = f.Diagnostic.Message,
                ["position"] = f.Diagnostic.Position,
                ["length"] = f.Diagnostic.Length,
                ["messageKey"] = f.Diagnostic.MessageKey,
                ["messageParams"] = f.Diagnostic.MessageParams,
            })
            .ToList();

        throw new BusinessRuleException(
            diagnostic.Code,
            "DOCVALUE посилається на шаблон-джерело, таблицю чи рядок, яких немає: у розрахунку кожне таке посилання "
            + "дало б «немає даних»: "
            + string.Join(" | ", found.Select(f =>
                $"«{f.Where}» (позиція {f.Diagnostic.Position.ToString(CultureInfo.InvariantCulture)}): {f.Diagnostic.Message}")),
            details);
    }

    /// <summary>Контекст типів, що знає лише шаблони-джерела (решта посилань — «невідомо», без хибних відмов).</summary>
    private sealed class SourceOnlyContext(ISourceTemplateShapes sources) : ITypeContext
    {
        public ISourceTemplateShapes? SourceTemplates => sources;

        public ExpressionValueType GetReferenceType(CellReferenceNode reference) => ExpressionValueType.Null;

        public ExpressionValueType GetColumnType(int tableDefId, int columnDefId) => ExpressionValueType.Null;

        public ExpressionValueType GetArgumentType(string name) => ExpressionValueType.Null;
    }
}
