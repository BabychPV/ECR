import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { describe, expect, it } from 'vitest';
import type { ColumnDto, UnitRef } from '@/api/types';
import { differsInPrefix } from '@/features/units/unitTexts';
import { pastedIdentifier } from '../pastedIdentifier';

const column = { dataType: 'Unit', lookupRegistryDefId: null } as unknown as ColumnDto;
const read = (codes: readonly string[], text: string) =>
  pastedIdentifier(column, { entries: new Map(), units: codes.map((code, i) => ({ id: i + 1, code }) as UnitRef), unlisted: new Map() })(text);

/** F313: `Mg` pasted from Excel became `mg` where the catalog had no megagram: a billion times less, without a word. */
describe('a pasted unit', () => {
  it.each([
    ['Mg', ['mg', 'Mg'], '2'],
    ['mg', ['mg', 'Mg'], '1'],
    ['KG', ['kg', 't'], '1'],
    ['M3', ['m3'], '1'],
    ['PPM', ['ppm'], '1'],
    ['MOL', ['mol'], '1'],
    ['GJ', ['mW', 'MW', 'gj'], '3'],
  ])('%s of %j is taken', (text, codes, value) => {
    expect(read(codes, text)).toEqual({ value });
  });

  it.each([
    ['Mg', ['mg']],
    ['mg', ['Mg']],
    ['MW', ['mW']],
    ['kg/mJ', ['kg/MJ']],
    ['pa', ['Pa']],
  ])('%s is not read as the other unit of %j: the text stays for the person', (text, codes) => {
    expect(read(codes, text)).toEqual({ value: text });
  });

  it('is found by the symbol the page shows, and the case of a prefix counts there too', () => {
    const units = [{ id: 7, code: 'milligram', symbolL10n: { en: 'mg' } }, { id: 8, code: 'ton', symbolL10n: { en: 't' } }] as unknown as UnitRef[];
    const pasted = pastedIdentifier(column, { entries: new Map(), units, unlisted: new Map() });
    expect(['mg', 'T', 'Mg'].map((text) => pasted(text))).toEqual([{ value: '7' }, { value: '8' }, { value: 'Mg' }]);
  });

  it('is refused with the choice where two units of the catalog differ in case alone', () => {
    expect(read(['mg', 'Mg'], 'MG')).toHaveProperty('refused');
  });

  it('is found at once in a big catalog', () => {
    const codes = Array.from({ length: 1000 }, (_, i) => `u${i}`);
    expect(read([...codes, 'mg'], 'Mg')).toEqual({ value: 'Mg' });
    expect(read([...codes, 'mg'], 'U999')).toEqual({ value: '1000' });
  });
});

it('differsInPrefix looks at prefixes only, as the server does', () => {
  const pairs = JSON.parse(readFileSync(resolve(__dirname, '../../../../../../tests/Ecr.TestKit/Fixtures/unit-code-case.json'), 'utf-8')) as {
    another: [string, string][];
    same: [string, string][];
  };
  expect(pairs.another.filter(([written, listed]) => !differsInPrefix(written, listed))).toEqual([]);
  expect(pairs.same.filter(([written, listed]) => differsInPrefix(written, listed))).toEqual([]);
  expect(pairs.another.length * pairs.same.length).toBeGreaterThan(0);
});
