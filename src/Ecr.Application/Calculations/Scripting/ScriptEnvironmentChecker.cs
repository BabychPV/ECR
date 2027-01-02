// src/Ecr.Application/Calculations/Scripting/ScriptEnvironmentChecker.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.Scripting;

/// <summary>Результат перевірки оточення.</summary>
/// <param name="Diagnostics">Діагностики оточення (без діагностик компілятора).</param>
/// <param name="RowTables">Розв'язані «живі» таблиці всіх речень <c>rows from</c>.</param>
/// <param name="ResultSourceMethodologyIds">Методології, чиї результати скрипт читає як колонки <c>Calculated</c>.</param>
public sealed record ScriptEnvironment(
    IReadOnlyList<ScriptDiagnostic> Diagnostics,
    IReadOnlyList<LiveTable> RowTables,
    IReadOnlyList<int> ResultSourceMethodologyIds);

/// <summary>
/// Перевірки скрипта, яким потрібна база (MS, план 5.2, 13.1, 13.2, 13.4, 13.9): одиниці, речовини, таблиці й
/// колонки, записи довідників, читання результатів інших методологій, цикл між методологіями.
/// </summary>
/// <param name="methodologies">Сховище методологій.</param>
/// <param name="drafts">Сховище чернеток (коди методологій для пояснення циклу).</param>
/// <param name="units">Довідник одиниць.</param>
/// <param name="registries">Довідники.</param>
/// <param name="sourceDocuments">Templates <c>DOCVALUE</c> may read.</param>
/// <param name="monthCodes">Naming of month columns that the template does not link.</param>
public sealed class ScriptEnvironmentChecker(
    IMethodologyStore methodologies,
    IMethodologyDraftStore drafts,
    IUnitCatalog units,
    IRegistryStore registries,
    MonthColumnCodes? monthCodes = null,
    ISourceDocumentValues? sourceDocuments = null)
{
    private readonly MonthColumnCodes _monthCodes = monthCodes ?? MonthColumnCodes.Default;

    /// <summary>Перевіряє скомпільований скрипт.</summary>
    /// <param name="script">Скрипт.</param>
    /// <param name="text">Текст (для місць, яких компілятор не позначив).</param>
    /// <param name="methodologyId">Методологія-власник версії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Діагностики оточення й розв'язані таблиці.</returns>
    public async Task<ScriptEnvironment> CheckAsync(
        CompiledScript script, string text, int methodologyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(text);

        var diagnostics = new List<ScriptDiagnostic>();
        var catalog = await units.GetAsync(ct).ConfigureAwait(false);

        CheckUnits(script, catalog, diagnostics);
        CheckOutputCodes(script, text, diagnostics);
        CheckHeaderReads(script, text, diagnostics);
        await CheckSubstancesAsync(script, text, methodologyId, diagnostics, ct).ConfigureAwait(false);

        var (resolved, streams) = await ResolveTablesAsync(script, methodologyId, diagnostics, ct).ConfigureAwait(false);
        var rowTables = ScriptOutputColumns.RowTables(script)
            .Select(t => resolved.GetValueOrDefault(t.ToString()))
            .OfType<LiveTable>()
            .DistinctBy(t => t.TableDefId)
            .ToList();

        var used = new List<UsedCalculated>();
        CheckMatchColumns(script, resolved, streams, diagnostics);
        CheckRowFields(script, rowTables, streams, diagnostics, used);
        CheckAliasColumns(script, resolved, diagnostics, used);

        await CheckEntriesAsync(script, diagnostics, ct).ConfigureAwait(false);
        await CheckRegistryRowFieldsAsync(script, text, diagnostics, ct).ConfigureAwait(false);
        await CheckSourcesAsync(script, text, diagnostics, ct).ConfigureAwait(false);

        var sources = await CheckResultReadsAsync(methodologyId, used, diagnostics, ct).ConfigureAwait(false);

        diagnostics.AddRange(ScriptUnitChecker.Check(script, catalog, rowTables));

        return new ScriptEnvironment(
            [.. diagnostics.Select((d, i) => (d, i)).OrderBy(x => x.d.Line).ThenBy(x => x.d.Column).ThenBy(x => x.i).Select(x => x.d)],
            rowTables,
            sources);
    }

    private static void CheckUnits(CompiledScript script, UnitCatalogSnapshot catalog, List<ScriptDiagnostic> diagnostics)
    {
        foreach (var use in script.Units)
        {
            if (!catalog.Units.ContainsKey(use.Code))
            {
                diagnostics.Add(new ScriptDiagnostic(
                    ScriptDiagnosticCodes.UnknownUnit, use.Line, use.Column, use.Length,
                    $"Unit '{use.Code}' does not exist in the unit catalogue.",
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["unit"] = use.Code }));
            }
        }
    }

    private static void CheckOutputCodes(CompiledScript script, string text, List<ScriptDiagnostic> diagnostics)
    {
        foreach (var output in script.Outputs.Where(o => !EcrCode.TryCreate(o.Code, out _)))
        {
            var span = ScriptTextLocator.FindOutput(text, output.Code);
            diagnostics.Add(ScriptDiagnostic.At(
                ScriptEnvironmentCodes.InvalidOutputCode, span,
                $"Output code '{output.Code}' is invalid: use Latin letters, digits and '_', start with a letter, at most 64 characters.",
                ("code", output.Code)));
        }
    }

    /// <summary>F333: <c>header.X</c> gives an error in every row; the text names the way that works.</summary>
    private static void CheckHeaderReads(CompiledScript script, string text, List<ScriptDiagnostic> diagnostics)
        => diagnostics.AddRange(ScriptRegistryScopes.Roots(script)
            .SelectMany(HeaderReads.In)
            .DistinctBy(h => (h.Position, h.Name))
            .Select(h => ScriptDiagnostic.At(
                ScriptEnvironmentCodes.HeaderNotAvailable, SpanAt(text, h.Position, "header.".Length + h.Name.Length),
                HeaderReads.Text(h.Name), ("field", h.Name))));

    private async Task CheckSubstancesAsync(
        CompiledScript script, string text, int methodologyId, List<ScriptDiagnostic> diagnostics, CancellationToken ct)
    {
        if (script.Substances.Count == 0)
        {
            return;
        }

        // ✎ c11-10: код у кількох довідниках речовин розв'язується довідником, який уже вживає методологія; інакше —
        // діагностика з кодами записів (ними автор пише речовину однозначно), а не мовчазний «менший Id».
        var candidates = await methodologies.FindSubstanceCandidatesAsync(script.Substances, methodologyId, ct).ConfigureAwait(false);
        var resolution = ScriptSubstanceResolver.Resolve(script.Substances, new Dictionary<long, string>(), candidates);
        foreach (var code in script.Substances)
        {
            if (resolution.Ambiguous.TryGetValue(code, out var options))
            {
                var entries = string.Join(", ", options.Select(o => $"{o.EntryCode} ({o.RegistryCode})"));
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptDiagnosticCodes.AmbiguousSubstance, ScriptTextLocator.FindLiteral(text, code),
                    $"Substance '{code}' exists in several substance registries ({entries}): write the entry code instead.",
                    ("code", code),
                    ("entries", entries)));
            }
            else if (!resolution.Found.ContainsKey(code))
            {
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptDiagnosticCodes.UnknownSubstance, ScriptTextLocator.FindLiteral(text, code),
                    $"Substance '{code}' was not found in the substance registry.",
                    ("code", code)));
            }
        }
    }

    /// <summary>
    /// Таблиці скрипта: таблиця останньої опублікованої версії шаблону; немає — для <c>rows from</c> без коду шаблону —
    /// суб'єкт зовнішнього розрахунку з цим кодом, що рахує цю методологію (<see cref="CalcStreamSource.Runs"/>, правило
    /// прогону). Таблиця шаблону має перевагу: документний прогін читає саме її, а прогін суб'єкта коду речення не читає.
    /// </summary>
    private async Task<(Dictionary<string, LiveTable> Resolved, HashSet<string> Streams)> ResolveTablesAsync(
        CompiledScript script, int methodologyId, List<ScriptDiagnostic> diagnostics, CancellationToken ct)
    {
        var resolved = new Dictionary<string, LiveTable>(StringComparer.Ordinal);
        var streams = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rowRefs = script.Rows.SelectMany(r => r.Tables).Select(t => t.ToString()).ToHashSet(StringComparer.Ordinal);

        var refs = script.Rows.SelectMany(r => r.Tables).Concat(script.Tables.Values);
        foreach (var reference in refs)
        {
            var key = reference.ToString();
            if (!seen.Add(key))
            {
                continue;
            }

            var live = await methodologies
                .FindLiveTablesByCodeAsync(reference.TableCode, reference.TemplateCode, ct)
                .ConfigureAwait(false);

            var runners = live.Count == 0 && reference.TemplateCode is null && rowRefs.Contains(key)
                ? (await methodologies.FindCalcSubjectsByCodeAsync(reference.TableCode, ct).ConfigureAwait(false))
                    .Where(s => s.Runs(methodologyId))
                    .ToList()
                : [];
            if (runners.Any(s => s.IsActive))
            {
                // ✎ fx-script-check-external-streams: поля рядка дає джерело суб'єкта (запит чи сутність, розпаковка) —
                // статичної схеми немає, тож колонки речень із потоком не перевіряються (як і в прогоні без документа).
                streams.Add(key);
            }
            else if (runners.Count > 0)
            {
                // ✎ debts-1216 (огляд #1273): вимкнений суб'єкт прогін не рахує (RunCalcSubjectHandler відмовляє) — рядків
                // скрипту він не дасть; та сама діагностика «таблиці немає», з поясненням, чому.
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptDiagnosticCodes.UnknownTable, reference.Span,
                    $"Calculation subject '{key}' is inactive: it does not run, so it gives no rows. Turn it on or read another source.",
                    ("table", key)));
            }
            else if (live.Count == 0)
            {
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptDiagnosticCodes.UnknownTable, reference.Span,
                    $"Table '{key}' was not found in the latest published version of any template.",
                    ("table", key)));
            }
            else if (live.Select(t => t.TemplateId).Distinct().Count() > 1)
            {
                var templates = string.Join(", ", live.Select(t => t.TemplateCode).Distinct(StringComparer.Ordinal));
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptDiagnosticCodes.AmbiguousTable, reference.Span,
                    $"Table '{key}' exists in several templates ({templates}): write 'Template.Table'.",
                    ("table", key),
                    ("templates", templates)));
            }
            else
            {
                resolved[key] = live[0];
            }
        }

        return (resolved, streams);
    }

    private static void CheckMatchColumns(
        CompiledScript script, Dictionary<string, LiveTable> resolved, HashSet<string> streams, List<ScriptDiagnostic> diagnostics)
    {
        foreach (var clause in script.Rows)
        {
            var tables = clause.Tables.Select(t => resolved.GetValueOrDefault(t.ToString())).OfType<LiveTable>().ToList();
            if (tables.Count == 0 || clause.Tables.Any(t => streams.Contains(t.ToString())))
            {
                continue;
            }

            foreach (var (column, span) in MatchColumnsOf(clause.Where).Concat(MatchColumnsOf(clause.Active)))
            {
                if (!MatchColumns.IsSpecial(column) && !tables.Any(t => t.Columns.Any(c => string.Equals(c.Code, column, StringComparison.OrdinalIgnoreCase))))
                {
                    diagnostics.Add(UnknownColumn(span, column, string.Join(", ", clause.Tables.Select(t => t.ToString()))));
                }
            }
        }
    }

    private static IEnumerable<(string Column, ScriptSpan Span)> MatchColumnsOf(MatchNode? node)
    {
        switch (node)
        {
            case null:
                yield break;
            case MatchAnd a:
                foreach (var x in MatchColumnsOf(a.Left).Concat(MatchColumnsOf(a.Right)))
                {
                    yield return x;
                }

                break;
            case MatchOr o:
                foreach (var x in MatchColumnsOf(o.Left).Concat(MatchColumnsOf(o.Right)))
                {
                    yield return x;
                }

                break;
            case MatchNot n:
                foreach (var x in MatchColumnsOf(n.Operand))
                {
                    yield return x;
                }

                break;
            case MatchEquals e:
                yield return (e.Column, e.Span);
                break;
            case MatchIn i:
                yield return (i.Column, i.Span);
                break;
            default:
                break;
        }
    }

    private void CheckRowFields(
        CompiledScript script, List<LiveTable> rowTables, HashSet<string> streams, List<ScriptDiagnostic> diagnostics, List<UsedCalculated> used)
    {
        if (rowTables.Count == 0)
        {
            return;
        }

        // ✎ debts-1216 (огляд #1273): пропуск — лише для речень із потоком. Є речення лише з таблицями шаблону — документний
        // прогін читає їхні рядки, тож обов'язкове поле, якого немає в таблицях шаблону, — unknownColumn, хоч би скільки
        // потоків було в інших реченнях.
        var templateOnly = script.Rows.Any(r => r.Tables.Count > 0 && r.Tables.All(t => !streams.Contains(t.ToString())));
        var names = string.Join(", ", script.Rows
            .SelectMany(r => r.Tables)
            .Select(t => t.ToString())
            .Where(t => !streams.Contains(t))
            .Distinct(StringComparer.Ordinal));

        foreach (var field in script.RowFields)
        {
            Resolution? hit = null;
            LiveTable? byMonth = null;
            foreach (var table in rowTables)
            {
                var r = Resolve(table, field.Name, field.IsMonthly);
                byMonth ??= r.NeedsMonth ? table : null;
                if (r.Found)
                {
                    hit = r;
                    if (r.Calculated is not null)
                    {
                        used.Add(new UsedCalculated(table, r.Calculated, field.Span, field.IsOptional));
                    }

                    break;
                }
            }

            // Необов'язкове поле (`row.X?`) — як у публікації формул: описка в його імені не відмова. Поле, якого немає в
            // таблицях шаблону, коли кожне речення з таблицею шаблону читає й потік, може прийти з потоку (схема невідома).
            if (hit is null && !field.IsOptional && templateOnly)
            {
                diagnostics.Add(byMonth is null
                    ? UnknownColumn(field.Span, field.Name, names)
                    : ScriptDiagnostic.At(
                        ScriptEnvironmentCodes.ReadByMonth, field.Span,
                        $"'{field.Name}' of {byMonth.TableCode} is kept by month: write row.{field.Name}[month], for example row.{field.Name}[period.Month].",
                        ("column", field.Name), ("table", byMonth.TableCode)));
            }
        }
    }

    private void CheckAliasColumns(
        CompiledScript script,
        Dictionary<string, LiveTable> resolved,
        List<ScriptDiagnostic> diagnostics,
        List<UsedCalculated> used)
    {
        foreach (var (alias, columns) in script.TableColumns)
        {
            if (!script.Tables.TryGetValue(alias, out var reference)
                || !resolved.TryGetValue(reference.ToString(), out var table))
            {
                continue;
            }

            foreach (var column in columns)
            {
                var r = Resolve(table, column.Name, column.IsMonthly);
                if (r.Found)
                {
                    if (r.Calculated is not null)
                    {
                        used.Add(new UsedCalculated(table, r.Calculated, column.Span, IsOptional: false));
                    }
                }
                else if (r.NeedsMonth)
                {
                    diagnostics.Add(ScriptDiagnostic.At(
                        ScriptEnvironmentCodes.AliasReadByMonth, column.Span,
                        $"'{column.Name}' of {reference} is kept by month: write {alias}.{column.Name}[month], for example {alias}.{column.Name}[period.Month].",
                        ("column", column.Name), ("table", reference.ToString()), ("alias", alias)));
                }
                else
                {
                    diagnostics.Add(UnknownColumn(column.Span, column.Name, reference.ToString()));
                }
            }
        }
    }

    private async Task CheckEntriesAsync(CompiledScript script, List<ScriptDiagnostic> diagnostics, CancellationToken ct)
    {
        var registryIds = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in script.RegistryEntries)
        {
            if (!registryIds.TryGetValue(entry.RegistryCode, out var registryId))
            {
                var definition = await registries.FindDefinitionAsync(entry.RegistryCode, ct).ConfigureAwait(false);
                registryId = definition?.Id;
                registryIds[entry.RegistryCode] = registryId;
            }

            var exists = registryId is { } id
                         && await registries.FindEntryByCodeAsync(id, entry.EntryCode, ct).ConfigureAwait(false) is not null;
            if (!exists)
            {
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptDiagnosticCodes.UnknownRegistryEntry, entry.Span,
                    $"Entry '{entry.EntryCode}' was not found in registry '{entry.RegistryCode}'.",
                    ("registry", entry.RegistryCode),
                    ("entry", entry.EntryCode)));
            }
        }
    }

    /// <summary>
    /// ✎ D-580 / огляд M5: <c>ROW.&lt;поле&gt;{.&lt;поле&gt;}</c> в умові/виразі REG* — поле є в довіднику з літерального коду, проміжні
    /// сегменти — <c>Lookup</c> (як перевірки 15–20 формул, FEATURE-REGISTRY-TABLES §5.5); помилка — при збереженні й публікації,
    /// а не <c>#REF</c> у кожному рядку прогону.
    /// F446: a registry or a PI calculation that does not exist is named here too: a run would only give nothing in every row.
    /// </summary>
    private async Task CheckRegistryRowFieldsAsync(CompiledScript script, string text, List<ScriptDiagnostic> diagnostics, CancellationToken ct)
    {
        var definitions = new Dictionary<string, Domain.Entities.Configuration.RegistryDef?>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<(string, string)>();
        var checkedNames = new HashSet<(string, string, int)>();
        var knownStreams = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in ScriptRegistryScopes.Roots(script))
        {
            var pending = new Stack<(global::Ecr.Expressions.Ast.AstNode Node, string? Row)>();
            pending.Push((root, null));
            while (pending.Count > 0)
            {
                var (node, row) = pending.Pop();
                switch (node)
                {
                    case global::Ecr.Expressions.Ast.RowFieldNode field when row is not null:
                        var path = string.Join('.', field.Path);
                        if (reported.Contains((row, path)))
                        {
                            break;
                        }

                        var definition = await DefinitionAsync(row).ConfigureAwait(false);
                        if (definition is not null && await RowFieldProblemAsync(definition, field.Path, ct).ConfigureAwait(false) is { } problem)
                        {
                            reported.Add((row, path));
                            diagnostics.Add(ScriptDiagnostic.At(
                                ScriptDiagnosticCodes.RegistryFieldUnknown, SpanAt(text, field.Position, "ROW.".Length + path.Length),
                                $"ROW.{path}: {problem} in registry '{row}'.", ("registry", row), ("field", path)));
                        }

                        break;
                    case global::Ecr.Expressions.Ast.FunctionNode call:
                        var opens = global::Ecr.Expressions.Evaluation.RegistryForms.RowScopeNames.Contains(call.Name);
                        var code = opens && call.Arguments.Count > 0
                            && call.Arguments[0] is global::Ecr.Expressions.Ast.LiteralNode { Value: string literal } ? literal : null;
                        if (call.Arguments.Count > 0 && call.Arguments[0] is global::Ecr.Expressions.Ast.LiteralNode { Value: string { Length: > 0 } named } place
                            && checkedNames.Add((call.Name.ToUpperInvariant(), named, place.Position))
                            && await UnknownNameAsync(call.Name, named).ConfigureAwait(false) is { } unknown)
                        {
                            diagnostics.Add(ScriptDiagnostic.At(
                                unknown.Code, SpanAt(text, place.Position, named.Length + 2), unknown.Text, (unknown.Param, named)));
                        }

                        for (var i = call.Arguments.Count - 1; i >= 0; i--)
                        {
                            pending.Push((call.Arguments[i], opens && i > 0 ? code : row));
                        }

                        break;
                    case global::Ecr.Expressions.Ast.UnaryNode unary:
                        pending.Push((unary.Operand, row));
                        break;
                    case global::Ecr.Expressions.Ast.BinaryNode binary:
                        pending.Push((binary.Right, row));
                        pending.Push((binary.Left, row));
                        break;
                    case global::Ecr.Expressions.Ast.ConditionalNode conditional:
                        pending.Push((conditional.WhenFalse, row));
                        pending.Push((conditional.WhenTrue, row));
                        pending.Push((conditional.Condition, row));
                        break;
                    default:
                        break;
                }
            }
        }

        return;

        async Task<Domain.Entities.Configuration.RegistryDef?> DefinitionAsync(string code)
        {
            if (!definitions.TryGetValue(code, out var definition))
            {
                definition = await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false);
                definitions[code] = definition;
            }

            return definition;
        }

        async Task<(string Code, string Param, string Text)?> UnknownNameAsync(string function, string code)
        {
            if (RegistryReaders.Contains(function))
            {
                return await DefinitionAsync(code).ConfigureAwait(false) is null
                    ? (ScriptDiagnosticCodes.UnknownRegistry, "registry", $"Registry '{code}' does not exist.")
                    : null;
            }

            if (!string.Equals(function, global::Ecr.Expressions.Evaluation.ReferenceStreamForms.Name, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!knownStreams.TryGetValue(code, out var known))
            {
                known = (await methodologies.FindCalcSubjectsByCodeAsync(code, ct).ConfigureAwait(false)).Count > 0;
                knownStreams[code] = known;
            }

            return known ? null : (ScriptDiagnosticCodes.UnknownStream, "stream", $"PI calculation '{code}' does not exist.");
        }
    }

    /// <summary>Functions whose first argument is the code of a registry.</summary>
    private static readonly HashSet<string> RegistryReaders = new(
        [.. global::Ecr.Expressions.Evaluation.RegistryForms.RowScopeNames, global::Ecr.Expressions.Evaluation.RegistryForms.Find,
            global::Ecr.Expressions.Evaluation.RegistryForms.Applicable],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>F446: template, table and row of every <c>DOCVALUE</c>, by the check of the publication (<see cref="MethodologySourceChecks"/>).</summary>
    private async Task CheckSourcesAsync(CompiledScript script, string text, List<ScriptDiagnostic> diagnostics, CancellationToken ct)
    {
        if (sourceDocuments is null || script.SourceCalls.Count == 0)
        {
            return;
        }

        var sources = new global::Ecr.Expressions.Binding.SourceTemplateCatalog(
            await sourceDocuments.ListSourceTemplatesAsync(ct).ConfigureAwait(false));
        foreach (var (_, problem) in MethodologySourceChecks.Find(script.SourceCalls.Select(call => ("script", call)), sources))
        {
            diagnostics.Add(ScriptDiagnostic.At(
                ScriptDiagnosticCodes.UnknownSource, SpanAt(text, problem.Position, problem.Length), problem.Message,
                [.. (problem.MessageParams ?? new Dictionary<string, string>()).Select(p => (p.Key, p.Value))]) with
            {
                TextKey = problem.MessageKey,
            });
        }
    }

    /// <summary>Чому шлях поля не читається: поля немає, або проміжний сегмент не <c>Lookup</c>; <c>null</c> — усе гаразд.</summary>
    private async Task<string?> RowFieldProblemAsync(
        Domain.Entities.Configuration.RegistryDef definition, IReadOnlyList<string> path, CancellationToken ct)
    {
        var current = definition;
        for (var i = 0; i < path.Count; i++)
        {
            var field = current.Fields.FirstOrDefault(f => string.Equals(f.Code, path[i], StringComparison.OrdinalIgnoreCase));
            if (field is null)
            {
                return $"field '{path[i]}' does not exist";
            }

            if (i == path.Count - 1)
            {
                return null;
            }

            if (field.DataType != CellDataType.Lookup || field.RefRegistryDefId is not { } target
                || await registries.FindDefinitionByIdAsync(target, ct).ConfigureAwait(false) is not { } next)
            {
                return $"field '{path[i]}' is not a Lookup";
            }

            current = next;
        }

        return null;
    }

    private static ScriptSpan SpanAt(string text, int position, int length)
    {
        var start = Math.Clamp(position, 0, text.Length);
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < start; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        return new ScriptSpan(start, Math.Max(1, Math.Min(length, text.Length - start)), line, start - lineStart + 1);
    }

    private async Task<IReadOnlyList<int>> CheckResultReadsAsync(
        int methodologyId,
        List<UsedCalculated> used,
        List<ScriptDiagnostic> diagnostics,
        CancellationToken ct)
    {
        if (used.Count == 0)
        {
            return [];
        }

        var tableIds = used.Select(u => u.Table.TableDefId).Distinct().ToList();
        var bindings = await methodologies.GetColumnResultBindingsAsync(tableIds, ct).ConfigureAwait(false);
        var sources = new SortedSet<int>();

        foreach (var use in used)
        {
            var bound = bindings.Where(b => b.ColumnDefId == use.Column.Id).ToList();
            if (bound.Count == 0)
            {
                // Колонка-результат без активної прив'язки: читати нічого (§13.9). Необов'язкове поле — `null`.
                if (!use.IsOptional)
                {
                    diagnostics.Add(UnknownColumn(use.Span, use.Column.Code, use.Table.TableCode, "noActiveBinding"));
                }

                continue;
            }

            if (bound.Any(b => b.MethodologyId == methodologyId))
            {
                diagnostics.Add(ScriptDiagnostic.At(
                    ScriptEnvironmentCodes.ReadsOwnOutput, use.Span,
                    $"Column '{use.Column.Code}' holds an output of this very methodology: a script cannot read its own result.",
                    ("column", use.Column.Code)));
                continue;
            }

            foreach (var binding in bound)
            {
                sources.Add(binding.MethodologyId);
            }
        }

        // Цикл між методологіями: джерело (транзитивно, за матеріалізованими залежностями опублікованих версій)
        // залежить від цієї.
        var reported = new HashSet<int>();
        foreach (var source in sources)
        {
            var path = await FindPathAsync(source, methodologyId, ct).ConfigureAwait(false);
            if (path is null || !reported.Add(source))
            {
                continue;
            }

            var named = await NamesAsync([methodologyId, .. path], ct).ConfigureAwait(false);
            var use = used.First(u => bindings.Any(b => b.ColumnDefId == u.Column.Id && b.MethodologyId == source));
            diagnostics.Add(ScriptDiagnostic.At(
                ScriptEnvironmentCodes.ResultCycle, use.Span,
                $"Results of methodologies form a cycle: {named}.",
                ("path", named)));
        }

        return [.. sources];
    }

    /// <summary>Шлях від <paramref name="from"/> до <paramref name="target"/> за ребрами «хто від кого залежить».</summary>
    private async Task<List<int>?> FindPathAsync(int from, int target, CancellationToken ct)
    {
        var parents = new Dictionary<int, int> { [from] = from };
        var queue = new Queue<int>();
        queue.Enqueue(from);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current == target)
            {
                var path = new List<int>();
                for (var n = current; ; n = parents[n])
                {
                    path.Add(n);
                    if (n == from)
                    {
                        break;
                    }
                }

                path.Reverse();
                return path;
            }

            var edges = await methodologies.GetMethodologyDependenciesAsync([current], ct).ConfigureAwait(false);
            if (!edges.TryGetValue(current, out var next))
            {
                continue;
            }

            foreach (var n in next.Where(n => parents.TryAdd(n, current)))
            {
                queue.Enqueue(n);
            }
        }

        return null;
    }

    private async Task<string> NamesAsync(IEnumerable<int> ids, CancellationToken ct)
    {
        var names = new List<string>();
        foreach (var id in ids)
        {
            var methodology = await drafts.FindAsync(id, ct).ConfigureAwait(false);
            names.Add(methodology?.Code ?? "#" + id.ToString(CultureInfo.InvariantCulture));
        }

        return string.Join(" -> ", names);
    }

    private static ScriptDiagnostic UnknownColumn(ScriptSpan span, string column, string table, string? reason = null)
    {
        var pairs = new List<(string, string)> { ("column", column), ("table", table) };
        if (reason is not null)
        {
            pairs.Add(("reason", reason));
        }

        return ScriptDiagnostic.At(
            ScriptDiagnosticCodes.UnknownColumn, span,
            reason is null
                ? $"Column '{column}' was not found in {table}."
                : $"Column '{column}' of {table} holds a calculated result, but no active binding writes it.",
            [.. pairs]);
    }

    /// <summary>Розв'язання входу в колонку живої таблиці (план 13.2: псевдонім місяця, інакше звичайний код місяця).</summary>
    private Resolution Resolve(LiveTable table, string name, bool monthly)
    {
        if (!monthly && table.Columns.FirstOrDefault(c => string.Equals(c.Code, name, StringComparison.OrdinalIgnoreCase)) is { } exact)
        {
            return new Resolution(true, exact.DataType == CellDataType.Calculated ? exact : null);
        }

        // Columns that hold the name in some month, a result first: the read of a result makes a dependency, and the search for
        // cycles starts from it.
        var monthNames = table.MonthNames(_monthCodes);
        var held = table.Columns
            .Where(c => monthNames.NamesOf(c.Id, c.Code, c.IsMonthColumn ? c.MonthNumber : null).Contains(name, StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(c => c.DataType == CellDataType.Calculated)
            .ThenBy(c => c.MonthNumber)
            .FirstOrDefault();
        var result = held?.DataType == CellDataType.Calculated ? held : null;
        var isInputName = table.MonthAliases.Contains(name, StringComparer.OrdinalIgnoreCase);
        if (monthly)
        {
            // Місячна колонка: достатньо, щоб розв'язувався хоч один місяць.
            return new Resolution(held is not null || isInputName, result);
        }

        // An entered month column with a link comes as an argument of the month; a result has no value without a month.
        var found = DerivedArgumentNames.All.Contains(name, StringComparer.OrdinalIgnoreCase) || (result is null && isInputName);
        return new Resolution(found, null, NeedsMonth: !found && held is not null);
    }

    /// <summary>What a name of the script means in a table.</summary>
    /// <param name="Found">Read as written.</param>
    /// <param name="Calculated">Result column behind it.</param>
    /// <param name="NeedsMonth">The name exists, but only by month.</param>
    private sealed record Resolution(bool Found, LiveColumn? Calculated, bool NeedsMonth = false);

    private sealed record UsedCalculated(LiveTable Table, LiveColumn Column, ScriptSpan Span, bool IsOptional);
}
