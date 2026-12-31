import { afterAll, beforeAll, describe, expect, it, vi } from 'vitest';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import {
  catalogueCard,
  catalogueFilterText,
  registryArgumentAt,
  type ScriptCatalogueEntry,
  type ScriptCatalogueField,
} from '../scriptCatalogue';
import { scriptCompletions, type ScriptCompletionContext, type ScriptCompletionItem } from '../scriptCompletion';
import { nearestNames, scriptHoverAt } from '../scriptHover';

/* F400: invented data only; the texts are those of the seed. */

type FuzzyScore = (typed: string, low: string, at: number, word: string, wordLow: string, wordAt: number, options: unknown) => [number] | undefined;

/** The measure Monaco itself sorts the list by. ⚠ Not a public part of it and without types, hence the path in a constant. */
const FiltersPath: string = 'monaco-editor/base/common/filters.js';
let monacoFilters: { fuzzyScore: FuzzyScore; FuzzyScoreOptions: { default: unknown } };

beforeAll(async () => {
  monacoFilters = (await import(/* @vite-ignore */ FiltersPath)) as typeof monacoFilters;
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
  kind: 'registry', code: 'DEMO_WELLS', names: { en: 'Demo wells', ru: 'Скважины' }, grain: 'entry', time: 'inForce',
  use: 'REGONE("DEMO_WELLS", ROW.Code == "")', whyNot: null,
  fields: [field('Code', { dataType: 'Text', isKey: true }), field('Depth', { unit: 'm' })],
};
const Flow: ScriptCatalogueEntry = {
  kind: 'pi', code: 'DEMO_FLOW', names: { en: 'Demo flow' }, grain: 'piDay', time: 'month', use: null, whyNot: 'no reader', fields: [],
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
    expect(flow?.documentation).toContain('cannot use this yet: no reader');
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
  const { fuzzyScore, FuzzyScoreOptions } = monacoFilters;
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
    ['typeMismatch', 'output X : t = row.Fuel_Mas;', 'Fuel_Mas', []],
  ])('%s: %s', (code, text, name, expected) => {
    expect(nearestNames(mistake(code, text, name), text, base)).toEqual(expected);
  });
});
