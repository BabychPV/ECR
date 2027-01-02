// The measure Monaco itself sorts the list by; types - `test/monacoFilters.d.ts`.
import { fuzzyScore, FuzzyScoreOptions } from 'monaco-editor/base/common/filters.js';
import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import {
  catalogueCard,
  catalogueFilterText,
  registryArgumentAt,
  streamArgumentAt,
  type ScriptCatalogueEntry,
  type ScriptCatalogueField,
} from '../scriptCatalogue';
import { scriptCompletions, type ScriptCompletionContext, type ScriptCompletionItem } from '../scriptCompletion';
import { fullCard, nearestNames, scriptHoverAt, withFieldsAt } from '../scriptHover';
import { catalogueEntry } from '../useScriptCatalogue';
import type { CatalogueItemDto } from '../types';

/* F400: invented data only; the texts are those of the seed. */

beforeAll(async () => {
  vi.stubGlobal('fetch', () =>
    Promise.resolve(new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Catalog }), { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );
  await loadCatalog('en', 'private');
});
afterAll(() => {
  vi.unstubAllGlobals();
});

const field = (code: string, over: Partial<ScriptCatalogueField> = {}): ScriptCatalogueField => ({
  code, names: { en: `Name of ${code}` }, dataType: 'Number', unit: null, isKey: false, ...over,
});

const Wells: ScriptCatalogueEntry = {
  address: 'registry/DEMO_WELLS', owner: null, registryCode: 'DEMO_WELLS', kind: 'registry', code: 'DEMO_WELLS', names: { en: 'Demo wells', ru: 'Скважины' }, grain: 'entry', time: 'inForce',
  use: 'REGCOUNT("DEMO_WELLS", true)', whyNot: null,
  fields: [field('Code', { dataType: 'Text', isKey: true }), field('Depth', { unit: 'm' })],
};
const Flow: ScriptCatalogueEntry = {
  address: 'pi/DEMO_FLOW', owner: null, registryCode: null, kind: 'pi', code: 'DEMO_FLOW', names: { en: 'Demo flow' }, grain: 'piDay', time: 'month', use: null, whyNot: 'noInput', fields: [],
};
const Permit: ScriptCatalogueEntry = {
  ...Wells, address: 'permit/DEMO', kind: 'permit', code: 'DEMO', names: { en: 'Demo permit' }, registryCode: 'DEMO_PERMITS', use: null, whyNot: 'noReader', fields: [],
};
const Table: ScriptCatalogueEntry = {
  ...Wells, address: 'template/DEMO_TPL/S1/DEMO_TABLE', owner: { en: 'Demo template' }, registryCode: null, kind: 'table', code: 'DEMO_TABLE',
  names: { en: 'Demo table' }, grain: 'tableRow', use: 'rows from DEMO_TPL.DEMO_TABLE;', fields: [],
};
const base: Omit<ScriptCompletionContext, 'text' | 'offset'> = {
  outline: null,
  tables: [{ tableCode: 'DEMO_T', columns: [{ code: 'Fuel_Mass', header: 'Fuel', dataType: 'Number', isMonthColumn: false, unitCode: 't' }] }],
  functions: [{ name: 'REGSUM', signature: 'REGSUM(registry, condition, value)' }],
  catalogue: [Wells, Flow],
};

function at(text: string, over: Partial<ScriptCompletionContext> = {}): ScriptCompletionItem[] {
  const offset = text.indexOf('|');
  return scriptCompletions({ ...base, ...over, text: text.replace('|', ''), offset });
}
const labels = (items: readonly ScriptCompletionItem[]): string[] => items.map((item) => item.label);

