import type {
  ExpressionDialect,
  ExpressionFunctionDto,
  ExpressionMetadataDto,
  ExpressionSymbolDto,
} from '@/api/types';
import {
  bracketAt,
  slotAfter,
  type BracketContext,
  type ColumnSymbol,
  type StructureIndex,
  type TableSymbol,
} from './references';
import { sourceArgumentAt, sourceArgumentOptions, type SourceArgument } from './sourceArguments';

/**
 * What exactly is completed at this position, and with what.
 *
 * ⛔ A pure function, separate from Monaco, and not for the sake of purity. Rendering the heavy
 * component in jsdom takes minutes (`D1-12`), and checking autocompletion through the
 * editor would be a test that gets disabled first. Here we check exactly
 * what breaks: WHICH prefix was recognised and WHAT it suggests.
 */

/** Kind of symbol being completed. */
export type CompletionKind =
  | 'constant'
  | 'formula'
  | 'argument'
  | 'header'
  | 'function'
  | 'column'
  | 'row'
  | 'table'
  | 'sheet'
  | 'keyword'
  | 'hint';

/** What was recognised at the position: a symbol by prefix, a function or a `[…]` link. */
type ContextKind = 'constant' | 'formula' | 'argument' | 'header' | 'function' | 'cell' | 'source';

/**
 * Explanation instead of an empty list.
 *
 * ⛔ An empty list after `[` or `CST.` reads as "there are no hints in this
 * editor", although what is actually missing is CONTEXT: the selected version. A key, not
 * text: the module is pure and does not know the string catalogue; the label is localised by the
 * place that registers the provider (`monaco.ts`).
 */
export type HintKey =
  | 'pickTemplateVersion'
  | 'pickTemplateVersionHeaders'
  | 'noHeaders'
  | 'pickMethodologyVersion'
  | 'noConstants'
  | 'noFormulas'
  | 'noArguments';

/** One substitution option. */
export interface CompletionItem {
  /** What to insert. */
  readonly insert: string;
  /** What to show in the list. */
  readonly label: string;
  /** Kind: determines the icon and the sorting. */
  readonly kind: CompletionKind;
  /** Right-hand column of the list: unit, result type. */
  readonly detail?: string | undefined;
  /** Explanation under the list. */
  readonly documentation?: string | undefined;
  /**
   * Function tier, from the SERVER (`DialectCatalog`).
   *
   * ⛔ `Extension` means "the current engine cannot do this", and showing such a
   * function without a marker would invite writing an expression that has nothing to
   * be checked against. This module deliberately does not compose the marker text: it is pure and
   * is tested without the string catalogue, and the label is localised by the place that
   * registers the provider.
   *
   * ⚠ In a version with `NumericMode = Legacy` there are no such functions in the list
   * at all: the server does not return them (`ECR-CALC-0433`).
   */
  readonly tier?: string | undefined;
  /** Second column of the signature: human-readable name of the column, row, table. */
  readonly description?: string | undefined;
  /**
   * Reference segment that is followed by the next one (`[R1].[…`): the substitution appends
   * `].[` and opens the list again, now of columns.
   */
  readonly chain?: boolean | undefined;
  /** Whether to close the segment with `]` (not for `WHERE `: a condition is written next). */
  readonly close?: boolean | undefined;
  /** Order in the list: groups by role, within a group, structure order. */
  readonly sort?: string | undefined;
  /** For a function, its description from the server so the hint can show help. */
  readonly fn?: ExpressionFunctionDto | undefined;
  /** For `hint`, which explanation to show. */
  readonly hint?: HintKey | undefined;
}

/**
 * Everything the editor hints are built from, at the moment of the request.
 *
 * ⚠ The source function returns this anew each time (`monaco.ts`): metadata and
 * structure arrive later than the provider registration and change together with the
 * selected version.
 */
export interface EditorSymbols {
  readonly dialect?: ExpressionDialect | undefined;
  readonly metadata: ExpressionMetadataDto | undefined;
  /** Structure of the template version; `undefined` means there is no version or it is still in flight. */
  readonly structure?: StructureIndex | undefined;
  /** Table the expression lives in. */
  readonly tableDefId?: number | undefined;
  readonly hasTemplateVersion?: boolean | undefined;
  readonly hasMethodologyVersion?: boolean | undefined;
}

