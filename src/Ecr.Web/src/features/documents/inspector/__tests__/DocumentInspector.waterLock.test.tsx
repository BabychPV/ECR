import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import {
  attentionRowCount,
  publishTableAttention,
  requestAttentionFocus,
  resetRowAttentionForTests,
  type TableAttention,
} from '@/features/grid/rowAttentionStore';
import { testTheme } from '@/test/render';
import { DocumentInspector } from '../DocumentInspector';
import { clearInspectedCell, publishInspectedCell } from '../inspectedCell';

/**
 * ✎ UAT 08.11, Water Report (документ LAND-FULL, аркуш «Water Report», рядок «Sea Water Intake», січень 2026).
 *
 * - d3: «!» біля підпису рядка (`requestAttentionFocus`) відкриває Issues і ставить фокус на пункт цього рядка;
 * - d4: Issues перелічує рядки, що потребують уваги, і закриті місяці; порожній перелік каже, ЩО перевірено і КОЛИ;
 * - d5: шапка інспектора називає ТОЙ САМИЙ період, що й сторінка (не «August», коли показано січень).
 *
 * ✎ D-584: рядок з утраченим посиланням — пункт Issues «Reference links» (ключі рядків — `data-issue-keys`); закриті
 * місяці — довідка під переліком, у лічильник не йдуть.
 *
 * ⛔ Червоне без фіксу: без пункту рядка — немає `[data-issue-keys]`; без ефекту фокуса — панель
 * не відкривається; без чипа періоду — немає `[data-inspector-period]`; без `noIssuesChecked` — немає периоду в
 * порожньому стані.
 */

const Tables: DocumentTableDto[] = [
  {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'WR',
    sheetDefId: 166,
    sheetNameL10n: { values: { en: 'Water Report' } },
    sheetOrdinal: 0,
    tableCode: 'T7_00',
    tableDefId: 701,
    tableInstanceId: 597,
    tableNameL10n: { values: { en: '7.00 Water Report' } },
    tableOrdinal: 0,
  } as DocumentTableDto,
];

const January: TableAttention = {
  tableInstanceId: 597,
  periodKey: 202601,
  rows: [
    {
      key: '597:R7001000',
      tableInstanceId: 597,
      periodKey: 202601,
      rowKey: 'R7001000',
      rowLabel: 'Sea Water Intake',
      reason: 'grid.rowAttention.orphaned grid.rowAttention.locked',
    },
  ],
  lockedMonths: 'January–August',
};

const itemOf = (key: string): HTMLElement | undefined =>
  Array.from(document.querySelectorAll<HTMLElement>('[data-issue-keys]')).find((element) =>
    (element.dataset['issueKeys'] ?? '').split('\n').includes(key),
  );

vi.stubGlobal('fetch', vi.fn(async () => new Response('[]', { status: 200, headers: { 'Content-Type': 'application/json' } })));

