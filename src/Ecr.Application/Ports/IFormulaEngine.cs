// src/Ecr.Application/Ports/IFormulaEngine.cs

using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Ports;

/// <summary>
/// Expression engine. One parser for both dialects; NCalc is used as
/// an evaluator, not as a parser of our language (D-19, D-20).
/// Grammar — <see href="02b-expressions.md">02b-expressions.md</see>.
/// </summary>
public interface IFormulaEngine
{
    /// <summary>Parses an expression. A syntax error is a result, not an exception.</summary>
    public ParseResult Parse(string expression, ExpressionDialect dialect);

    /// <summary>
    /// Extracts the expression's dependencies. Row ranges are expanded into an explicit list of
    /// <c>RowKey</c> at <c>Publish</c> time — ranges do not exist at runtime (B03 §4).
    /// </summary>
    /// <remarks>
    /// ⛔ The snapshot arrives as a PARAMETER, not from the metadata cache (<c>H-3</c>,
    /// directive No. 06 §1). Until then the method fetched it itself via
    /// <c>ITemplateStructure.Get</c> — and that is exactly why nobody could use it:
    /// both the expression editor and publishing work on a **draft**,
    /// which by construction is not in the cache. Both built the snapshot from the entity
    /// graph and bypassed the port, i.e. each kept its own copy of the AST walk —
    /// and two copies of the answer to "what does the formula depend on"
    /// diverge at the first edit.
    ///
    /// ⚠ The second reason is the purity of <c>Ecr.Expressions</c> (<c>B03</c> §2):
    /// the assembly must remain a lexer, parser, AST and compiler with
    /// BCL + NCalc dependencies. Access to the metadata cache from a facade over
    /// it erased this boundary.
    /// </remarks>
    /// <param name="expression">Parsed expression.</param>
    /// <param name="snapshot">
    /// Знімок структури версії, у межах якої резолвляться посилання на комірки;
    /// <c>null</c> — структури немає. ⚠ Це не «полегшений режим»: у діалекті
    /// методологій посилань на комірки немає за побудовою (парсер їх відхиляє),
    /// тож резолвити нічого, а залежності між формулами <c>!Code</c> видно і
    /// без структури.
    /// </param>
    /// <param name="context">Formula location: table, row, column.</param>
    /// <returns>Dependencies and remarks obtained by the same walk.</returns>
    public DependencyExtraction ExtractDependencies(
        ParsedExpression expression, TemplateVersionSnapshot? snapshot, DependencyContext context);

    /// <summary>Evaluates an expression.</summary>
    /// <param name="expression">Parsed expression.</param>
    /// <param name="context">Source of values.</param>
    /// <param name="mode">
    /// Arithmetic mode of the version (<c>FR-9.9</c>).
    /// </param>
    /// <remarks>
    /// ⛔ The mode is a **call parameter**, not engine state: there is one engine per
    /// application, and runs of different versions go simultaneously. A mode field
    /// would mean that a <c>Legacy</c> run could start computing in <c>decimal</c>
    /// in the middle of an expression because a neighbouring thread switched the mode.
    ///
    /// ⚠ Умовчання — <c>Strict</c>, і це не рішення про методології, а
    /// збереження чинної поведінки двох інших викликачів
    /// (<c>RecalculationService</c>, <c>ValidationEngine</c>): вони рахують
    /// формули ШАБЛОНІВ, тобто діалект A, який наскрізь <c>decimal</c> за
    /// побудовою. Мовчазний вибір мусить збігатися з тим, що було, а не бути
    /// новим твердженням про числа.
    /// </remarks>
    public EvaluationResult Evaluate(
        ParsedExpression expression,
        IEvaluationContext context,
        Domain.Enums.NumericMode mode = Domain.Enums.NumericMode.Strict);

    /// <summary>
    /// Topological evaluation order. A cycle is returned as a publish error,
    /// not as a silently wrong number (FR-9.4).
    /// </summary>
    public OrderingResult BuildEvaluationOrder(IReadOnlyList<FormulaNode> nodes);
}

// ─────────────────────────────────────────────────────────────────────────────
// Types that were not in the package (Q-014). A draft for approval.
// Declared next to the port — by the package's own convention (cf. IBackgroundJobScheduler.cs,
// where IBackgroundJob, IJobProgress and JobStatus live in the same file).
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Expanded formula dependency — a contract projection of <c>cfg.FormulaDependency</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, rationale — solid.</b> The fields literally repeat the columns of
/// <c>cfg.FormulaDependency</c> (`02a-db-schema.md` line 401) and the type
/// <c>Ecr.Expressions.Binding.ExtractedDependency</c> from `05d`, and
/// <c>FormulaEngine.ExtractDependencies</c> in its <c>TODO</c> says directly
/// "delegate to dependencyExtractor and <b>project into the contract type</b>".
/// The columns <c>Id</c>, <c>SourceKind</c>, <c>FormulaDefId</c>, <c>BindingId</c>
/// are not included here: they are set by whoever stores the dependency, not by whoever
/// extracts it from the expression.
/// </remarks>
/// <param name="DependsOnKind">0 Cell, 1 Header, 2 Registry, 3 CrossPeriod, 4 CrossProject, 5 CrossPeriodAbsolute (<c>[Period:#k]</c>, k у <c>PeriodOffset</c>).</param>
/// <param name="TableDefId">Таблиця, на яку вказує залежність.</param>
/// <param name="RowKey"><b>Конкретний</b> рядок; <c>null</c> для предиката (B03 §4).</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="FilterJson">Предикат для <c>RowMode = Dynamic</c>.</param>
/// <param name="PeriodOffset"><c>[Period:-1]</c> → −1.</param>
/// <param name="SortOrder">Position in the expanded range.</param>
public sealed record FormulaDependencyRef(
    byte DependsOnKind,
    int? TableDefId,
    string? RowKey,
    int? ColumnDefId,
    string? FilterJson,
    short? PeriodOffset,
    int SortOrder)
{
    /// <summary>
    /// Код формули, на яку посилається токен <c>!Code</c>; <c>null</c> — це
    /// залежність іншого виду.
    /// </summary>
    /// <remarks>
    /// ⛔ Unpacking lives HERE, in one place, because the encoding is non-obvious:
    /// <c>cfg.FormulaDependency</c> has no column for the symbol name, so the AST
    /// walk puts it into <see cref="RowKey"/> with an empty
    /// <see cref="TableDefId"/>. Repeating this guess on the caller's side
    /// would mean that a change of encoding silently corrupts the evaluation graph: a reference
    /// to a cell always has a table, and <c>!Code</c> never does.
    /// </remarks>
    public string? FormulaCode
        => DependsOnKind == DependencyExtractor.KindCell && TableDefId is null ? RowKey : null;
}

