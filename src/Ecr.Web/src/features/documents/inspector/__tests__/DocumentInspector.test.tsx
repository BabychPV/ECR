import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { testTheme } from '@/test/render';
import { DocumentPeriodContext } from '@/features/documents/documentPeriod';
import { requestStatusTab } from '@/features/documents/notices/useOpenStatus';
import { DocumentInspector, type SheetLogTarget } from '../DocumentInspector';
import { clearInspectedCell, inspectedCell, publishInspectedCell, type InspectedCell } from '../inspectedCell';

/**
 * Інспектор документа (`UI-25`): закритий за замовчуванням, «K issues»
 * відкриває Issues за таблицями, клік веде в клітинку, `Esc` повертає фокус,
 * History — історія комірки (`BE-03`, `D15-16`), Info — метадані.
 *
 * ⛔ Окремий блок «Scope»: роль бачить ОДИН аркуш (`tables` — лише його
 * таблиці), а сервер віддає зауваження й статуси ще й прихованого аркуша з
 * `null`-лічильниками. Інспектор не має показати ні назви, ні тексту, ні
 * лічильників прихованого аркуша, а `null` — як «—», не 0.
 */

function table(sheetCode: string, sheetOrdinal: number, tableDefId: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode,
    sheetDefId: sheetOrdinal + 1,
    sheetNameL10n: { values: { en: `Sheet ${sheetCode}` } },
    sheetOrdinal,
    tableCode: `T${String(tableDefId)}`,
    tableDefId,
    tableInstanceId: tableDefId * 10,
    tableNameL10n: { values: { en: `Visible table ${String(tableDefId)}` } },
    tableOrdinal: 0,
  } as DocumentTableDto;
}

const VisibleTables = [table('A', 0, 1)];

const Findings: ValidationFindingDto[] = [
  { severity: 'Error', ruleCode: 'CAP', message: 'Fuel is over the cap', tableDefId: 1, rowKey: 'R4', columnCode: 'C3', blocksSave: true },
  { severity: 'Warning', ruleCode: 'HRS', message: 'Hours exceed the period', tableDefId: 1, rowKey: 'R5', columnCode: 'C1', blocksSave: false },
  // ⛔ Прихований аркуш: сервер до фіксу міг віддати.
  { severity: 'Error', ruleCode: 'SECRET', message: 'Secret sheet finding', tableDefId: 99, rowKey: 'R1', columnCode: 'C1', blocksSave: true },
];

function jsonResponse(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
  const url = String(input);

  if (url.includes('/tables/status')) {
    return jsonResponse([
      { tableDefId: 1, sheetCode: 'A', inputCells: 4, filledCells: 2, errorCount: null, warningCount: null },
      { tableDefId: 99, sheetCode: 'HIDDEN', inputCells: 9, filledCells: 9, errorCount: 7, warningCount: 3 },
    ]);
  }

  if (url.includes('/sheets/101/activity')) {
    const base = {
      periodKey: 202609, rowKey: null, rowLabelL10n: null, columnDefId: null, columnCode: null, columnHeaderL10n: null,
      columnDataType: null, tableCode: null, tableNameL10n: null, oldValue: null, newValue: null, origin: null,
      action: null, fromState: null, toState: null, reason: null,
    };
    if (url.includes('cursor=NEXT')) {
      return jsonResponse({
        items: [{ ...base, kind: 'Workflow', at: '2026-10-29T08:00:00Z', byDisplayName: 'author', action: 'Submit', fromState: 'Draft', toState: 'Submitted' }],
        nextCursor: null,
      });
    }

    return jsonResponse({
      items: [
        {
          ...base, kind: 'Workflow', at: '2026-10-29T10:00:00Z', byDisplayName: 'land-owner', action: 'Reject',
          fromState: 'Submitted', toState: 'Rejected', reason: 'Correct <b>the</b> figures',
        },
        {
          ...base, kind: 'CellEdit', at: '2026-10-29T09:00:00Z', byDisplayName: url.includes('includeSystem=true') ? 'system' : 'M. Petrenko',
          origin: url.includes('includeSystem=true') ? 'Recalculation' : 'UserEdit', rowKey: 'R4', columnCode: 'C3', tableCode: 'T1',
          rowLabelL10n: { values: { en: 'Diesel' } }, columnHeaderL10n: { values: { en: 'Volume' } }, tableNameL10n: { values: { en: 'Fuel' } },
          oldValue: '10', newValue: '12.5', columnDefId: 33,
        },
      ],
      nextCursor: 'NEXT',
    });
  }

  if (url.includes('/api/v1/audit/cells')) {
    return jsonResponse({
      items: [
        {
          changedAt: '2026-09-17T08:12:00Z',
          changedByUserId: 5,
          changedByDisplayName: 'M. Petrenko',
          columnDefId: 33,
          documentId: 1,
          isLateEdit: false,
          isOutOfWindow: false,
          newValue: '12.5',
          oldValue: '10',
          origin: 'UserEdit',
          periodKey: 202609,
          rowKey: 'R4',
        },
        {
          changedAt: '2025-09-17T08:12:00Z',
          changedByUserId: 6,
          changedByDisplayName: 'Other period',
          columnDefId: 33,
          documentId: 1,
          isLateEdit: false,
          isOutOfWindow: false,
          newValue: '1',
          oldValue: null,
          origin: 'Import',
          periodKey: 202509,
          rowKey: 'R4',
        },
      ],
      nextCursor: null,
    });
  }

  return new Response(null, { status: 404 });
});

