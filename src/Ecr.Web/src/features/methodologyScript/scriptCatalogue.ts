import { language, t } from '@/shared/i18n';
import type { ScriptCompletionItem } from './scriptCompletion';

/**
 * F400: what the system has, as entries of the editor's list and as cards (mock-up A).
 *
 * ⛔ The shapes here belong to the editor, not to the server: the answer of the catalogue is turned into them in one place,
 * `useScriptCatalogue.ts`. The editor inserts only `use`, the text the server says compiles today; it never makes one up.
 */

export type ScriptCatalogueKind = 'table' | 'registry' | 'permit' | 'permitTable' | 'gas' | 'pi' | 'result';

export type ScriptCatalogueGrain =
  | 'tableRow' | 'entry' | 'permit' | 'permitTableRow' | 'gasFlow' | 'gasVariant' | 'gasComponent'
  | 'piEvent' | 'piDay' | 'piMonth' | 'result' | 'substanceResult';

export type ScriptCatalogueTime = 'month' | 'inForce' | 'none';

/** Names by language; the search looks through all of them. */
export type ScriptCatalogueNames = Readonly<Record<string, string>>;

export interface ScriptCatalogueField {
  readonly code: string;
  readonly names: ScriptCatalogueNames;
  readonly dataType: string;
  readonly unit: string | null;
  readonly isKey: boolean;
}

export type ScriptCatalogueReason = 'noReader' | 'codeNotSingle' | 'noInput' | 'eventEnd' | 'newestOfAnyKey';

export interface ScriptCatalogueEntry {
  /** Address in the catalogue, for asking about its fields. */
  readonly address: string;
  readonly kind: ScriptCatalogueKind;
  readonly code: string;
  readonly names: ScriptCatalogueNames;
  /** Name of what it belongs to (template, type of permit). */
  readonly owner: ScriptCatalogueNames | null;
  /** `null` - a value this client does not know: the card is silent about it. */
  readonly grain: ScriptCatalogueGrain | null;
  readonly time: ScriptCatalogueTime | null;
  /** Code for the functions of registries; also of a permit, which has no reader of its own. */
  readonly registryCode: string | null;
  /** Text that compiles today; `null` - a script cannot use the thing yet. */
  readonly use: string | null;
  /** Why it cannot be used; `null` - it can, or the reason is not known here. */
  /** Why a script cannot use it, or what to mind when it does. */
  readonly whyNot: ScriptCatalogueReason | null;
  /** Empty - the fields are not read. */
  readonly fields: readonly ScriptCatalogueField[];
}

/** Monaco compares the typed text with the first 128 characters only. */
export const MaxFilterText = 128;

/** Fields named on a card; the rest is a number. */
const MaxCardFields = 12;

/** Things whose change recalculates the documents that read them. PI and results of methodologies are not promised. */
const Watched: ReadonlySet<ScriptCatalogueKind> = new Set(['table', 'registry', 'permit', 'permitTable', 'gas']);

export function catalogueName(names: ScriptCatalogueNames, code: string): string {
  return names[language()] ?? names['en'] ?? code;
}

/** Code and the names in every language, cut fairly when they are too long together. */
export function catalogueFilterText(code: string, names: ScriptCatalogueNames, maxLength = MaxFilterText): string {
  const parts = [...new Set([code, catalogueName(names, code), ...Object.values(names)])];
  const whole = parts.join(' ');
  if (whole.length <= maxLength) return whole;

  const share = Math.max(1, Math.floor((maxLength - code.length - 1) / (parts.length - 1)) - 1);
  return [code, ...parts.slice(1).map((part) => part.slice(0, share))].join(' ').slice(0, maxLength);
}

/** The card of a thing: one line for each thing worth knowing. Plain text: it is read out together with the entry. */
export function catalogueCard(entry: ScriptCatalogueEntry): string {
  const lines = [fullName(entry)];

  // A permit is kept in a registry, and a registry has functions: the way round is worth more than the refusal.
  if (entry.use === null && entry.registryCode !== null) lines.push(t('methodologyScript.card.asRegistry', { code: entry.registryCode }));
  else if (entry.whyNot !== null) lines.push(t(`methodologyScript.card.reason.${entry.whyNot}`));
  else if (entry.use === null) lines.push(t('methodologyScript.card.notYet'));
  if (entry.grain !== null) lines.push(t('methodologyScript.card.oneRow', { grain: t(`methodologyScript.card.grain.${entry.grain}`) }));
  if (entry.time !== null) lines.push(t(`methodologyScript.card.time.${entry.time}`));

  const keys = entry.fields.filter((field) => field.isKey);
  if (keys.length > 0) lines.push(t('methodologyScript.card.key', { fields: keys.map(fieldText).join(', ') }));
  if (entry.fields.length > 0) {
    const fields = entry.fields.slice(0, MaxCardFields).map(fieldText).join(', ');
    const more = entry.fields.length - MaxCardFields;
    lines.push(more > 0 ? t('methodologyScript.card.fieldsMore', { fields, more }) : t('methodologyScript.card.fields', { fields }));
  }
  if (entry.use !== null && Watched.has(entry.kind)) lines.push(t('methodologyScript.card.watched'));
  return lines.join('\n');
}

