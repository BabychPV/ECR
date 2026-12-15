import { describe, expect, it, vi } from 'vitest';
import { tableFor } from '../import/addColumn';
import { columnNamesOf } from '../import/fieldLabels';
import { airOwnTables } from '../airSchema';
import type { PermitType } from '@/features/permits/api/types';

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  language: () => 'en',
}));

/**
 * ✎ no-hardcode-templates PR9c: коди таблиць AIR приходять від сервера. Коди тут навмисно не «AIR_SOURCES» — функція, що
 * вшила б код у клієнт, червоніє.
 */
const schema = { typeCode: 'AIR', sourcesTable: 'SRC_X', substancesTable: 'SUBST_X' };

const column = (code: string, en: string) => ({ code, nameL10n: { en } }) as unknown as PermitType['tables'][number]['columns'][number];
const table = (code: string, ...columns: ReturnType<typeof column>[]) =>
  ({ code, nameL10n: { en: code }, order: 1, rules: [], columns }) as unknown as PermitType['tables'][number];

describe('коди таблиць AIR від сервера', () => {
  it('«Add as new column»: рівень → таблиця з відповіді сервера', () => {
    expect(tableFor('Parent', schema)).toBe('SRC_X');
    expect(tableFor('Child', schema)).toBe('SUBST_X');
  });

  it('назви колонок — лише з двох таблиць імпорту, за кодами сервера', () => {
    const type = { tables: [table('SRC_X', column('FILE_B', 'Workshop')), table('SUBST_X', column('FILE_C', 'Gas')), table('OTHER', column('FILE_D', 'Other'))] } as unknown as PermitType;

    expect([...columnNamesOf(type, schema).entries()]).toEqual([
      ['FILE_B', 'Workshop'],
      ['FILE_C', 'Gas'],
    ]);
  });

  it('таблиці «Sources & parameters» — дві таблиці сервера', () => {
    expect([...airOwnTables(schema)]).toEqual(['SRC_X', 'SUBST_X']);
  });
});