/// <summary>
/// Extraction result: dependencies and remarks obtained in one walk.
/// </summary>
/// <remarks>
/// ⛔ Зауваження повертаються РАЗОМ із залежностями, а не збираються окремою
/// перевіркою. Резолвінг посилань — це і є той самий обхід: він або дає
/// залежність, або пояснює, чому не дав («колонки „Apr“ немає в таблиці»).
/// Розділити їх означало б обходити вираз двічі й отримати два переліки
/// зауважень, які розходяться, — а на цьому тримається <c>ФВ-9.15a</c>:
/// редактор каже те саме, що публікація, і на тих самих позиціях.
/// </remarks>
/// <param name="Dependencies">Expanded dependencies of the expression.</param>
/// <param name="Diagnostics">What was not resolved; empty — everything was resolved.</param>
public sealed record DependencyExtraction(
    IReadOnlyList<FormulaDependencyRef> Dependencies,
    IReadOnlyList<ExpressionDiagnostic> Diagnostics);

/// <summary>
/// Dependency extraction context: what is not in the expression itself, but without
/// which shortened reference forms are not resolved (02b §3.1).
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, rationale — solid.</b> The fields literally repeat the parameters of
/// <c>DependencyExtractor.Extract(AstNode, int currentTableDefId,
/// string? currentRowKey, …, int? currentColumnDefId)</c> and
/// <c>ReferenceResolver.Resolve(...)</c> from `05d`.
///
/// ⚠ Поля <c>TemplateVersionId</c> тут БІЛЬШЕ НЕМАЄ (<c>H-3</c>). Воно існувало
/// рівно заради того, щоб порт сам дістав знімок із кешу; тепер знімок
/// приходить параметром і сам несе свою версію. Лишити ідентифікатор означало б
/// дозволити виклик, у якому знімок і версія з різних місць.
/// </remarks>
/// <param name="CurrentTableDefId">Таблиця, в якій живе формула — для скорочених форм.</param>
/// <param name="CurrentRowKey">Рядок формули; <c>null</c> для формул рівня колонки.</param>
/// <param name="CurrentColumnDefId">
/// Колонка, яку підставляє плейсхолдер <c>{Month}</c>; <c>null</c> — формула не
/// прив'язана до місячної колонки.
/// </param>
public sealed record DependencyContext(
    int CurrentTableDefId,
    string? CurrentRowKey,
    int? CurrentColumnDefId);

/// <summary>
/// Evaluation graph node for <see cref="IFormulaEngine.BuildEvaluationOrder"/> —
/// contract projection of <c>cfg.FormulaDef</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, rationale — solid</b> (first it was "weak"; refined against
/// the schema after the Stage 0 review). The fields correspond to the columns of
/// <c>cfg.FormulaDef</c> (<c>02a</c> line 374): a formula is identified by
/// <c>Id</c>, bound to <c>TableDefId</c>, and its <c>Scope</c> determines
/// which of <c>ColumnDefId</c>/<c>RowDefId</c> is filled — this is enforced
/// by the <c>CK_Formula_Scope</c> check. That is why the node operates on
/// <c>RowDefId</c>, not <c>RowKey</c>: a formula belongs to the row <b>definition</b>,
/// not to its key.
/// The sort result goes into <c>cfg.FormulaDef.EvaluationOrder</c> — it is
/// "computed at <c>Publish</c>, not at runtime" (FR-9.4).
/// </remarks>
/// <param name="FormulaDefId">Formula identifier — also the graph node.</param>
/// <param name="TableDefId">Table the formula belongs to.</param>
/// <param name="Scope">Level: column, row or cell.</param>
/// <param name="ColumnDefId">Column; filled for <c>Column</c> and <c>Cell</c>.</param>
/// <param name="RowDefId">Row; filled for <c>Row</c> and <c>Cell</c>.</param>
/// <param name="DependsOnFormulaDefIds">Formulas this one depends on.</param>
public sealed record FormulaNode(
    int FormulaDefId,
    int TableDefId,
    FormulaScope Scope,
    int? ColumnDefId,
    int? RowDefId,
    IReadOnlyList<int> DependsOnFormulaDefIds);