describe('what the system has, in the list', () => {
  it('a usable thing inserts exactly the text it was given; the name stands beside the code', () => {
    expect(at('|').find((item) => item.label === 'DEMO_WELLS')).toMatchObject({ insertText: Wells.use, isSnippet: false, name: 'Demo wells' });
  });

  it('a thing that cannot be used yet inserts nothing and says why', () => {
    const flow = at('|').find((item) => item.label === 'DEMO_FLOW');
    expect(flow).toMatchObject({ insertText: '', unusable: true });
    expect(flow?.documentation).toContain('cannot use this yet: the calculation has no column');
  });

  it('a permit is not refused but sent to the functions of registries, and its code stands in their literal', () => {
    const catalogue = [Permit];
    const card = at('|', { catalogue }).find((item) => item.label === 'DEMO');
    expect(card).toMatchObject({ insertText: '', unusable: true });
    expect(card?.documentation).toContain('by the code DEMO_PERMITS');
    expect(at('var a = REGSUM("|', { catalogue }).map((item) => item.insertText)).toEqual(['DEMO_PERMITS']);
  });

  it('after the template only the table is inserted, and nothing in an ordinary expression', () => {
    const catalogue = [Table, Wells];
    expect(at('rows from DEMO_TPL.|', { catalogue }).map((item) => item.insertText)).toEqual(['DEMO_TABLE']);
    expect(at('rows from OTHER.|', { catalogue })).toEqual([]);
    expect(at('|', { catalogue }).find((item) => item.label === 'DEMO_TABLE')).toMatchObject({ insertText: Table.use, name: 'Demo table · Demo template' });
  });

  it('is found by a name in another language', () => {
    expect(at('|').find((item) => item.label === 'DEMO_WELLS')?.filterText).toContain('Скважины');
  });

  it('a name of the script itself goes before the same code of the system', () => {
    const same = at('var DEMO_WELLS = 1;\n|').filter((item) => item.label === 'DEMO_WELLS');
    expect(same).toHaveLength(1);
    expect(same[0]?.insertText).toBe('DEMO_WELLS');
  });

  it('without a catalogue the list is what it was', () => {
    expect(labels(at('|', { catalogue: undefined }))).not.toContain('DEMO_WELLS');
    expect(at('var a = REGSUM("|', { catalogue: undefined })).toEqual([]);
  });

  // Monaco puts a better fit first and looks at sortText only between equal fits.
  it('what cannot be used stands after what can, by the measure of the editor', () => {
    const usable: ScriptCatalogueEntry = { ...Flow, code: 'DEMO_ZERO', names: { en: 'Demo zero' }, use: 'DEMO_ZERO' };
    const order = at('|', { catalogue: [Flow, usable] })
      .filter((item) => item.label.startsWith('DEMO_'))
      .map((item) => ({ item, score: score('demo', item.filterText ?? item.label) }))
      .sort((a, b) => b.score - a.score || (a.item.sortText ?? '').localeCompare(b.item.sortText ?? ''))
      .map(({ item }) => item.label);
    expect(order).toEqual(['DEMO_ZERO', 'DEMO_FLOW']);
  });

  it('the text to search in is not longer than the editor looks', () => {
    const names = { en: 'e'.repeat(200), ru: 'р'.repeat(200), kz: 'қ'.repeat(200) };
    const text = catalogueFilterText('CODE', names);
    expect(text.length).toBeLessThanOrEqual(128);
    expect(text).toContain('қ');
  });
});

function score(typed: string, text: string): number {
  return fuzzyScore(typed, typed.toLowerCase(), 0, text, text.toLowerCase(), 0, FuzzyScoreOptions.default)?.[0] ?? -Infinity;
}

describe('a registry inside a call', () => {
  it.each([
    ['REGSUM("DE', { inCode: true, code: 'DE' }],
    ['REGSUM("DEMO", ROW.', { inCode: false, code: 'DEMO' }],
    ['REGSUM("A", ROW.X == REGONE("B", ROW.', { inCode: false, code: 'B' }],
    ['REGSUM("A", ROW.X == Max(1, 2), ROW.', { inCode: false, code: 'A' }],
    ['REGSUM("A", ROW.X == ")", ROW.', { inCode: false, code: 'A' }],
    ['REGSUM("A", 1); var x = ROW.', null],
    ['Max("A", ', null],
  ])('%s', (before, expected) => {
    expect(registryArgumentAt(before)).toEqual(expected);
  });

  it('the literal takes the code only, ROW. takes the fields of that registry', () => {
    expect(at('var a = REGSUM("|').map((item) => item.insertText)).toEqual(['DEMO_WELLS']);
    expect(labels(at('var a = REGSUM("DEMO_WELLS", ROW.|'))).toEqual(['Code', 'Depth']);
    expect(at('var a = ROW.|')).toEqual([]);
  });
});

describe('whatever is created in the system', () => {
  const kinds = ['table', 'registry', 'permit', 'permitTable', 'gas', 'pi', 'result'] as const;
  it.each(kinds)('%s with any code and name is offered, found by its name and explained', (kind) => {
    const stamp = Math.random().toString(36).slice(2, 8).toUpperCase();
    const entry: ScriptCatalogueEntry = {
      ...Flow, kind, address: `${kind}/X_${stamp}`, code: `X_${stamp}`, names: { en: `Thing ${stamp}` }, use: `USE_${stamp}`, whyNot: null, fields: [field(`F_${stamp}`)],
    };
    const item = at('|', { catalogue: [entry] }).find((candidate) => candidate.label === entry.code);
    expect(item).toMatchObject({ insertText: `USE_${stamp}`, name: `Thing ${stamp}` });
    expect(item?.filterText).toContain(`Thing ${stamp}`);
    expect(item?.documentation).toContain(`F_${stamp}`);
  });

  it('what can be used and needs care says so', () => {
    const card = catalogueCard({ ...Flow, use: 'STREAMVALUE("DEMO_FLOW", "X", period.End)', whyNot: 'newestOfAnyKey' });
    expect(card).toContain('newest row of any object');
    expect(card).not.toContain('cannot use');
  });
});