let location = '';
function LocationProbe(): null {
  location = useLocation().search;
  return null;
}

function Harness({
  entry = '/documents/1',
  messages = Findings,
  onSelect = () => {},
  seq,
  documentId = 1,
  onOpenCell,
}: {
  documentId?: number;
  entry?: string;
  messages?: ValidationFindingDto[] | null;
  onSelect?: (finding: ValidationFindingDto) => void;
  seq?: number;
  onOpenCell?: (target: SheetLogTarget) => void;
}): JSX.Element {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  return (
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[entry]}>
          <LocationProbe />
          <button type="button">Validate</button>
          <DocumentInspector
            documentId={documentId}
            periodKey={202609}
            tables={VisibleTables}
            messages={messages}
            onSelectFinding={onSelect}
            validatedSeq={seq}
            sheet={{ sheetDefId: 101, code: 'A', name: 'Sheet A' }}
            activeSheetKey="A"
            onOpenCell={onOpenCell}
          />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>
  );
}

const Cell: InspectedCell = {
  tableInstanceId: 10,
  periodKey: 202609,
  rowKey: 'R4',
  rowLabel: 'Diesel',
  columnCode: 'C3',
  columnDefId: 33,
  columnHeader: 'Volume',
  unitSymbol: 'm³',
  dataType: 'Decimal',
  scale: 4,
  isCalculated: false,
  isReadOnly: false,
  value: '12.5',
};

afterEach(() => {
  cleanup();
  act(() => clearInspectedCell());
  fetchMock.mockClear();
  vi.unstubAllGlobals();
});