/**
 * Characters after which the list opens BY ITSELF, without Ctrl+Space.
 *
 * ⛔ Here and not in `monaco.ts`: that module is not loaded in jsdom, and a list
 * of triggers declared only there would be checked by no one. `'` is the literal of the `DOCVALUE` argument (source selection, AC-5; outside
 * it there are no hints in the string). `[` is a reference to
 * the structure, `.` is `CST.`/`HDR.` and the next part of an argument name, `@` is an
 * argument, `!` is a formula. Words (`SU` → `SUM`) are suggested without a trigger,
 * via the editor's `quickSuggestions`.
 */
export const TriggerCharacters: readonly string[] = ['[', '.', '!', '@', "'"];

/** What we complete and which fragment of text we replace. */
interface CompletionContext {
  /** Recognised kind. */
  readonly kind: ContextKind;
  /** Start of the fragment replaced by the substitution (offset in characters). */
  readonly replaceFrom: number;
  /** Part of the name already typed, for filtering. */
  readonly typed: string;
  /** For `cell`, the chain of preceding segments. */
  readonly bracket?: BracketContext;
  /** ✎ hse400-direct-ref P1: for `source`, the `DOCVALUE` argument whose literal contains the cursor. */
  readonly source?: SourceArgument;
}

/**
 * Language prefixes (`02b` §3.4) in the order they are checked.
 *
 * ⚠ `CST.` and `HDR.` come BEFORE the single-letter ones: otherwise `!` and `@` would never reach
 * the check in text such as `CST.X`, because the dot has already decided everything.
 */
const Prefixes: readonly {
  readonly text: string;
  readonly kind: CompletionKind & ContextKind;
  /** Dialects in which the prefix means a reference. */
  readonly dialects: readonly ExpressionDialect[];
}[] = [
  { text: 'CST.', kind: 'constant', dialects: ['Methodology'] },
  // A methodology does not get the document header: the server refuses such a read.
  { text: 'HDR.', kind: 'header', dialects: ['Template'] },
  // ⛔ In the template dialect `!` is negation (`02b` §2, line 8), not a
  // reference to a formula: suggesting formula names after it would
  // teach writing an expression that cannot be resolved.
  { text: '!', kind: 'formula', dialects: ['Methodology'] },
  { text: '@', kind: 'argument', dialects: ['Methodology'] },
];

/**
 * Determines what is being completed to the left of the cursor.
 *
 * @param text The whole expression text.
 * @param offset Cursor position, as an offset in characters from the start.
 * @returns Completion context; `null` means there is nothing to complete.
 */
export function completionAt(
  text: string,
  offset: number,
  dialect?: ExpressionDialect,
): CompletionContext | null {
  const before = text.slice(0, Math.max(0, Math.min(offset, text.length)));

  // ✎ hse400-direct-ref P1 (AC-5): the DOCVALUE argument literal is the only string where there is something to suggest (template → table →
  // source row). Checked BEFORE "inside a string, nothing".
  const source = sourceArgumentAt(before);
  if (source !== null) {
    return { kind: 'source', replaceFrom: before.length - source.typed.length, typed: source.typed, source };
  }

  // ⛔ The string check comes FIRST, before prefix recognition. The reverse order
  // seems equivalent and is not: in `'@Fuel` the `@` prefix is found earlier
  // than anyone asks whether we are in text at all, and the editor offers to insert
  // an argument name inside the constant the user is typing right now.
  if (insideString(before)) {
    return null;
  }

  // Reference segment `[…]`: code is written inside it, not an expression.
  const bracket = bracketAt(text, before.length);

  if (bracket !== null) {
    return {
      kind: 'cell',
      replaceFrom: bracket.replaceFrom,
      typed: bracket.typed,
      bracket,
    };
  }

  const allows = (dialects: readonly ExpressionDialect[]): boolean =>
    dialect === undefined || dialects.includes(dialect);

  // ⛔ An argument name may contain dots (`@GCV.HSE400_FG_Makat_Methane`,
  // `02b` §3.4): 2534 of the 4230 references in the corpus. Without this branch, after a dot
  // the argument list would be replaced by the function list.
  if (allows(['Methodology'])) {
    const argument = /@((?:[A-Za-z_]\w*)(?:\.\w*)*)?$/.exec(before);

    if (argument !== null) {
      const typed = argument[1] ?? '';
      return { kind: 'argument', replaceFrom: before.length - typed.length, typed };
    }
  }

  // The name already typed: letters, digits and underscores.
  const typed = /[A-Za-z0-9_]*$/.exec(before)?.[0] ?? '';
  const head = before.slice(0, before.length - typed.length);

  for (const { text: prefix, kind, dialects } of Prefixes) {
    if (head.endsWith(prefix) && allows(dialects)) {
      return { kind, replaceFrom: before.length - typed.length, typed };
    }
  }

  // ⛔ A dot outside `CST.`/`HDR.` is a decimal fraction (`1.5`) or a property
  // (`[Period].Days`), and a function list on it would only get in the way: the dot is
  // a trigger character, so it would open BY ITSELF in the middle of a number.
  if (head.endsWith('.')) {
    return null;
  }

  // ⚠ An empty `typed` is completed too: the function list must open on
  // Ctrl+Space in an empty place, not only after the first letter.
  return { kind: 'function', replaceFrom: before.length - typed.length, typed };
}