/** Two templates may have a table with one code and one name: the owner tells them apart. */
function fullName(entry: ScriptCatalogueEntry): string {
  const name = catalogueName(entry.names, entry.code);
  return entry.owner === null ? name : `${name} · ${catalogueName(entry.owner, '')}`;
}

function fieldText(field: ScriptCatalogueField): string {
  return field.unit === null ? field.code : `${field.code} (${field.unit})`;
}

/** Things for the names of registries: `REGSUM("...")` takes the code of the registry, also of one behind a permit. */
export function registryItems(catalogue: readonly ScriptCatalogueEntry[]): ScriptCompletionItem[] {
  return catalogue.flatMap((entry) =>
    entry.registryCode === null
      ? []
      : [{
          label: entry.registryCode,
          name: fullName(entry),
          kind: 'module' as const,
          insertText: entry.registryCode,
          isSnippet: false,
          documentation: catalogueCard(entry),
          filterText: catalogueFilterText(entry.registryCode, entry.names),
          sortText: `0_${entry.registryCode}`,
          address: entry.address,
        }],
  );
}

/** Tables of one template, for `rows from TEMPLATE.`: only what stands after the point is inserted. */
export function templateTableItems(catalogue: readonly ScriptCatalogueEntry[], template: string): ScriptCompletionItem[] {
  return catalogueItems(catalogue.filter((entry) => entry.kind === 'table' && entry.address.startsWith(`template/${template}/`))).map((item) =>
    item.unusable === true ? item : { ...item, insertText: item.label },
  );
}

/** Things for the list. What cannot be used stays in it, last, with the reason, and inserts nothing. */
export function catalogueItems(catalogue: readonly ScriptCatalogueEntry[]): ScriptCompletionItem[] {
  return catalogue.map((entry) => {
    const usable = entry.use !== null;
    const filter = catalogueFilterText(entry.code, entry.names, MaxFilterText - 1);
    return {
      label: entry.code,
      name: fullName(entry),
      kind: 'module',
      address: entry.address,
      insertText: entry.use ?? '',
      isSnippet: false,
      documentation: catalogueCard(entry),
      // ⚠ Monaco sorts by how well the typed text fits before `sortText`: a leading space makes every fit of an unusable thing weaker.
      filterText: usable ? filter : ` ${filter}`,
      sortText: `${usable ? '5' : '9'}_${entry.code}`,
      ...(usable ? {} : { unusable: true }),
    };
  });
}

/** Fields of a registry for `ROW.` inside REGSUM and the like, columns of a PI calculation in STREAMVALUE. */
export function catalogueFieldItems(entry: ScriptCatalogueEntry): ScriptCompletionItem[] {
  return entry.fields.map((field, index) => ({
    label: field.code,
    name: catalogueName(field.names, field.code),
    kind: 'field',
    insertText: field.code,
    isSnippet: false,
    documentation: [
      catalogueName(field.names, field.code),
      t('expressions.doc.type', { type: field.dataType }),
      ...(field.unit === null ? [] : [t('expressions.doc.unit', { unit: field.unit })]),
      ...(field.isKey ? [t('methodologyScript.card.isKey')] : []),
    ].join('\n'),
    filterText: catalogueFilterText(field.code, field.names),
    sortText: `0_${String(index).padStart(4, '0')}`,
  }));
}

/** Codes of registries named in the text, each once, in order. */
export function namedRegistries(text: string): readonly string[] {
  return [...new Set([...text.matchAll(NamedRegistry)].map((call) => call[1] ?? call[2] ?? ''))];
}

const NamedRegistry = /\b(?:REGFIND|REGONE|REGSUM|REGAVG|REGMIN|REGMAX|REGCOUNT)\s*\(\s*(?:"([^"\n]+)"|'([^'\n]+)')/g;

/** The catalogue with the fields of one more thing. */
export function withDescribed(catalogue: readonly ScriptCatalogueEntry[], described: readonly ScriptCatalogueEntry[]): readonly ScriptCatalogueEntry[] {
  if (described.length === 0) return catalogue;
  const byAddress = new Map(described.map((entry) => [entry.address, entry]));
  return catalogue.map((entry) => byAddress.get(entry.address) ?? entry);
}

/** Where a registry is named in a call. */
export interface RegistryArgument {
  /** The cursor is in the literal with the code. */
  readonly inCode: boolean;
  readonly code: string;
}