describe('інспектор документа (UI-25)', () => {
  it('за замовчуванням закритий: complementary немає (L2)', () => {
    render(<Harness />);

    expect(screen.queryByRole('complementary')).toBeNull();
    expect(location).toBe('');
  });

  it('«K issues» відкриває Issues, згруповані за таблицями, фокус на вкладці', async () => {
    render(<Harness />);

    const trigger = screen.getByRole('button', { name: /document\.issuesCount\.other \(count=2\)/ });
    trigger.focus();
    fireEvent.click(trigger);

    const aside = await screen.findByRole('complementary');
    expect(location).toBe('?panel=issues');
    await waitFor(() => expect(document.activeElement).toBe(within(aside).getByRole('tab', { selected: true })));

    // ✎ D-584: пункт — ЩО · ДЕ · ЧОМУ · «Go to»; помилка — першою; місце — таблиця, колонка й рядок.
    const items = aside.querySelectorAll<HTMLElement>('[data-issue-id]');
    expect(items).toHaveLength(2);
    expect(items[0]?.textContent).toContain('Fuel is over the cap');
    expect(items[0]?.querySelector('[data-issue-where]')?.textContent).toBe('Visible table 1 · C3 · R4');
    expect(items[0]?.querySelector('[data-issue-why]')?.textContent).toContain('inspector.issues.why.blocksSubmit');
    expect(items[0]?.querySelector('[data-issue-go]')).not.toBeNull();
    expect(items[1]?.getAttribute('data-severity')).toBe('Warning');
  });

  it('«Details» with the Messages tab already open: the focus goes to the tab again, and closing gives it back', async () => {
    render(<><button type="button">asker</button><Harness /></>);
    const asker = screen.getByRole('button', { name: 'asker' });
    const selected = (): HTMLElement => within(screen.getByRole('complementary')).getByRole('tab', { selected: true });
    asker.focus();
    act(() => requestStatusTab());
    await waitFor(() => expect(document.activeElement).toBe(selected()));

    asker.focus();
    act(() => requestStatusTab());
    expect(document.activeElement).toBe(selected());

    fireEvent.keyDown(selected(), { key: 'Escape' });
    await waitFor(() => expect(document.activeElement).toBe(asker));
  });

  it('клік по зауваженню передає адресу сторінці (перехід у клітинку)', async () => {
    const onSelect = vi.fn();
    render(<Harness entry="/documents/1?panel=issues" onSelect={onSelect} />);

    const item = (await screen.findByText('Hours exceed the period')).closest<HTMLElement>('[data-issue-id]');
    fireEvent.click(item?.querySelector<HTMLElement>('[data-issue-go]') as HTMLElement);

    expect(onSelect).toHaveBeenCalledWith(expect.objectContaining({ rowKey: 'R5', columnCode: 'C1', tableDefId: 1 }));
  });

  it('Esc закриває інспектор і повертає фокус тому, хто відкривав', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      render(<Harness />);
      const trigger = screen.getByRole('button', { name: /document\.issuesCount/ });
      trigger.focus();
      fireEvent.click(trigger);

      const aside = await screen.findByRole('complementary');
      fireEvent.keyDown(within(aside).getByRole('tab', { selected: true }), { key: 'Escape' });

      await waitFor(() => expect(screen.queryByRole('complementary')).toBeNull());
      act(() => {
        vi.runOnlyPendingTimers();
      });
      expect(document.activeElement).toBe(trigger);
      expect(location).toBe('');
    } finally {
      vi.useRealTimers();
    }
  });

  it('свіжа перевірка з зауваженнями відкриває Issues сама', async () => {
    const { rerender } = render(<Harness seq={0} />);
    expect(screen.queryByRole('complementary')).toBeNull();

    rerender(<Harness seq={1} />);

    expect(await screen.findByRole('complementary')).toBeTruthy();
    expect(location).toBe('?panel=issues');
  });

  it('CL-15: нейтральна кнопка Issues (не перевіряли / немає зауважень) читає токен dimmed, а не gray.6', () => {
    const { unmount } = render(<Harness messages={null} />);
    const idle = document.querySelector<HTMLElement>('[data-inspector-issues="none"]');
    expect(idle?.style.color).toBe('var(--mantine-color-dimmed)');
    unmount();

    render(<Harness messages={[]} />);
    const clean = document.querySelector<HTMLElement>('[data-inspector-issues="0"]');
    expect(clean?.style.color).toBe('var(--mantine-color-dimmed)');
  });

  it('CL-15: кнопка із зауваженнями лишає колір статусу (не dimmed)', () => {
    render(<Harness />);
    const button = document.querySelector<HTMLElement>('[data-inspector-issues="2"]');
    expect(button).not.toBeNull();
    expect(button?.style.color).toBe('');
  });

  it('N3-09: автовідкриття після перевірки не забирає фокус у того, хто працює (редактор комірки)', async () => {
    const { rerender } = render(<Harness seq={0} />);
    const working = screen.getByRole('button', { name: 'Validate' });
    working.focus();

    rerender(<Harness seq={1} />);
    await screen.findByRole('complementary');

    expect(document.activeElement).toBe(working);
  });

  it('не перевіряли — кнопка без числа і вкладка каже «не перевіряли», а не «немає зауважень»', async () => {
    render(<Harness entry="/documents/1?panel=issues" messages={null} />);

    // ✎ D-584: Issues прямо каже «ще не перевіряли» (а не «немає зауважень»).
    expect(await screen.findByText('⟦inspector.issues.notChecked⟧')).toBeTruthy();
    expect(screen.queryByText('⟦inspector.noIssuesTitle⟧')).toBeNull();
    expect(document.querySelector('[data-inspector-issues]')?.getAttribute('data-inspector-issues')).toBe('none');
  });

  it('History без комірки: журнал аркуша (правки й дії процесу), заголовок називає аркуш і період, «This cell» вимкнений', async () => {
    vi.stubGlobal('fetch', fetchMock);
    render(<Harness entry="/documents/1?panel=history" />);

    // Лінія: найновіші перші; причина - текстом, а не розміткою; правка - було → стало.
    const items = await screen.findAllByRole('listitem');
    expect(items).toHaveLength(2);
    expect(items[0]?.textContent).toContain('⟦workflow.eventAction.Reject⟧');
    expect(items[0]?.textContent).toContain('Correct <b>the</b> figures');
    expect(items[0]?.querySelector('b')).toBeNull();
    expect(items[0]?.textContent).toContain('land-owner');
    expect(items[1]?.textContent).toContain('M. Petrenko');
    expect(items[1]?.textContent).toContain('Fuel · Diesel · Volume');
    expect(items[1]?.textContent).toContain('10');
    expect(items[1]?.textContent).toContain('12.5');

    // Режим і область названі явно.
    const sheetRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeSheet⟧' }) as HTMLInputElement;
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    expect(sheetRadio.checked).toBe(true);
    expect(cellRadio.disabled).toBe(true);
    expect(screen.getByRole('radiogroup', { name: '⟦inspector.history.modeLabel⟧' })).toBeTruthy();
    expect(document.querySelector('[data-inspector-scope]')?.textContent).toContain('inspector.history.scopeSheet');
    expect(document.querySelector('[data-inspector-scope]')?.textContent).toContain('sheet=Sheet A');
    expect(screen.queryByText('⟦inspector.noCellTitle⟧')).toBeNull();

    const url = new URL(String(fetchMock.mock.calls.find(([input]) => String(input).includes('/activity'))?.[0]), 'http://localhost');
    expect(url.searchParams.get('periodKey')).toBe('202609');
    expect(url.searchParams.get('includeSystem')).toBe('false');
    expect(fetchMock.mock.calls.some(([input]) => String(input).includes('/audit/cells'))).toBe(false);
  });

  it('«This cell» довідникової колонки показує назви записів, а сирі id лишає лише в підказці (integ-issues-source-this-sheet AC-4)', async () => {
    vi.stubGlobal('fetch', async (input: RequestInfo | URL) => {
      if (!String(input).includes('/api/v1/audit/cells')) return fetchMock(input);

      return jsonResponse({
        items: [
          {
            changedAt: '2026-09-17T08:12:00Z', changedByUserId: 5, changedByDisplayName: 'M. Petrenko', columnDefId: 33, documentId: 1,
            isLateEdit: false, isOutOfWindow: false, periodKey: 202609, rowKey: 'R4', origin: 'UserEdit', columnDataType: 'Lookup',
            oldValue: '36', newValue: '37',
            oldValueLabelL10n: { values: { en: 'Gasoline' } }, newValueLabelL10n: { values: { en: 'Diesel' } },
          },
        ],
        nextCursor: null,
      });
    });
    render(<Harness entry="/documents/1?panel=history" />);
    await screen.findAllByRole('listitem');
    act(() => publishInspectedCell(Cell));
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    await waitFor(() => expect(cellRadio.disabled).toBe(false));
    fireEvent.click(cellRadio);

    await screen.findByText('M. Petrenko');
    const diff = document.querySelector('[data-inspector-history] .ecr-insp-diff');
    expect(diff?.textContent).toContain('Gasoline');
    expect(diff?.textContent).toContain('Diesel');
    expect(diff?.textContent).not.toMatch(/\b3[67]\b/);
    expect(diff?.querySelector('s')?.getAttribute('title')).toBe('36');
  });

  it('вибір комірки НЕ підміняє журнал: «This cell» вмикається, перемикання показує історію комірки, зняття вибору повертає журнал', async () => {
    vi.stubGlobal('fetch', fetchMock);
    render(<Harness entry="/documents/1?panel=history" />);
    await screen.findAllByRole('listitem');

    act(() => publishInspectedCell(Cell));

    // Вміст лишився журналом аркуша; перемикач лише став доступним.
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    await waitFor(() => expect(cellRadio.disabled).toBe(false));
    expect((screen.getByRole('radio', { name: '⟦inspector.history.modeSheet⟧' }) as HTMLInputElement).checked).toBe(true);
    expect(screen.getAllByRole('listitem')).toHaveLength(2);
    expect(fetchMock.mock.calls.some(([input]) => String(input).includes('/audit/cells'))).toBe(false);

    fireEvent.click(cellRadio);

    expect(await screen.findByText('M. Petrenko')).toBeTruthy();
    expect(screen.queryByText('Other period')).toBeNull();
    expect(document.querySelector('[data-inspector-scope]')?.textContent).toContain('inspector.history.scopeCell');
    expect(document.querySelector('[data-inspector-scope]')?.textContent).toContain('cell=Diesel · C3');
    expect(document.querySelector('[data-inspector-scope]')?.textContent).toContain('column=Volume');
    expect(screen.getByRole('complementary').textContent).toContain('Diesel · ');

    const url = String(fetchMock.mock.calls.find(([input]) => String(input).includes('/audit/cells'))?.[0]);
    expect(url).toContain('documentId=1');
    expect(url).toContain('rowKey=R4');
    expect(url).toContain('columnDefId=33');
    // AN-98: період іде в запит (відсів на сервері до сторінки), а не лишається на клієнті.
    expect(new URL(url, 'http://localhost').searchParams.get('periodKey')).toBe('202609');

    // Зняли вибір у режимі комірки: журнал аркуша, перемикач узгоджений і «This cell» знову вимкнений.
    act(() => clearInspectedCell());
    await waitFor(() => expect((screen.getByRole('radio', { name: '⟦inspector.history.modeSheet⟧' }) as HTMLInputElement).checked).toBe(true));
    expect((screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement).disabled).toBe(true);

    // ...і наступний вибір комірки режим сам НЕ вмикає.
    act(() => publishInspectedCell(Cell));
    expect((screen.getByRole('radio', { name: '⟦inspector.history.modeSheet⟧' }) as HTMLInputElement).checked).toBe(true);
  });

  it('журнал аркуша: системні зміни за прапорцем, «ще» дочитує за курсором, клік по правці веде в комірку', async () => {
    vi.stubGlobal('fetch', fetchMock);
    const open = vi.fn();
    render(<Harness entry="/documents/1?panel=history" onOpenCell={open} />);
    await screen.findAllByRole('listitem');

    fireEvent.click(screen.getByRole('button', { name: /Fuel · Diesel · Volume/ }));
    expect(open).toHaveBeenCalledWith({ sheetCode: 'A', tableCode: 'T1', rowKey: 'R4', columnCode: 'C3' });

    fireEvent.click(document.querySelector('[data-inspector-load-more]') as HTMLElement);
    await waitFor(() => expect(screen.getAllByRole('listitem')).toHaveLength(3));
    expect(document.querySelector('[data-inspector-load-more]')).toBeNull();
    expect(
      fetchMock.mock.calls.some(([input]) => String(input).includes('cursor=NEXT')),
    ).toBe(true);

    fireEvent.click(document.querySelector('[data-inspector-include-system] input') ?? screen.getByRole('checkbox'));
    await waitFor(() => expect(
      fetchMock.mock.calls.some(([input]) => String(input).includes('includeSystem=true')),
    ).toBe(true));
    expect(await screen.findByText('⟦audit.systemAuthor⟧')).toBeTruthy();
  });

  it('Q-17: історія з періоду-власника (сервер прочитав якір) показується з приміткою, а не «історії немає»', async () => {
    // Дефект 12.11 (doc 96, T3_00): правку не-місячної колонки з жовтня PATCH пише в якір 202601, і сервер віддає
    // історію саме з нього. До фіксу клієнт відсіював усе, що не 202609, і писав «No history».
    const owner = vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/api/v1/audit/cells')) {
        return jsonResponse({
          items: [
            {
              changedAt: '2026-10-12T08:12:00Z', changedByUserId: 5, changedByDisplayName: 'Anchor editor', columnDefId: 33,
              documentId: 1, isLateEdit: false, isOutOfWindow: false, newValue: '7', oldValue: '4582', origin: 'UserEdit',
              periodKey: 202601, rowKey: 'R4',
            },
          ],
          nextCursor: null,
        });
      }

      return fetchMock(input);
    });
    vi.stubGlobal('fetch', owner);
    // A project of quarters: the owner period is a quarter, not January.
    render(
      <DocumentPeriodContext.Provider value={{ periodKey: 202609, kind: 'Quarterly', start: null, end: null }}>
        <Harness entry="/documents/1?panel=history" />
      </DocumentPeriodContext.Provider>,
    );
    act(() => publishInspectedCell(Cell));
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    await waitFor(() => expect(cellRadio.disabled).toBe(false));
    fireEvent.click(cellRadio);

    expect(await screen.findByText('Anchor editor')).toBeTruthy();
    expect(screen.queryByText('⟦inspector.noHistoryTitle⟧')).toBeNull();
    const note = document.querySelector('[data-inspector-owner-period]');
    expect(note?.getAttribute('data-inspector-owner-period')).toBe('202601');
    expect(note?.textContent).toContain('inspector.history.ownerPeriodNote');
    expect(note?.textContent).toContain('periods.quarterOf (quarter=1, year=2026)');
    // Примітка — поза списком змін: у `role="list"` лише `listitem`.
    expect(note?.closest('[role="list"]')).toBeNull();
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
  });

  it('B178: місячна колонка (ownerPeriodKey задано) — історія з її місяця БЕЗ примітки «спільне для всіх місяців»', async () => {
    // UI-прохід на live doc 96: Land_RunningHoursMonthly_M09 у «This cell» казала «Changed in September 2026 — the value
    // is shared by all months of the year». Примітка — лише для немісячного значення якоря року (L7c, тест вище).
    const monthly = vi.fn(async (input: RequestInfo | URL) => {
      if (String(input).includes('/api/v1/audit/cells')) {
        return jsonResponse({
          items: [
            {
              changedAt: '2026-10-12T08:12:00Z', changedByUserId: 5, changedByDisplayName: 'Month editor', columnDefId: 33,
              documentId: 1, isLateEdit: false, isOutOfWindow: false, newValue: '720', oldValue: '700', origin: 'UserEdit',
              // ⚠ Місяць колонки ≠ відкритий період (обв'язка дивиться 202609): інакше примітки не було б і без фіксу.
              periodKey: 202603, rowKey: 'R4',
            },
          ],
          nextCursor: null,
        });
      }

      return fetchMock(input);
    });
    vi.stubGlobal('fetch', monthly);
    render(<Harness entry="/documents/1?panel=history" />);
    act(() => publishInspectedCell({ ...Cell, ownerPeriodKey: 202603 }));
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    await waitFor(() => expect(cellRadio.disabled).toBe(false));
    fireEvent.click(cellRadio);

    // Зміна місяця показана (не «історії немає»), але без примітки про спільне значення року.
    expect(await screen.findByText('Month editor')).toBeTruthy();
    expect(screen.queryByText('⟦inspector.noHistoryTitle⟧')).toBeNull();
    expect(screen.getAllByRole('listitem')).toHaveLength(1);
    expect(document.querySelector('[data-inspector-owner-period]')).toBeNull();
    expect(document.body.textContent).not.toContain('inspector.history.ownerPeriodNote');
  });

  it('F183L1: the history of a cell says that some entries may be missing, also when it lists none', async () => {
    const inDoubt = vi.fn(async (input: RequestInfo | URL) =>
      String(input).includes('/api/v1/audit/cells')
        ? jsonResponse({ items: [], nextCursor: null, totalCount: 0, mayMissEntries: true })
        : fetchMock(input));
    vi.stubGlobal('fetch', inDoubt);
    render(<Harness entry="/documents/1?panel=history" />);
    act(() => publishInspectedCell(Cell));
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    await waitFor(() => expect(cellRadio.disabled).toBe(false));
    fireEvent.click(cellRadio);

    expect(await screen.findByText('⟦inspector.history.mayMissEntries⟧')).toBeTruthy();
  });

  it('Q-17: зміни з періоду перегляду — без примітки про власника', async () => {
    vi.stubGlobal('fetch', fetchMock);
    render(<Harness entry="/documents/1?panel=history" />);
    act(() => publishInspectedCell(Cell));
    const cellRadio = screen.getByRole('radio', { name: '⟦inspector.history.modeCell⟧' }) as HTMLInputElement;
    await waitFor(() => expect(cellRadio.disabled).toBe(false));
    fireEvent.click(cellRadio);

    expect(await screen.findByText('M. Petrenko')).toBeTruthy();
    expect(document.querySelector('[data-inspector-owner-period]')).toBeNull();
  });

  it('N3-02: зміна документа скидає комірку під курсором', () => {
    vi.stubGlobal('fetch', fetchMock);
    const { rerender } = render(<Harness documentId={1} />);
    act(() => publishInspectedCell(Cell));
    expect(inspectedCell()).not.toBeNull();

    rerender(<Harness documentId={2} />);

    expect(inspectedCell()).toBeNull();
  });

  it('комірка іншого документа/періоду не показується', async () => {
    render(<Harness entry="/documents/1?panel=info" />);
    act(() => publishInspectedCell({ ...Cell, periodKey: 202608 }));

    expect(await screen.findByText('⟦inspector.noCellTitle⟧')).toBeTruthy();
  });
});