/** List for a position together with the context that defines the replacement bounds. */
interface Suggestions {
  readonly context: CompletionContext;
  readonly items: readonly CompletionItem[];
}

/**
 * All options for the cursor position: what the Monaco provider sees.
 *
 * @param text The whole expression text.
 * @param offset Cursor position.
 * @param symbols Language composition and structure at the moment of the request.
 * @returns `null` means there is nothing to complete (a string, a dot in a number).
 */
export function suggestionsAt(
  text: string,
  offset: number,
  symbols: EditorSymbols,
): Suggestions | null {
  const context = completionAt(text, offset, symbols.dialect);
  if (context === null) return null;

  if (context.kind === 'cell' && context.bracket !== undefined) {
    return { context, items: filtered(cellItems(context.bracket, symbols), context.typed) };
  }

  if (context.kind === 'source' && context.source !== undefined) {
    return { context, items: sourceItems(context.source, symbols.metadata) };
  }

  const items = completionsFor(context, symbols.metadata);

  if (items.length === 0 && context.typed === '' && symbols.metadata !== undefined) {
    const hint = emptyHint(context.kind, symbols);
    if (hint !== undefined) return { context, items: [hintItem(hint)] };
  }

  return { context, items };
}

function emptyHint(kind: ContextKind, symbols: EditorSymbols): HintKey | undefined {
  switch (kind) {
    case 'header':
      return symbols.hasTemplateVersion === true ? 'noHeaders' : 'pickTemplateVersionHeaders';
    case 'constant':
      return symbols.hasMethodologyVersion === true ? 'noConstants' : 'pickMethodologyVersion';
    case 'formula':
      return symbols.hasMethodologyVersion === true ? 'noFormulas' : 'pickMethodologyVersion';
    case 'argument':
      return symbols.hasMethodologyVersion === true ? 'noArguments' : 'pickMethodologyVersion';
    default:
      return undefined;
  }
}

/**
 * ✎ hse400-direct-ref P1 (AC-5): choice of the `DOCVALUE` argument: source template, table of its current version, row. The code
 * is inserted inside the literal; the quotes are already there.
 */
function sourceItems(source: SourceArgument, metadata: ExpressionMetadataDto | undefined): CompletionItem[] {
  const kind: CompletionKind = source.index === 0 ? 'sheet' : source.index === 1 ? 'table' : 'row';
  return sourceArgumentOptions(source, metadata?.sources).map((code, i) => ({
    insert: code,
    label: code,
    kind,
    detail: source.index === 0 ? undefined : source.index === 1 ? source.template : source.table,
    sort: `0${pad(i)}`,
  }));
}

function hintItem(hint: HintKey): CompletionItem {
  return { insert: '', label: hint, kind: 'hint', hint };
}

