import type { ExpressionDialect } from '@/api/types';

/**
 * The expression language dialect is a **parameter**, not a hard-coded constant (`D-113`).
 *
 * ⛔ The reason is exactly as written in `ФВ-9.15a`: the editor serves three
 * areas at once - methodologies, validation rules and template formulas - and
 * a C# mode will be added to them someday (`K-1`). A hard-coded dialect would mean that
 * a fourth area would start with rewriting the editor.
 *
 * ⚠ The C# mode is **absent here, not hidden by a stub**: `ФВ-9.15a` requires
 * exactly this. A disabled item in the list promises what does not exist, and everyone who
 * sees it will ask when it will be enabled. The list of dialects itself comes from the
 * SERVER (`@/api/types`): when the C# mode is adopted, the type will extend by itself.
 */
export type { ExpressionDialect };

/**
 * The Monaco language identifier for a dialect.
 *
 * ⚠ Two identifiers, not one with a switch: Monaco keeps the tokenizer
 * by language identifier, and one shared one would mean that a template formula
 * and a methodology formula opened side by side are highlighted IDENTICALLY - by the rules
 * of whichever registered last.
 */
export function languageIdOf(dialect: ExpressionDialect): string {
  return dialect === 'Template' ? 'ecr-template' : 'ecr-methodology';
}

/**
 * Whether methodology references are allowed in the dialect - `@arg`, `CST.`, `!formula`.
 *
 * `02b` §3.4: a methodology works with prepared arguments and does not reach into
 * the document itself.
 */
export function allowsMethodologyRefs(dialect: ExpressionDialect): boolean {
  return dialect === 'Methodology';
}

/**
 * Whether references to document cells are allowed in the dialect -
 * `[Sheet].[Table].[Row].[Column]`.
 *
 * ⛔ They are forbidden in a methodology (`02b` §3.4) - and this is not a restriction but a boundary that
 * makes a methodology portable between templates.
 */
export function allowsCellRefs(dialect: ExpressionDialect): boolean {
  return dialect === 'Template';
}