describe('Scope: роль бачить один аркуш', () => {
  it('⛔ прихований аркуш: ні тексту, ні назви, ні лічильника; Info таблиці — числа Issues', async () => {
    vi.stubGlobal('fetch', fetchMock);
    render(<Harness entry="/documents/1?panel=issues" />);

    const aside = await screen.findByRole('complementary');
    expect(aside.textContent).not.toContain('Secret sheet finding');
    expect(aside.textContent).not.toContain('SECRET');
    expect(aside.textContent).not.toContain('HIDDEN');
    // Лічильник рахує лише видиме: 2, не 3.
    expect(screen.getByRole('button', { name: /document\.issuesCount\.other \(count=2\)/ })).toBeTruthy();
    expect(within(aside).getByRole('tab', { name: /inspector\.tabIssues/ }).textContent).toContain('2');

    act(() => publishInspectedCell(Cell));
    fireEvent.click(within(aside).getByRole('tab', { name: /inspector\.tabInfo/ }));

    // F361: числа таблиці — ті самі, що в Issues поруч (1 і 1); лічильники прихованої таблиці (7/3) не протікають.
    expect(await screen.findByText('⟦inspector.info.tableIssuesValue (errors=1, warnings=1)⟧')).toBeTruthy();
    expect(screen.getByRole('complementary').textContent).not.toMatch(/errors=7|warnings=3/);
  });
});

