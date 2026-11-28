import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { testTheme } from '@/test/render';
import { DocumentInspector, IssuesPageSize } from '../DocumentInspector';
import { clearInspectedCell, publishInspectedCell, type InspectedCell } from '../inspectedCell';

/**
 * C1-02: вкладка Issues при тисячах зауважень.
 *
 * ⛔ Два механізми, обидва тут тримаються:
 *   1. ✎ D-584: однакове правило колонки — ОДИН пункт «N rows»; його місця малюються порціями (`IssuesPageSize`),
 *      а не всі одразу;
 *   2. рух курсора в сітці (`publishInspectedCell` → `useInspectedCell` у корені інспектора) НЕ
 *      перемальовує перелік: `IssuesPanel` під `memo`, колбеки стабільні.
 *
 * ⚠ `formatCount` підмінений лічильником: лічильник пункту («N rows») рахується на кожен рендер пункту, тож число
 * викликів з основою `inspector.issues.*` і є число перемальованих пунктів.
 */
const itemRenders = { count: 0 };

vi.mock('@/shared/format/plural', async (original) => {
  const actual = await original<typeof import('@/shared/format/plural')>();
  return {
    ...actual,
    formatCount: (count: number, key: string, params?: Record<string, string | number>) => {
      if (key.startsWith('inspector.issues.')) itemRenders.count += 1;
      return actual.formatCount(count, key, params);
    },
  };
});

const Tables = [
  {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'A',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet A' } },
    sheetOrdinal: 0,
    tableCode: 'T1',
    tableDefId: 1,
    tableInstanceId: 10,
    tableNameL10n: { values: { en: 'Table 1' } },
    tableOrdinal: 0,
  } as DocumentTableDto,
];

const Total = IssuesPageSize * 2 + 50;

const Findings: ValidationFindingDto[] = Array.from({ length: Total }, (_, index) => ({
  severity: 'Error',
  ruleCode: 'REQ',
  message: `Required value is missing ${String(index)}`,
  tableDefId: 1,
  rowKey: `R${String(index)}`,
  columnCode: 'C1',
  blocksSave: true,
}));

function cell(rowKey: string): InspectedCell {
  return {
    tableInstanceId: 10,
    periodKey: 202609,
    rowKey,
    rowLabel: rowKey,
    columnCode: 'C1',
    columnDefId: 33,
    columnHeader: 'Volume',
    unitSymbol: null,
    dataType: 'Decimal',
    scale: 2,
    isCalculated: false,
    isReadOnly: false,
    value: '1',
  } as InspectedCell;
}

function Harness(): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return (
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/documents/1?panel=issues']}>
          <DocumentInspector
            documentId={1}
            periodKey={202609}
            tables={Tables}
            messages={Findings}
            onSelectFinding={() => undefined}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

const rows = (): number => document.querySelectorAll('[data-issue-place]').length;

beforeEach(() => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 404 })));
  itemRenders.count = 0;
});

afterEach(() => {
  cleanup();
  act(() => clearInspectedCell());
  vi.unstubAllGlobals();
});

describe('C1-02 · Issues інспектора під навантаженням', () => {
  it('однакове правило — один пункт «N rows»; місця — порціями, «ще» додає наступну, поки не покаже всі', () => {
    render(<Harness />);

    expect(document.querySelectorAll('[data-issue-id]')).toHaveLength(1);
    expect(document.querySelector('[data-issue-count]')?.getAttribute('data-issue-count')).toBe(String(Total));
    expect(rows()).toBe(0);
    fireEvent.click(document.querySelector<HTMLElement>('[data-issue-expand]') as HTMLElement);
    expect(rows()).toBe(IssuesPageSize);

    const more = (): HTMLElement | null => document.querySelector<HTMLElement>('[data-issue-more]');

    fireEvent.click(more() as HTMLElement);
    expect(rows()).toBe(IssuesPageSize * 2);

    fireEvent.click(more() as HTMLElement);
    expect(rows()).toBe(Total);
    expect(more()).toBeNull();
  });

  it('рух курсора в сітці не перемальовує перелік зауважень', () => {
    render(<Harness />);
    act(() => publishInspectedCell(cell('R1')));

    const before = itemRenders.count;
    expect(before).toBeGreaterThan(0);

    act(() => publishInspectedCell(cell('R2')));
    act(() => publishInspectedCell(cell('R3')));

    // Корінь інспектора перемалювався (чип адреси в шапці), а перелік — ні.
    expect(document.querySelector('[data-inspector-address]')?.textContent).toContain('R3');
    expect(itemRenders.count).toBe(before);
  });
});