/**
 * Options inside `[…]` by segment role (`references.ts`).
 *
 * ⚠ The structure is not requested here: it is already in the page cache. This code
 * runs on every keypress, so there can be no network in it.
 */
function cellItems(bracket: BracketContext, symbols: EditorSymbols): CompletionItem[] {
  const period = bracket.segments.length === 0 ? [periodItem()] : [];

  // In the methodology dialect there are no cells by construction (`02b` §3.4), only `[Period]`.
  if (symbols.dialect === 'Methodology') return period;

  const structure = symbols.structure;

  if (structure === undefined) {
    // ⚠ A version is selected, the structure is still in flight: empty, not "select a version":
    // the latter would be untrue.
    if (symbols.hasTemplateVersion === true) return period;

    return bracket.segments.length === 0 ? [hintItem('pickTemplateVersion'), ...period] : [];
  }

  const slot = slotAfter(structure, bracket.segments, symbols.tableDefId);

  switch (slot.kind) {
    case 'first': {
      const tables = structure.tables.map((t, i) => tableItem(t, i));
      const sheets = structure.sheets.map(
        (s, i): CompletionItem => ({
          insert: s.code,
          label: s.code,
          kind: 'sheet',
          description: s.name,
          chain: true,
          close: true,
          sort: `4${pad(i)}`,
        }),
      );

      if (slot.table === undefined) return [...tables, ...sheets, ...period];

      return [...columnItems(slot.table), ...rowItems(slot.table), ...tables, ...sheets, ...period];
    }

    case 'table':
      return slot.sheet.tables.map((t, i) => tableItem(t, i));

    case 'row':
      return rowItems(slot.table);

    case 'column':
      return columnItems(slot.table);

    default:
      return [];
  }
}

function columnItems(table: TableSymbol): CompletionItem[] {
  return [
    ...table.columns.map((c, i) => columnItem(c, i)),

    // ⚠ Substitutions of the current column (`02b` §1, `column_selector`): the formula
    // of the "Total" row is written once for all months precisely through them.
    ...['{Month}', '{Period}'].map(
      (code, i): CompletionItem => ({
        insert: code,
        label: code,
        kind: 'keyword',
        close: true,
        sort: `1${pad(i)}`,
      }),
    ),
  ];
}

function columnItem(column: ColumnSymbol, i: number): CompletionItem {
  return {
    insert: column.code,
    label: column.code,
    kind: 'column',
    description: column.name,
    detail: column.unit === null ? column.dataType : `${column.dataType} · ${column.unit}`,
    close: true,
    sort: `0${pad(i)}`,
  };
}

function rowItems(table: TableSymbol): CompletionItem[] {
  const rows = table.rows.map(
    (r, i): CompletionItem => ({
      insert: r.key,
      label: r.key,
      kind: 'row',
      description: r.label ?? undefined,
      detail: table.code,
      chain: true,
      close: true,
      sort: `2${pad(i)}`,
    }),
  );

  // ⛔ Dynamic rows are addressed only by a predicate (`02b` §3.3 item 3): a specific
  // row key created by the user is forbidden in a formula.
  if (!table.dynamic && rows.length > 0) return rows;

  return [
    ...rows,
    { insert: 'WHERE ', label: 'WHERE', kind: 'keyword', detail: table.code, close: false, sort: '29' },
  ];
}

function tableItem(table: TableSymbol, i: number): CompletionItem {
  return {
    insert: table.code,
    label: table.code,
    kind: 'table',
    description: table.name,
    detail: table.sheetCode,
    chain: true,
    close: true,
    sort: `3${pad(i)}`,
  };
}

function periodItem(): CompletionItem {
  return { insert: 'Period', label: 'Period', kind: 'keyword', close: true, sort: '5' };
}

function filtered(items: readonly CompletionItem[], typed: string): CompletionItem[] {
  const prefix = typed.toUpperCase();

  // ⚠ The explanation is not filtered: it relates to the context, not to what was typed.
  return items.filter((i) => i.kind === 'hint' || i.insert.toUpperCase().startsWith(prefix));
}

function pad(i: number): string {
  return String(i).padStart(4, '0');
}