describe('a PI calculation inside STREAMVALUE', () => {
  const Daily: ScriptCatalogueEntry = {
    ...Flow, address: 'pi/DEMO_DAILY', code: 'DEMO_DAILY', names: { en: 'Demo daily' }, whyNot: null,
    use: 'STREAMVALUE("DEMO_DAILY", "Flow rate", period.End)', fields: [field('Flow rate', { unit: 'm3' }), field('Tag', { dataType: 'Text' })],
  };
  const catalogue = [Wells, Flow, Daily];

  it.each([
    ['STREAMVALUE("DE', { code: 'DE', expects: 'code' }],
    ['STREAMVALUE("A", "', { code: 'A', expects: 'column' }],
    ["STREAMVALUE('A', 'Flow r", { code: 'A', expects: 'column' }],
    ['STREAMVALUE("A", "X", period.End, "', { code: 'A', expects: 'column' }],
    ['STREAMVALUE("A", "X", Max(1, 2), "K", "', null],
    ['STREAMVALUE("A", "X", Max(1, 2), "K", 5, "', { code: 'A', expects: 'column' }],
    ['STREAMVALUE("A", "X", "', null],
    ['STREAMVALUE("A", ', null],
    ['STREAMVALUE("A", "X", period.End) + Max("', null],
    ['STREAMVALUE("A", "X", period.End); var b = "', null],
    ['Max("', null],
  ])('%s', (before, expected) => {
    expect(streamArgumentAt(before)).toEqual(expected);
  });

  it('the first literal takes the code of what a script can read, the others the columns of the source', () => {
    const Events: ScriptCatalogueEntry = { ...Flow, address: 'pi/DEMO_EVENTS', code: 'DEMO_EVENTS', whyNot: 'eventEnd' };
    const offered = at('var a = STREAMVALUE("|', { catalogue: [...catalogue, Events] });
    expect(offered.map((item) => item.insertText)).toEqual(['DEMO_DAILY', 'DEMO_EVENTS']);
    expect(offered.some((item) => item.unusable === true)).toBe(false);
    expect(offered[1]?.documentation).toContain('events of that day would be missed');
    expect(labels(at('var a = STREAMVALUE("DEMO_DAILY", "|', { catalogue }))).toEqual(['Flow rate', 'Tag']);
    expect(labels(at('var a = STREAMVALUE("DEMO_DAILY", "Tag", period.End, "|', { catalogue }))).toEqual(['Flow rate', 'Tag']);
    expect(at('var a = STREAMVALUE("UNKNOWN", "|', { catalogue })).toEqual([]);
  });
});

describe('the card', () => {
  it('says what one row is, the time, the key, the units and who is recalculated', () => {
    expect(catalogueCard(Wells).split('\n')).toEqual([
      'Demo wells',
      'One row is: an entry of a registry',
      'Time: in force from a date to a date',
      'Key: Code',
      'Fields: Code, Depth (m)',
      'A change recalculates the documents that read it',
    ]);
  });

  it('promises no recalculation for what cannot be used', () => {
    expect(catalogueCard(Flow)).not.toContain('recalculates');
  });

  it('names the first fields and counts the rest', () => {
    const many = Array.from({ length: 15 }, (_, i) => field(`F${String(i + 1)}`));
    expect(catalogueCard({ ...Wells, fields: many })).toContain('F12 and 3 more');
  });

  it('under the mouse is the card of the list', () => {
    const text = 'var a = DEMO_WELLS;';
    const hover = scriptHoverAt(text, 12, base);
    expect(hover).toMatchObject({ from: 8, to: 18 });
    expect(hover?.item.documentation).toBe(catalogueCard(Wells));
    expect(scriptHoverAt('row.Fuel_Mass', 6, base)?.item.documentation).toContain('Unit: t');
    expect(scriptHoverAt('var unknown_thing = 1', 8, { ...base, catalogue: [] })?.item.kind).not.toBe('module');
    expect(scriptHoverAt('nothing_known', 3, base)).toBeNull();
  });
});

