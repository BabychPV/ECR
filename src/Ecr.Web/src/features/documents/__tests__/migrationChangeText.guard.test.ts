import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { migrationChangeText } from '@/features/documents/migrationChangeText';
import { language, loadCatalog, setLanguage } from '@/shared/i18n';
import { readSeedSql } from '@/test/seedSql';

/**
 * J01: every property the server can send in the preview of a move has a name in the language of the reader, and so has every word of the code it
 * sends as a value. The properties are read from the server's own source, so a new one without a text is red here.
 *
 * Mutations: take one `case` out of `fieldLabel` or `valueText`, or send a new property from `VersionMigrationPlanner` - red with its name.
 */
const sourceDir = path.resolve(process.cwd(), '..', 'Ecr.Application', 'Documents', 'VersionMigration');

interface Sent { readonly file: string; readonly field: string; readonly values: readonly string[] }

/** The arguments of the call whose opening bracket is at `open`, split at the commas of its own level. */
function argumentsAt(source: string, open: number): string[] {
  const parts: string[] = [];
  let depth = 0;
  let inText = false;
  let from = open + 1;
  for (let i = open; i < source.length; i++) {
    const ch = source.charAt(i);
    if (ch === '"' && source.charAt(i - 1) !== '\\') inText = !inText;
    if (inText) continue;
    if ('([{'.includes(ch)) depth++;
    if (')]}'.includes(ch)) depth--;
    if (depth === 0 || (depth === 1 && ch === ',')) {
      parts.push(source.slice(from, i).trim());
      from = i + 1;
    }
    if (depth === 0) return parts;
  }
  throw new Error('a call without an end');
}

/** The words in quotes and the names in `nameof(...)` of an argument; a constant of the file is replaced by its text. */
function wordsOf(argument: string, source: string): string[] {
  const constant = /^\w+$/.test(argument) ? new RegExp(`const string ${argument} = "([^"]*)"`).exec(source) : null;
  if (constant !== null) return [constant[1] ?? ''];
  return [...argument.matchAll(/"([^"]*)"|nameof\((?:\w+\.)*(\w+)\)/g)].map((m) => m[1] ?? m[2] ?? '');
}

/**
 * Every item the files make: `new(path, kind, ChangeClass.X, values, field, old, new)`, the three helpers of the planner, and a cell that loses its
 * source, `new LostPiCell(kind, path, address, cells, field, old, new)`, which becomes an item later.
 */
function sentFields(): Sent[] {
  const found: Sent[] = [];
  for (const file of readdirSync(sourceDir).filter((name) => name.endsWith('.cs'))) {
    const source = readFileSync(path.join(sourceDir, file), 'utf8').replace(/^\s*\/\/.*$/gm, '');
    for (const call of source.matchAll(/(\bvoid )?\b(new|new VersionMigrationItem|new LostPiCell|PresentationDiff|Guarded|Report)\(/g)) {
      // The declaration of a helper isn't a call of it.
      if (call[1] !== undefined) continue;
      const args = argumentsAt(source, call.index + call[0].length - 1);
      const isLostCell = call[2] === 'new LostPiCell';
      const isItem = !isLostCell && call[2]?.startsWith('new') === true;
      if (isItem && args[2]?.includes('ChangeClass.') !== true) continue;
      const at = isItem || isLostCell ? 4 : call[2] === 'PresentationDiff' ? 2 : call[2] === 'Guarded' ? 3 : 0;
      const argument = args[at]?.replace(/^Field: /, '');
      // An item without a property, and the inside of a helper, which passes on what its caller gave (`l`: a cell that loses its source).
      if (argument === undefined || argument === 'field' || argument === 'l.Field' || /^(Old|New)(Value|Address): /.test(argument)) continue;
      // Two columns of one month: the place of the property holds the name a person gave and the number of the month.
      if (args[1] === 'MonthLinkConflictKind') continue;
      const fields = wordsOf(argument, source);
      if (fields.length === 0) throw new Error(`${file}: the property "${argument}" can't be read from the source`);
      const values = args.slice(at + 1).filter((a) => /^"[^"]*"$/.test(a)).map((a) => a.slice(1, -1));
      found.push(...fields.map((field) => ({ file, field, values })));
    }
    // A property put in place of another one for the report.
    for (const change of source.matchAll(/\bwith \{ Field = (\w+)/g)) {
      found.push(...wordsOf(change[1] ?? '', source).map((field) => ({ file, field, values: [] })));
    }
  }
  return found;
}

const sent = sentFields();
const fields = [...new Set(sent.map((s) => s.field))].sort();
const words = [...new Set(sent.flatMap((s) => s.values.map((value) => `${s.field}:${value}`)))].sort();
const cyrillic = /[\u0400-\u04FF]/;

function catalogOf(lang: string): Record<string, string> {
  const row = new RegExp(`\\(N'([a-zA-Z.0-9]+)',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'`, 'g');
  return Object.fromEntries([...readSeedSql().matchAll(row)].map((m) => [m[1] ?? '', (m[2] ?? '').replaceAll("''", "'")]));
}

async function load(lang: string, strings: Record<string, string>): Promise<void> {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(
    JSON.stringify({ version: `guard-${lang}-${String(Object.keys(strings).length)}`, strings }),
    { status: 200, headers: { 'Content-Type': 'application/json' } },
  )));
  await loadCatalog(lang, 'private');
}

describe.each(['ru', 'kz'])('every property the preview of a move can send (%s)', (lang) => {
  const before = language();
  beforeEach(async () => {
    await load(lang, catalogOf(lang));
    setLanguage(lang);
  });
  afterEach(async () => {
    await load(lang, {});
    setLanguage(before);
    vi.unstubAllGlobals();
  });

  it('has a name', () => {
    const untranslated = fields.filter((field) => !cyrillic.test(migrationChangeText(field, null, null)));
    expect(untranslated).toEqual([]);
  });

  it('has a text for each word of the code', () => {
    const untranslated = words.filter((word) => {
      const [field = '', value = ''] = word.split(':');
      return !cyrillic.test(migrationChangeText(field, value, null).split(': ')[1] ?? '');
    });
    expect(untranslated).toEqual([]);
  });
});

describe('the properties read from the source', () => {
  it('are those of the planner: one of each way it makes an item', () => {
    expect(fields).toEqual(expect.arrayContaining([
      'Bindings', 'CellFormula', 'CellFormulas', 'Code', 'DataType', 'DefaultValue', 'HeaderL10n', 'IsReadOnly', 'LayoutKind',
      'LookupRegistryDefId', 'MonthLink', 'MonthPlacement', 'Name', 'Precision', 'RowDefaults', 'RowMode', 'Scale', 'UnitId',
    ]));
    expect(words).toEqual(expect.arrayContaining(['CellFormula:input', 'IsReadOnly:readOnly', 'IsRequired:required']));
  });
});