function Harness({
  periodKey = 202601,
  checkedAt = null,
  messages = [],
}: {
  periodKey?: number;
  checkedAt?: Date | null;
  messages?: ValidationFindingDto[];
}): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return (
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/documents/2']}>
          <DocumentInspector
            documentId={2}
            periodKey={periodKey}
            tables={Tables}
            messages={messages}
            onSelectFinding={() => undefined}
            checkedAt={checkedAt}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

afterEach(() => {
  cleanup();
  act(() => resetRowAttentionForTests());
  act(() => clearInspectedCell());
});

describe('Water lock: Issues і шапка інспектора (UAT 08.11)', () => {
  it('d3: «!» рядка відкриває Issues і ставить фокус на пункт рядка', async () => {
    render(<Harness />);
    act(() => publishTableAttention(597, January));
    expect(document.querySelector('[data-inspector="issues"]')).toBeNull();

    act(() => requestAttentionFocus('597:R7001000'));

    await waitFor(() => expect(document.querySelector('[data-inspector="issues"]')).not.toBeNull());
    const item = itemOf('597:R7001000');
    expect(item?.getAttribute('data-issue-kind')).toBe('link');
    expect(item?.textContent).toContain('Sea Water Intake');
    await waitFor(() => expect(document.activeElement).toBe(item));
  });

  it('d4: закриті місяці перелічено, порожній перелік перевірки каже, що перевірено і коли', async () => {
    render(<Harness checkedAt={new Date(2026, 10, 8, 9, 15)} />);
    // Лише закриті місяці (рядків з утраченим посиланням немає): перелік проблем порожній, довідка — під ним.
    act(() => publishTableAttention(597, { ...January, rows: [] }));
    fireEvent.click(document.querySelector<HTMLElement>('[data-inspector-issues]') as HTMLElement);

    await waitFor(() => expect(document.querySelector('[data-inspector-locked="597"]')).not.toBeNull());
    expect(document.querySelector('[data-inspector-locked="597"]')?.textContent).toContain('inspector.attention.lockedMonths');

    const empty = document.querySelector('.ecr-insp-empty');
    expect(empty?.textContent).toContain('inspector.noIssuesChecked');
    expect(empty?.textContent).toContain('inspector.checkedAt');
    // ✎ F13-p209 (d4): дата І час, не лише «09:15» — ⛔ червоне без фіксу (`formatTime`).
    expect(empty?.textContent).toMatch(/inspector\.checkedAt \(time=[^)]*2026[^)]*\)/);
  });

  it('d4: інший період — чужих пунктів немає; кнопка Issues каже про рядок, що потребує уваги', () => {
    render(<Harness periodKey={202608} />);
    act(() => publishTableAttention(597, January));

    expect(document.querySelector('[data-inspector-issues]')?.getAttribute('data-inspector-issues')).toBe('0');

    cleanup();
    render(<Harness periodKey={202601} />);
    act(() => publishTableAttention(597, January));
    // ✎ D-584: рядок, що потребує уваги, — проблема документа: кнопка рахує його («1 issue»).
    expect(document.querySelector('[data-inspector-issues]')?.getAttribute('data-inspector-issues')).toBe('1');
    expect(document.querySelector('[data-inspector-issues]')?.textContent).toContain('document=1');
  });

  it('d5: шапка інспектора називає період сторінки', async () => {
    const { rerender } = render(<Harness periodKey={202601} />);
    act(() => publishTableAttention(597, January));
    act(() => requestAttentionFocus('597:R7001000'));

    await waitFor(() => expect(document.querySelector('[data-inspector-period]')).not.toBeNull());
    expect(document.querySelector('[data-inspector-period]')?.getAttribute('data-inspector-period')).toBe('202601');
    expect(screen.getByRole('heading', { level: 2 }).textContent).toMatch(/2026/);

    rerender(<Harness periodKey={202608} />);
    expect(document.querySelector('[data-inspector-period]')?.getAttribute('data-inspector-period')).toBe('202608');
  });

  // ⛔ Червоне без фіксу: чип був «R7001000 · August» (код колонки місяця) — без «Column», і читався як період.
  it('d5: чип адреси комірки — назва КОЛОНКИ з позначкою «Column», не голий код місяця', async () => {
    act(() =>
      publishInspectedCell({
        tableInstanceId: 597,
        periodKey: 202601,
        rowKey: 'R7001000',
        rowLabel: 'Sea Water Intake',
        columnCode: 'August',
        columnDefId: 7008,
        columnHeader: 'August',
        unitSymbol: null,
        dataType: 'Decimal',
        scale: 2,
        isCalculated: false,
        isReadOnly: true,
        value: '',
      }),
    );
    render(<Harness periodKey={202601} />);
    act(() => publishTableAttention(597, January));
    act(() => requestAttentionFocus('597:R7001000'));

    await waitFor(() => expect(document.querySelector('[data-inspector-address]')).not.toBeNull());
    const chip = document.querySelector('[data-inspector-address]');
    expect(chip?.getAttribute('data-inspector-column')).toBe('August');
    expect(chip?.textContent).toContain('inspector.info.column');
    // ✎ DOCUX 27.11: рядок — підписом сітки, як у рядку формули; ключ рядка — лише в Info («Technical address»).
    expect(chip?.textContent).toContain('Sea Water Intake · ');
    expect(chip?.textContent).not.toContain('R7001000');
  });

  /*
   * ✎ F13-p210: попередження правила дозволу (місяці лише з обчисленими значеннями поза чинністю) — на рядку в сітці
   * жовтим; у Issues воно лишається пунктом ПЕРЕВІРКИ (попередження, не помилка), адреса — назва рядка, а «⚠» рядка
   * веде на цей пункт. Розділ «увага» його не дублює.
   * ⛔ Червоне без фіксу: чип «R7001000 · PermitNumber»; немає `data-inspector-finding`; пункт у розділі «увага».
   */
  it('F13-p210: попередження дозволу — пункт перевірки з назвою рядка; «⚠» веде на нього; без дубля', async () => {
    const warning: ValidationFindingDto = {
      blocksSave: false,
      columnCode: 'PermitNumber',
      message: 'Permit KZ1 (column "Permit number") is valid 01.03.2026 – … and does not cover the month with calculated values: 01.2026.',
      rowKey: 'R7001000',
      ruleCode: 'PERMIT-VALIDITY',
      severity: 'Warning',
      tableDefId: 701,
    };
    const withWarning: TableAttention = {
      tableInstanceId: 597,
      tableDefId: 701,
      periodKey: 202601,
      rows: [
        {
          key: '597:R7001000',
          tableInstanceId: 597,
          periodKey: 202601,
          rowKey: 'R7001000',
          rowLabel: 'Sea Water Intake',
          reason: warning.message,
          severity: 'Warning',
          focusKey: 'finding:701:R7001000',
        },
      ],
      lockedMonths: null,
    };
    render(<Harness messages={[warning]} />);
    act(() => publishTableAttention(597, withWarning));
    act(() => requestAttentionFocus('finding:701:R7001000'));

    await waitFor(() => expect(document.querySelector('[data-inspector="issues"]')).not.toBeNull());
    await waitFor(() => expect(itemOf('finding:701:R7001000')).toBeDefined());
    const item = itemOf('finding:701:R7001000');
    expect(item?.getAttribute('data-severity')).toBe('Warning');
    expect(item?.getAttribute('data-issue-kind')).toBe('rule');
    const where = item?.querySelector('[data-issue-where]');
    expect(where?.textContent).toBe('7.00 Water Report · PermitNumber · Sea Water Intake');
    expect(where?.textContent).not.toContain('R7001000');
    await waitFor(() => expect(document.activeElement).toBe(item));
    // Без дубля: попередження рядка — не другий пункт «Reference links».
    expect(document.querySelector('[data-issue-kind="link"]')).toBeNull();
    expect(document.querySelector('[data-inspector-attention-list]')).toBeNull();
  });

  /*
   * ✎ D-584: попередження дозволу + закриті місяці — попередження лишається пунктом перевірки (а не «рядком уваги»),
   * закриті місяці — довідка під переліком; другого пункту чи числа для того самого рядка немає.
   */
  it('попередження дозволу й закриті місяці: жодного пункту «Reference links», місяці — довідкою', async () => {
    const warningLocked: TableAttention = {
      tableInstanceId: 597,
      tableDefId: 701,
      periodKey: 202601,
      rows: [
        {
          key: '597:R7001000',
          tableInstanceId: 597,
          periodKey: 202601,
          rowKey: 'R7001000',
          rowLabel: 'Sea Water Intake',
          reason: 'permit warning',
          severity: 'Warning',
          focusKey: 'finding:701:R7001000',
        },
      ],
      lockedMonths: 'February–August',
    };
    render(<Harness />);
    act(() => publishTableAttention(597, warningLocked));
    fireEvent.click(document.querySelector<HTMLElement>('[data-inspector-issues]') as HTMLElement);

    await waitFor(() => expect(document.querySelector('[data-inspector-attention-list]')).not.toBeNull());
    expect(document.querySelector('[data-inspector-locked="597"]')).not.toBeNull();
    expect(document.querySelector('[data-issue-kind="link"]')).toBeNull();
    expect(document.querySelector('[data-inspector-issues]')?.getAttribute('data-inspector-issues')).toBe(String(attentionRowCount([], 202601)));
  });
});