describe('the nearest names after a mistake', () => {
  const mistake = (code: string, text: string, name: string) => ({ code, line: 1, column: text.indexOf(name) + 1, length: name.length });

  it.each([
    ['unknownColumn', 'output X : t = row.Fuel_Mas;', 'Fuel_Mas', ['Fuel_Mass']],
    ['unknownColumn', 'output X : t = row.Feul_Mass;', 'Feul_Mass', ['Fuel_Mass']],
    ['unknownFunction', 'var a = REGSUN("A", 1, 1);', 'REGSUN', ['REGSUM']],
    ['unknownColumn', 'output X : t = row.Something;', 'Something', []],
    ['unknownName', 'var a = DEMO_FLO;', 'DEMO_FLO', []],
    ['unknownRegistry', 'var a = REGSUM("DEMO_WELL", 1, 1);', '"DEMO_WELL"', ['DEMO_WELLS']],
    ['typeMismatch', 'output X : t = row.Fuel_Mas;', 'Fuel_Mas', []],
  ])('%s: %s', (code, text, name, expected) => {
    expect(nearestNames(mistake(code, text, name), text, base)).toEqual(expected);
  });
});

describe('the answer of the server', () => {
  const names = { en: 'Demo', ru: 'Демо', kz: 'Демо' };
  const item = (over: Partial<CatalogueItemDto>): CatalogueItemDto => ({
    address: 'pi/DEMO', kind: 'pi', code: 'DEMO', names, ownerNames: null, grain: 'piDay', time: 'month', registryCode: null,
    script: { state: 'yes', insert: 'STREAMVALUE("DEMO", "Flow", period.End)', reason: null }, dataset: { state: 'yes', insert: null, reason: null }, ...over,
  });
  const column = (code: string, role: string, sourceName: string | null) => ({
    code, names, dataType: 'Number', unitCode: null, isKey: false, monthNumber: null, linksTo: null, role, sourceName, perSubstance: null,
  });

  it('gives the text to insert only when the state is yes', () => {
    expect(catalogueEntry(item({}))?.use).toBe('STREAMVALUE("DEMO", "Flow", period.End)');
    expect(catalogueEntry(item({ script: { state: 'later', insert: 'SOMETHING()', reason: null } }))?.use).toBeNull();
  });

  it.each(['noReader', 'codeNotSingle', 'noInput', 'eventEnd', 'newestOfAnyKey'])('the reason %s reaches the card as a text', (reason) => {
    const entry = catalogueEntry(item({ script: { state: 'notYet', insert: null, reason } }));
    expect(entry?.whyNot).toBe(reason);
    expect(catalogueCard(entry!)).not.toContain('methodologyScript.');
    expect(catalogueCard(entry!)).not.toMatch(/cannot use this yet$/m);
  });

  it('a value this client does not know is left out, an unknown kind too', () => {
    const entry = catalogueEntry(item({ grain: 'new', time: 'new', script: { state: 'notYet', insert: null, reason: 'new' } }));
    expect(entry).toMatchObject({ grain: null, time: null, whyNot: null, use: null });
    expect(catalogueCard(entry!)).toBe('Demo\nA script cannot use this yet');
    expect(catalogueEntry(item({ kind: 'new' }))).toBeNull();
  });

  it('of a PI calculation only the columns of the source are there, by their names in it', () => {
    const fields = [column('Flow_1', 'input', 'Flow'), column('Result_1', 'result', 'Mass'), column('Period', 'service', null)];
    expect(catalogueEntry(item({}), fields)?.fields.map((f) => f.code)).toEqual(['Flow']);
  });
});

describe('fields are read when they are needed', () => {
  const bare: ScriptCatalogueEntry = { ...Wells, fields: [] };
  const asked: string[] = [];
  const known = {
    ...base,
    catalogue: [bare, Flow],
    describe: (entry: ScriptCatalogueEntry) => {
      asked.push(entry.address);
      return Promise.resolve(entry.address === Wells.address ? Wells : entry);
    },
  };

  it('for ROW. of the registry just named, and only of that one', async () => {
    asked.length = 0;
    const text = 'var a = REGSUM("DEMO_WELLS", ROW.';
    const read = await withFieldsAt(text, text.length, known);
    expect(labels(scriptCompletions({ ...read, text, offset: text.length }))).toEqual(['Code', 'Depth']);
    expect(await withFieldsAt('var a = 1', 9, known)).toBe(known);
    expect(asked).toEqual([Wells.address]);
  });

  it('for the card of the entry the person stopped at', async () => {
    const wells = scriptCompletions({ ...known, text: '', offset: 0 }).find((item) => item.label === 'DEMO_WELLS');
    expect(wells?.documentation).not.toContain('Fields:');
    expect(await fullCard(wells!, known)).toBe(catalogueCard(Wells));
  });
});