const RegistryCall = /\b(?:REGFIND|REGONE|REGSUM|REGAVG|REGMIN|REGMAX|REGCOUNT|entry)\s*\(\s*(["'])/g;

/** The innermost registry call around the cursor; `null` - there is none. */
export function registryArgumentAt(before: string): RegistryArgument | null {
  let found: RegistryArgument | null = null;
  for (const call of before.matchAll(RegistryCall)) {
    const start = call.index + call[0].length;
    const close = before.indexOf(call[1] ?? '"', start);
    if (close < 0) return before.slice(start).includes('\n') ? found : { inCode: true, code: before.slice(start) };
    if (isOpen(before.slice(close + 1))) found = { inCode: false, code: before.slice(start, close) };
  }
  return found;
}

/** Codes of PI calculations named in the text, each once, in order. */
export function namedStreams(text: string): readonly string[] {
  return [...new Set([...text.matchAll(/\bSTREAMVALUE\s*\(\s*(?:"([^"\n]+)"|'([^'\n]+)')/g)].map((call) => call[1] ?? call[2] ?? ''))];
}

/** Where the cursor is in `STREAMVALUE("code", "column", time, "key", value, ...)`. */
export interface StreamArgument {
  readonly code: string;
  readonly expects: 'code' | 'column';
}

/** The literal of a STREAMVALUE call the cursor stands in; `null` - it stands in none, or this argument is a value. */
export function streamArgumentAt(before: string): StreamArgument | null {
  const call = [...before.matchAll(/\bSTREAMVALUE\s*\(/g)].at(-1);
  if (call === undefined) return null;

  const text = before.slice(call.index + call[0].length);
  let argument = 0;
  let depth = 1;
  let code = '';
  for (const { 0: token, index } of text.matchAll(/"[^"\n]*"?|'[^'\n]*'?|[(),;\n]/g)) {
    if (token === '(') depth += 1;
    else if (token === ')') depth -= 1;
    else if (token === ',' && depth === 1) argument += 1;
    else if (token.length > 0 && (token[0] === '"' || token[0] === "'")) {
      const open = token.length === 1 || token.at(-1) !== token[0];
      if (open) {
        if (depth !== 1 || index + token.length < text.length) return null;
        if (argument === 0) return { code: token.slice(1), expects: 'code' };
        return argument === 1 || (argument >= 3 && argument % 2 === 1) ? { code, expects: 'column' } : null;
      }
      if (argument === 0 && depth === 1) code = token.slice(1, -1);
    }
    if (depth === 0 || token === ';') return null;
  }
  return null;
}

/** PI calculations for the first literal of STREAMVALUE. Events too: there the person writes the moment, and the card says what to mind. */
export function streamItems(catalogue: readonly ScriptCatalogueEntry[]): ScriptCompletionItem[] {
  return catalogueItems(
    catalogue.filter((entry) => entry.kind === 'pi' && (entry.use !== null || entry.whyNot === 'eventEnd')).map((entry) => ({ ...entry, use: entry.code })),
  );
}

/** Whether the bracket opened before the text is still open at its end; brackets inside strings do not count. */
function isOpen(text: string): boolean {
  let depth = 1;
  for (const [token] of text.matchAll(/"[^"\n]*"?|'[^'\n]*'?|[();]/g)) {
    if (token === '(') depth += 1;
    else if (token === ')') depth -= 1;
    else if (token === ';') return false;
    if (depth === 0) return false;
  }
  return true;
}

/** Ready lines with real names: they are entries of the same list. Only calls that compile today. */
export function exampleItems(
  catalogue: readonly ScriptCatalogueEntry[],
  documentValue: { readonly template: string; readonly table: string; readonly row: string } | null,
): ScriptCompletionItem[] {
  const items: ScriptCompletionItem[] = [];
  const add = (label: string, insertText: string): void => {
    items.push({ label, kind: 'snippet', insertText, isSnippet: true, detail: insertText.replace(/\$\{\d+:([^}]*)\}/g, '$1'), sortText: `1_${label}` });
  };

  for (const registry of catalogue) {
    const field = registry.kind === 'registry' && registry.registryCode !== null ? registry.fields.find((f) => f.dataType === 'Number') : undefined;
    if (field === undefined) continue;
    add(
      t('methodologyScript.example.registrySum', { registry: catalogueName(registry.names, registry.code) }),
      `var \${1:total} = REGSUM("${registry.registryCode ?? registry.code}", ROW.${field.code} > 0, ROW.${field.code});`,
    );
    break;
  }
  if (documentValue !== null) {
    add(
      t('methodologyScript.example.documentValue', { template: documentValue.template }),
      `var \${1:value} = DOCVALUE("${documentValue.template}", "${documentValue.table}", "${documentValue.row}");`,
    );
  }
  return items;
}
