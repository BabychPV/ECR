/**
 * ✎ hse400-direct-ref P1 (AC-5, human 30.11: "via a select in the editor"): choosing the arguments of `DOCVALUE('HSE400', table, row)`
 * in the existing autocompletions — of template formulas (`completion.ts`) and methodology scripts (`scriptCompletion.ts`).
 *
 * ⛔ A pure function without Monaco (like `completion.ts`): tested without the editor. The list comes from the server
 * (`ExpressionMetadataDto.sources`: templates with one document per project → tables of the current version → rows), so the editor
 * offers exactly what the check will accept (`expr.sourceTemplateUnknown` / `sourceTableUnknown` / `sourceRowUnknown`).
 */

/** Source template with the tables of the current version. */
export interface SourceTemplateOption {
  readonly code: string;
  readonly tables: readonly { readonly code: string; readonly rows: readonly string[] }[];
}

/** The `DOCVALUE` argument inside whose string literal the cursor sits. */
export interface SourceArgument {
  /** 0 — template, 1 — table, 2 — row. */
  readonly index: 0 | 1 | 2;
  /** The part of the code already typed. */
  readonly typed: string;
  /** Template (the first literal), when the cursor is past it. */
  readonly template?: string | undefined;
  /** Table (the second literal), when the cursor is in the third argument. */
  readonly table?: string | undefined;
}

/** Function name — the same as the server's `SourceDocumentForms.Name`. */
export const SourceValueFunction = 'DOCVALUE';

/**
 * The `DOCVALUE(…)` argument under the cursor; `null` — the cursor is not in the argument's string literal or the previous argument is not
 * a literal (the editor does not know a computed table — it offers no rows).
 *
 * @param before Text to the left of the cursor.
 */
export function sourceArgumentAt(before: string): SourceArgument | null {
  const call = /DOCVALUE\s*\(/gi;
  let start = -1;
  for (let m = call.exec(before); m !== null; m = call.exec(before)) start = m.index + m[0].length;
  if (start < 0) return null;

  const rest = before.slice(start);
  const literals: string[] = [];
  let i = 0;

  for (;;) {
    while (i < rest.length && /\s/.test(rest[i] ?? '')) i++;
    const quote = rest[i];
    if (quote !== "'" && quote !== '"') return null;

    const close = rest.indexOf(quote, i + 1);
    if (close < 0) {
      const index = literals.length;
      if (index > 2) return null;
      return {
        index: index as 0 | 1 | 2,
        typed: rest.slice(i + 1),
        template: literals[0],
        table: literals[1],
      };
    }

    literals.push(rest.slice(i + 1, close));
    i = close + 1;
    while (i < rest.length && /\s/.test(rest[i] ?? '')) i++;
    if (rest[i] !== ',') return null;
    i++;
  }
}

/** Codes for the argument: templates, tables of the chosen template or rows of the chosen table, starting with what was typed. */
export function sourceArgumentOptions(
  argument: SourceArgument,
  sources: readonly SourceTemplateOption[] | undefined,
): readonly string[] {
  const all = sources ?? [];
  const same = (a: string | undefined, b: string): boolean => a !== undefined && a.toUpperCase() === b.toUpperCase();

  let codes: readonly string[];
  if (argument.index === 0) {
    codes = all.map((t) => t.code);
  } else {
    const template = all.find((t) => same(argument.template, t.code));
    if (template === undefined) return [];
    if (argument.index === 1) {
      codes = template.tables.map((t) => t.code);
    } else {
      codes = template.tables.find((t) => same(argument.table, t.code))?.rows ?? [];
    }
  }

  const prefix = argument.typed.toUpperCase();
  return codes.filter((code) => code.toUpperCase().startsWith(prefix));
}
