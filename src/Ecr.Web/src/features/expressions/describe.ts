import type { ExpressionFunctionDto } from '@/api/types';
import { hasText, t } from '@/shared/i18n';
import { signatureOf, type CompletionItem, type HintKey } from './completion';
import type { HoverSymbol } from './hover';

/**
 * Human-readable help text: the explanation label, the function description, the hover card.
 *
 * ⛔ One module for both the completion list and hover. Two places that
 * each compose a column description in their own way would diverge with the very first edit — and
 * the same column would have a unit in the list but not on hover.
 *
 * ⚠ There is no Monaco here: the module is tested in jsdom without the editor.
 */

/** Help: a heading and the rows under it. */
export interface Doc {
  readonly title: string;
  readonly lines: readonly string[];
}

/** Explanation text instead of an empty list. */
export function hintText(hint: HintKey): string {
  switch (hint) {
    case 'pickTemplateVersion':
      return t('expressions.hint.pickTemplateVersion');
    case 'pickTemplateVersionHeaders':
      return t('expressions.hint.pickTemplateVersionHeaders');
    case 'noHeaders':
      return t('expressions.hint.noHeaders');
    case 'pickMethodologyVersion':
      return t('expressions.hint.pickMethodologyVersion');
    case 'noConstants':
      return t('expressions.hint.noConstants');
    case 'noFormulas':
      return t('expressions.hint.noFormulas');
    case 'noArguments':
      return t('expressions.hint.noArguments');
  }
}

/**
 * Short description of a function from the string catalogue.
 *
 * ⚠ The key is by the lower-case name: the template's `ROUND` and the methodology's `Round`
 * are described by the same row. For a function not yet in the catalogue no description is
 * invented — the signature remains: the server may add a function earlier than
 * its text appears, and `⟦…⟧` in a hint would be worse than silence.
 */
export function functionDescription(fn: Pick<ExpressionFunctionDto, 'name'>): string | undefined {
  const key = `expressions.fn.${fn.name.toLowerCase()}`;
  return hasText(key) ? t(key) : undefined;
}

/** Function help: signature, description, result type, tier. */
export function functionDoc(fn: ExpressionFunctionDto): Doc {
  const lines: string[] = [];

  const description = functionDescription(fn);
  if (description !== undefined) lines.push(description);

  if (fn.resultType !== null) lines.push(t('expressions.resultType', { type: fn.resultType }));
  if (fn.tier === 'Extension') lines.push(t('expressions.function.extension'));

  return { title: signatureOf(fn), lines };
}

/** Help for the symbol under the cursor. */
export function hoverDoc(symbol: HoverSymbol): Doc {
  switch (symbol.kind) {
    case 'function':
      return functionDoc(symbol.fn);

    case 'constant':
    case 'formula':
    case 'argument':
    case 'header': {
      const { name, unit, note } = symbol.symbol;
      const lines = [symbolKindText(symbol.kind)];
      if (unit !== null) lines.push(t('expressions.doc.unit', { unit }));
      if (note !== null) lines.push(note);
      return { title: `${prefixOf(symbol.kind)}${name}`, lines };
    }

    case 'column': {
      const { column, table } = symbol;
      const lines = [t('expressions.doc.column', { table: table.code })];
      if (column.name !== '' && column.name !== column.code) lines.push(column.name);
      lines.push(t('expressions.doc.type', { type: column.dataType }));
      if (column.unit !== null) lines.push(t('expressions.doc.unit', { unit: column.unit }));
      return { title: `[${column.code}]`, lines };
    }

    case 'row': {
      const { row, table } = symbol;
      const lines = [t('expressions.doc.row', { table: table.code })];
      if (row.label !== null && row.label !== '') lines.push(row.label);
      return { title: `[${row.key}]`, lines };
    }

    case 'table': {
      const { table } = symbol;
      const lines = [t('expressions.doc.table', { sheet: table.sheetCode })];
      if (table.name !== '' && table.name !== table.code) lines.push(table.name);
      return { title: `[${table.code}]`, lines };
    }

    case 'sheet': {
      const { sheet } = symbol;
      const lines = [t('expressions.doc.sheet')];
      if (sheet.name !== '' && sheet.name !== sheet.code) lines.push(sheet.name);
      return { title: `[${sheet.code}]`, lines };
    }
  }
}

/**
 * Description of a list option — under it, when it has been hovered for a while.
 *
 * @returns `undefined` — nothing to add (the label already said everything).
 */
export function itemDoc(item: CompletionItem): string | undefined {
  if (item.fn !== undefined) {
    const doc = functionDoc(item.fn);
    return [doc.title, ...doc.lines].join('\n');
  }

  return item.documentation;
}

function symbolKindText(kind: 'constant' | 'formula' | 'argument' | 'header'): string {
  switch (kind) {
    case 'constant':
      return t('expressions.doc.constant');
    case 'formula':
      return t('expressions.doc.formula');
    case 'argument':
      return t('expressions.doc.argument');
    case 'header':
      return t('expressions.doc.header');
  }
}

function prefixOf(kind: 'constant' | 'formula' | 'argument' | 'header'): string {
  switch (kind) {
    case 'constant':
      return 'CST.';
    case 'formula':
      return '!';
    case 'argument':
      return '@';
    case 'header':
      return 'HDR.';
  }
}

/**
 * Help as Markdown for Monaco — with escaping.
 *
 * ⛔ Column names and notes come from the database, where the administrator edits them.
 * Without escaping, `*`, `[`, `<` in a name would become markup — a link or
 * bold type — i.e. the editor hint would render foreign content.
 */
export function docMarkdown(doc: Doc): string {
  return [`**${escapeMarkdown(doc.title)}**`, ...doc.lines.map(escapeMarkdown)].join('\n\n');
}

export function escapeMarkdown(text: string): string {
  return text.replace(/[\\`*_{}[\]()#+\-.!|<>~]/g, '\\$&');
}