/**
 * Whether the cursor is inside a string literal.
 *
 * ⚠ Quotes are counted taking the doubled `''` into account, the only way to escape
 * a quote in our language (`02b` §1). A naive parity count would break on
 * `'don''t'` and treat the rest of the expression as text.
 */
function insideString(before: string): boolean {
  let inside = false;

  for (let i = 0; i < before.length; i++) {
    if (before[i] !== "'") continue;

    if (inside && before[i + 1] === "'") {
      i++;
      continue;
    }

    inside = !inside;
  }

  return inside;
}

/**
 * Substitution options for the context.
 *
 * @param context What we are completing.
 * @param metadata Language composition received from the server.
 * @returns Filtered and ordered list.
 */
export function completionsFor(
  context: CompletionContext,
  metadata: ExpressionMetadataDto | undefined,
): readonly CompletionItem[] {
  const kind = context.kind;
  if (metadata === undefined || kind === 'cell') return [];
  if (kind === 'source') {
    return context.source === undefined ? [] : sourceItems(context.source, metadata);
  }

  const all =
    kind === 'function'
      ? metadata.functions.map(functionItem)
      : symbolsOf(metadata, kind).map((s) => symbolItem(s, kind));

  const typed = context.typed.toUpperCase();

  return all
    .filter((item) => item.insert.toUpperCase().startsWith(typed))
    .sort((a, b) => a.label.localeCompare(b.label));
}

function symbolsOf(
  metadata: ExpressionMetadataDto,
  kind: ContextKind,
): readonly ExpressionSymbolDto[] {
  switch (kind) {
    case 'constant':
      return metadata.constants;
    case 'formula':
      return metadata.formulas;
    case 'argument':
      return metadata.arguments;
    case 'header':
      return metadata.headers;
    default:
      return [];
  }
}

function symbolItem(symbol: ExpressionSymbolDto, kind: CompletionKind & ContextKind): CompletionItem {
  return {
    insert: symbol.name,
    label: symbol.name,
    kind,
    detail: symbol.unit ?? undefined,
    documentation: symbol.note ?? undefined,
  };
}

/**
 * Function substitution text in Monaco snippet format: parentheses are always inserted.
 *
 * ⚠ The cursor goes between the parentheses, EXCEPT for a function without arguments (`maxArgs === 0`:
 * template `SHEETNAME()`, methodology `CURRENT_SUBSTANCE()`): there is nothing to
 * write inside, and the cursor goes AFTER `)` so that the next operator does not end up
 * in the argument list.
 */
export function functionSnippet(fn: Pick<ExpressionFunctionDto, 'name' | 'maxArgs'>): string {
  return fn.maxArgs === 0 ? `${fn.name}()$0` : `${fn.name}($0)`;
}

/**
 * Function option: inserts the parentheses and leaves the cursor between them.
 *
 * ⚠ Almost all functions take arguments; without arguments there are only context
 * symbols (`SHEETNAME()`, `CURRENT_SUBSTANCE()`), for which the cursor goes after the
 * parentheses (`functionSnippet`).
 */
function functionItem(fn: ExpressionFunctionDto): CompletionItem {
  return {
    insert: fn.name,
    label: fn.name,
    kind: 'function',
    detail: signatureOf(fn),
    documentation: fn.resultType ?? undefined,
    tier: fn.tier,
    fn,
  };
}

/**
 * Human-readable signature form: `SUM(range | number, …)`.
 *
 * ⛔ Shows exactly what publication will check: how many arguments and whether a
 * range is accepted. A hint that is silent about the range would teach
 * passing cells one by one, which is exactly the form the whole
 * Excel migration is moving away from.
 */
export function signatureOf(fn: ExpressionFunctionDto): string {
  const parts: string[] = [];

  for (let i = 0; i < fn.minArgs; i++) {
    parts.push(fn.acceptsRange && i === 0 ? 'range | number' : `arg${i + 1}`);
  }

  if (fn.maxArgs === null || fn.maxArgs === undefined) {
    parts.push('…');
  } else if (fn.maxArgs > fn.minArgs) {
    parts.push(`arg${fn.minArgs + 1}?`);
  }

  return `${fn.name}(${parts.join(', ')})`;
}
