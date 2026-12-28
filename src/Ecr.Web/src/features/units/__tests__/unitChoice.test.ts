import { describe, expect, it } from 'vitest';
import type { ComboboxItem } from '@mantine/core';
import type { UnitRef } from '@/api/types';
import { unitTextsOf } from '@/features/grid/pastedIdentifier';
import { findUnit, unitChoices, unitNames } from '../unitChoice';

const units = [
  { id: 1, code: 'm3', dimensionCode: 'Volume' },
  { id: 2, code: 'Sm3', dimensionCode: 'StdVolume' },
  { id: 3, code: 'kg_per_m3', dimensionCode: 'MassPerVolume' },
  { id: 4, code: 'pct_vol', dimensionCode: 'Dimensionless' },
  { id: 5, code: 'degC', dimensionCode: 'Temperature', symbolL10n: { en: '°C' } },
  { id: 6, code: 't', dimensionCode: 'Mass', symbolL10n: { en: 't' } },
  { id: 7, code: 'tonne_uk', dimensionCode: 'Mass', symbolL10n: { en: 't' } },
] as unknown as UnitRef[];

const found = (search: string): string[] =>
  (findUnit({ options: unitChoices(units), search, limit: Infinity }) as ComboboxItem[]).map((option) => option.value);

/** The lists name a unit by its symbol; a person who knows the code, or has no `³` on the keyboard, still has to find it. */
describe('the search in a list of units', () => {
  it.each([
    ['m3', ['1', '2', '3']],
    ['Sm3', ['2']],
    ['Sm³', ['2']],
    ['kg_per_m3', ['3']],
    ['KG/M3', ['3']],
    ['pct_vol', ['4']],
    ['%vol', ['4']],
    ['degc', ['5']],
    ['°C', ['5']],
    ['tonne_uk', ['7']],
    ['nothing', []],
  ])('%s', (search, ids) => {
    expect(found(search)).toEqual(ids);
  });

  it('an empty search leaves them all', () => {
    expect(found(' ')).toHaveLength(units.length);
  });
});

it('two units with one symbol are told apart by their codes, the others keep the symbol alone', () => {
  expect(units.map(unitNames(units))).toEqual(['m³', 'Sm³', 'kg/m³', '% vol', '°C', 't [t]', 't [tonne_uk]']);
});

describe('a unit pasted into a registry or a document', () => {
  it.each([['SM3', 2], ['Sm³', 2], ['kg/m³', 3], ['t [tonne_uk]', 7], ['t', 6], ['nothing', undefined], ['sM3', 2]])('%s', (text, id) => {
    expect(unitTextsOf(units).find(text)).toEqual(id === undefined ? [] : [id]);
  });
});