// ✎ DOCUX (живий прохід 27.11): Info казав «Stored value 37» (id запису довідника) і «Cell p1-T3_00-0018 · Land_TypeFuel», а
// комірка — «Diesel», рядок формули — «row 18». Тепер Info — той самий показ і підпис рядка; технічне — останнім рядком.
describe('Info: довідникова комірка й технічна адреса', () => {
  it('«Diesel (id 37)», рядок — «Row 18»; ключ рядка й код колонки — лише в «Technical address» (моно)', async () => {
    vi.stubGlobal('fetch', fetchMock);
    render(<Harness entry="/documents/1?panel=info" />);
    const aside = await screen.findByRole('complementary');

    act(() =>
      publishInspectedCell({
        ...Cell,
        rowKey: 'p1-T3_00-0018',
        rowLabel: 'row 18',
        columnCode: 'Land_TypeFuel',
        columnHeader: 'Type of fuel',
        unitSymbol: null,
        dataType: 'Lookup',
        scale: null,
        value: '37',
        valueLabel: 'Diesel',
      }),
    );

    const info = await within(aside).findByText('⟦inspector.info.valueWithId (label=Diesel, id=37)⟧');
    expect(info).toBeTruthy();
    expect(within(aside).getByText('Row 18')).toBeTruthy();
    expect(within(aside).getByText('p1-T3_00-0018 · Land_TypeFuel')).toBeTruthy();
    expect(within(aside).queryByText('⟦inspector.info.cell⟧')).toBeNull();
    // Чип адреси — той самий підпис рядка, що в рядку формули, без технічного ключа.
    const chip = aside.querySelector('[data-inspector-address]');
    expect(chip?.textContent).toContain('Row 18 · ');
    expect(chip?.textContent).not.toContain('p1-T3_00-0018');
  });
});
