import { describe, expect, it } from 'vitest';
import type { PermitTypeTable } from '../api/types';
import { suggestMapping } from '../bindings/bindingModel';
import { furtherBody, missingFields, type FurtherField } from '../permit/furtherModel';
import { fieldsOf, newRowItem } from '../permit/model';

/* A retired field of a permit type: not offered for anything new. Invented codes. */

const column = (code: string, isRetired: boolean): PermitTypeTable['columns'][number] =>
  ({
    code,
    nameL10n: { en: code },
    dataType: 'String',
    unitId: null,
    required: false,
    key: false,
    group: null,
    precision: null,
    scale: null,
    listScope: null,
    listRegistryCode: null,
    siblingTableCode: null,
    choices: null,
    order: 1,
    isRetired,
  }) as PermitTypeTable['columns'][number];

const table = { code: 'T1', columns: [column('Kept', false), column('Old', true)] } as PermitTypeTable;

const further = (code: string, isRetired: boolean): FurtherField =>
  ({ code, nameL10n: { en: code }, dataType: 'String', required: false, value: 'stored', isRetired }) as FurtherField;

describe('a retired permit field', () => {
  it('is not sent with a new row: typed, pasted or restored', () => {
    const item = newRowItem('row', 7, fieldsOf(table, new Map()), { Kept: 'a', Old: 'b' });

    expect(item.values).toEqual({ PERMIT: '7', Kept: 'a' });
  });

  it('is not offered by the binding wizard', () => {
    const sheet = { id: 1, code: 'S', rowMode: 'Dynamic', columns: [] };

    expect(suggestMapping(table, sheet).map((row) => row.fieldCode)).toEqual(['Kept']);
  });

  it('is not sent by the header form or a renewal', () => {
    const fields = [further('Kept', false), further('Old', true)];

    expect(furtherBody(fields, { Kept: 'a', Old: 'stored' })).toEqual({ Kept: 'a' });
    expect(missingFields([{ ...further('Old', true), value: null, required: true }])).toEqual([]);
  });
});
