import { describe, expect, it } from 'vitest';
import { addJoin, emptySpec, newSource, setMap, type DatasetSpec } from '../draftModel';
import { copyText, liveCells, parseMapText, pasteChanges, pasteResult, rectangle, toggleCell } from '../matrixSelection';

function spec(): DatasetSpec {
  const ref = {
    templateCode: 'Land',
    sheetCode: 'Water',
    tableCode: 'Intake',
    shape: 'Wide' as const,
  };
  let next: DatasetSpec = {
    ...emptySpec('WaterIntake', { en: 'Water intake' }),
    columns: [
      { code: 'Source', kind: 'Text' },
      { code: 'Volume', kind: 'Number' },
      { code: 'Note', kind: 'Text' },
    ],
    sources: [newSource(ref), newSource({ ...ref, tableCode: 'Intake2' })],
  };
  next = setMap(next, [{ column: 'Source', source: 1 }], {
    kind: 'Column',
    column: 'Src',
  });
  next = setMap(next, [{ column: 'Volume', source: 1 }], {
    kind: 'FirstNonEmpty',
    columns: ['Fact', 'Plan'],
  });
  next = setMap(next, [{ column: 'Note', source: 1 }], {
    kind: 'Constant',
    value: 'n/a',
  });
  return next;
}

describe('matrixSelection', () => {
  it('прямокутник між кутами йде рядок за рядком, хоч у який бік тягнули', () => {
    expect(rectangle(spec(), { column: 'Volume', source: 2 }, { column: 'Source', source: 1 })).toEqual([
      { column: 'Source', source: 1 },
      { column: 'Source', source: 2 },
      { column: 'Volume', source: 1 },
      { column: 'Volume', source: 2 },
    ]);
  });

  it('Ctrl + клік додає клітинку і знімає вже виділену', () => {
    const one = [{ column: 'Source', source: 1 }];
    const two = toggleCell(one, { column: 'Note', source: 2 });
    expect(two).toHaveLength(2);
    expect(toggleCell(two, { column: 'source', source: 1 })).toEqual([{ column: 'Note', source: 2 }]);
  });

  it('клітинки прибраної колонки чи джерела випадають з виділення', () => {
    expect(
      liveCells(spec(), [
        { column: 'Source', source: 1 },
        { column: 'Gone', source: 1 },
        { column: 'Source', source: 3 },
      ]),
    ).toEqual([{ column: 'Source', source: 1 }]);
  });

  it('копія — написи матриці через табуляцію; клітинка поза виділенням порожня', () => {
    const all = rectangle(spec(), { column: 'Source', source: 1 }, { column: 'Note', source: 2 });
    expect(copyText(spec(), all)).toBe("Src\t\nFact ▸ Plan\t\n'= n/a\t");
    expect(
      copyText(spec(), [
        { column: 'Source', source: 1 },
        { column: 'Note', source: 1 },
      ]),
    ).toBe("Src\n\n'= n/a");
  });

  it('C-1: копія матриці не віддає Excel живу формулу, а вставка в ECR знімає апостроф', () => {
    const start = spec();
    const text = copyText(start, [{ column: 'Note', source: 1 }]);
    expect(text).toBe("'= n/a");
    expect(pasteChanges(start, text, [{ column: 'Note', source: 2 }])[0]?.map).toEqual({ kind: 'Constant', value: 'n/a' });
  });

  it('напис розбирається назад у відповідність', () => {
    expect(parseMapText('Src', [])).toEqual({ kind: 'Column', column: 'Src' });
    expect(parseMapText(' = 5 ', [])).toEqual({ kind: 'Constant', value: '5' });
    expect(parseMapText('@Month', [])).toEqual({
      kind: 'Service',
      service: 'Month',
    });
    expect(parseMapText('∅', [])).toEqual({ kind: 'Empty' });
    expect(parseMapText('Fact ▸ Plan', [])).toEqual({
      kind: 'FirstNonEmpty',
      columns: ['Fact', 'Plan'],
    });
    expect(parseMapText('', [])).toBeNull();
  });

  it('префікс — приєднання лише тоді, коли джерело-ціль таке має', () => {
    expect(parseMapText('permit.Code', ['Permit'])).toEqual({
      kind: 'Column',
      column: 'Code',
      join: 'Permit',
    });
    expect(parseMapText('permit.A ▸ permit.B', ['permit'])).toEqual({
      kind: 'FirstNonEmpty',
      columns: ['A', 'B'],
      join: 'permit',
    });
    expect(parseMapText('permit.Code', [])).toEqual({
      kind: 'Column',
      column: 'permit.Code',
    });
  });

  it('скопійований стовпець джерела 1 вставляється в джерело 2 тим самим блоком', () => {
    const start = spec();
    const text = copyText(start, rectangle(start, { column: 'Source', source: 1 }, { column: 'Note', source: 1 }));
    expect(pasteChanges(start, text, [{ column: 'Source', source: 2 }])).toEqual([
      {
        cell: { column: 'Source', source: 2 },
        map: { kind: 'Column', column: 'Src' },
      },
      {
        cell: { column: 'Volume', source: 2 },
        map: { kind: 'FirstNonEmpty', columns: ['Fact', 'Plan'] },
      },
      {
        cell: { column: 'Note', source: 2 },
        map: { kind: 'Constant', value: 'n/a' },
      },
    ]);
  });

  it('одна клітинка в буфері заповнює все виділення; блок за краєм матриці обрізається', () => {
    const start = spec();
    expect(
      pasteChanges(start, '= 0', [
        { column: 'Source', source: 2 },
        { column: 'Note', source: 2 },
      ]).map((change) => change.cell.column),
    ).toEqual(['Source', 'Note']);

    // Two rows over three columns from the last row of the second source: one cell remains.
    expect(pasteChanges(start, 'A\tB\tC\nD\tE\tF\n', [{ column: 'Note', source: 2 }])).toEqual([
      {
        cell: { column: 'Note', source: 2 },
        map: { kind: 'Column', column: 'A' },
      },
    ]);
  });

  it('порожні клітинки буфера нічого не стирають, а приєднання береться з джерела-цілі', () => {
    const joined = addJoin(spec(), 2, {
      alias: 'permit',
      kind: 'PermitTable',
      keys: [],
    } as never);
    expect(pasteChanges(joined, '\npermit.Code', [{ column: 'Source', source: 2 }])).toEqual([
      {
        cell: { column: 'Volume', source: 2 },
        map: { kind: 'Column', column: 'Code', join: 'permit' },
      },
    ]);
  });

  it('посилання join1.X на приєднання, якого в джерелі немає, пропускається і лічиться, а не стає назвою колонки', () => {
    expect(parseMapText('join1.Code', [])).toBeNull();
    expect(parseMapText('join1.Code', ['join2'])).toBeNull();
    expect(parseMapText('join1.Code', ['join1'])).toEqual({ kind: 'Column', column: 'Code', join: 'join1' });

    const start = spec();
    expect(pasteResult(start, 'join1.Code\nSource', [{ column: 'Source', source: 2 }])).toEqual({
      changes: [{ cell: { column: 'Volume', source: 2 }, map: { kind: 'Column', column: 'Source' } }],
      skipped: 1,
    });
    // An empty clipboard cell is not «skipped»: there is simply nothing to paste.
    expect(pasteResult(start, '\nSource', [{ column: 'Source', source: 2 }]).skipped).toBe(0);
  });
});
