import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useEffect, type JSX } from 'react';
import { act, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation, useNavigate, type NavigateFunction } from 'react-router-dom';
import type { DocumentTableDto } from '@/api/types';
import { isFullToggleKey, SheetWorkspace, shouldExitOnEscape } from '../SheetWorkspace';

/**
 * ui-sheet-focus: collapsing the tables panel (A) and the "full screen" mode (B).
 */
vi.mock('@/features/grid/DocumentGrid', () => ({
  DocumentGrid: ({ tableInstanceId }: { tableInstanceId: number }): JSX.Element => (
    <input data-testid={`grid-${String(tableInstanceId)}`} defaultValue="x" />
  ),
}));

vi.mock('@/features/documents/api', () => ({ useTableStatus: () => ({ data: [] }) }));

// ⚠ Polling the change marker (setInterval 30 s) would spin endlessly under `vi.runAllTimers()`; it is verified by
// `liveRefresh/__tests__`, here only the panel and full screen.
const chains = vi.hoisted(() => ({ begun: 0 }));
vi.mock('@/features/grid/liveRefresh/useSheetChanges', () => ({
  useSheetChanges: () => {
    useEffect(() => void (chains.begun += 1), []);
    return {
      change: null,
      statusChange: null,
      stopped: false,
      clear: () => undefined,
      rebase: () => Promise.resolve(),
    };
  },
}));

function table(ordinal: number): DocumentTableDto {
  return {
    allowsDynamicRows: false,
    copyOrdinal: 1,
    isCopyable: false,
    maxDynamicRows: null,
    sheetCode: 'S1',
    sheetDefId: 1,
    sheetNameL10n: { values: { en: 'Sheet' } },
    sheetOrdinal: 1,
    tableCode: `T${String(ordinal)}`,
    tableDefId: ordinal,
    tableInstanceId: 100 + ordinal,
    tableNameL10n: { values: { en: `Table ${String(ordinal)}` } },
    tableOrdinal: ordinal,
  };
}

const One = [table(1)];
const Three = [table(1), table(2), table(3)];

let search = '';
let go: NavigateFunction;
function Probe(): null {
  search = useLocation().search;
  go = useNavigate();
  return null;
}

function show(tables: DocumentTableDto[], entry = '/documents/1?periodKey=202610'): void {
  render(
    <MantineProvider>
      {/* LIVE-REFRESH: "Refresh" and the sheet change marker work through the query cache. */}
      <QueryClientProvider client={new QueryClient()}>
        <MemoryRouter initialEntries={[entry]}>
          <SheetWorkspace documentId={1} periodKey={202610} readOnly={false} tables={tables} />
          <Probe />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** A "browser-like" observer: the only slot is visible (jsdom has no layout). */
class VisibleObserver {
  private readonly targets = new Set<Element>();

  constructor(private readonly callback: IntersectionObserverCallback) {}

  observe(target: Element): void {
    this.targets.add(target);
    setTimeout(() => {
      if (!this.targets.has(target)) return;
      this.callback(
        [{ target, isIntersecting: true } as unknown as IntersectionObserverEntry],
        this as unknown as IntersectionObserver,
      );
    }, 0);
  }

  unobserve(target: Element): void {
    this.targets.delete(target);
  }

  disconnect(): void {
    this.targets.clear();
  }

  takeRecords(): IntersectionObserverEntry[] {
    return [];
  }
}

beforeEach(() => {
  window.localStorage.clear();
  vi.stubGlobal('IntersectionObserver', VisibleObserver);
});

afterEach(() => {
  // Also after a case that failed: with its timers left behind the next one waits forever.
  vi.useRealTimers();
  window.localStorage.clear();
  document.querySelectorAll('revogr-edit').forEach((node) => node.remove());
});

it('all tables and back: the poll goes on, it does not begin anew (a change since its last marker would be lost)', async () => {
  chains.begun = 0;
  show(Three);
  // The month of the page and the month of a table of source events.
  await vi.waitFor(() => expect(chains.begun).toBe(2), { timeout: 10_000 });

  for (const view of ['&view=all', '']) {
    await act(async () => void (await go(`/documents/1?periodKey=202610${view}`)));
    expect(screen.queryByTestId('table-navigator') === null, 'the layout is the other one').toBe(view !== '');
    expect(screen.getByTestId('sheet-live-host')).toBeTruthy();
  }
  expect(chains.begun).toBe(2);
});

describe('панель таблиць: згортання', () => {
  it('одна таблиця і вибору немає — згорнуто, є смужка з кількістю', () => {
    show(One);

    expect(screen.getByTestId('table-navigator').hidden).toBe(true);
    expect(screen.getByTestId('table-navigator-rail-count').textContent).toBe('1');
    expect(screen.getByTestId('table-navigator-rail-btn').getAttribute('aria-expanded')).toBe('false');
  });

  it('кілька таблиць — розгорнуто, у шапці є «Сховати»', async () => {
    show(Three);

    expect(screen.getByTestId('table-navigator').hidden).toBe(false);
    expect(screen.queryByTestId('table-navigator-rail')).toBeNull();
    expect(await screen.findByTestId('table-navigator-hide')).toBeTruthy();
  });

  it('явний вибір сильніший за дефолт «одна таблиця»', () => {
    window.localStorage.setItem('ecr.tableNavigator.hidden', '0');
    show(One);

    expect(screen.getByTestId('table-navigator').hidden).toBe(false);
  });

  it('«Сховати» → смужка, вибір пам’ятається, фокус на кнопці смужки; розгорнути — назад', async () => {
    show(Three);
    // The panel is loaded with the first case that shows it; with the timers stopped it would never come.
    await screen.findByTestId('table-navigator-hide');
    vi.useFakeTimers();

    fireEvent.click(screen.getByTestId('table-navigator-hide'));
    act(() => {
      vi.runAllTimers();
    });
    expect(screen.getByTestId('table-navigator').hidden).toBe(true);
    expect(window.localStorage.getItem('ecr.tableNavigator.hidden')).toBe('1');
    expect(document.activeElement).toBe(screen.getByTestId('table-navigator-rail-btn'));

    fireEvent.click(screen.getByTestId('table-navigator-rail-btn'));
    act(() => {
      vi.runAllTimers();
    });
    expect(screen.getByTestId('table-navigator').hidden).toBe(false);
    expect(window.localStorage.getItem('ecr.tableNavigator.hidden')).toBe('0');
    expect(document.activeElement).toBe(screen.getByTestId('table-navigator-hide'));
  });
});

describe('таблиця на весь екран', () => {
  it('кнопка входить і виходить, стан у адресі (&full=1)', () => {
    show(Three);

    const button = screen.getByTestId('sheet-full-toggle');
    expect(button.getAttribute('data-full')).toBe('false');

    fireEvent.click(button);
    expect(new URLSearchParams(search).get('full')).toBe('1');
    expect(screen.getByRole('region', { name: 'Table 1' })).toBeTruthy();
    expect(screen.getByTestId('table-navigator').hidden).toBe(true);
    expect(document.body.hasAttribute('data-sheet-full')).toBe(true);

    fireEvent.click(screen.getByTestId('sheet-full-toggle'));
    expect(new URLSearchParams(search).get('full')).toBeNull();
    expect(screen.queryByRole('region')).toBeNull();
    expect(document.body.hasAttribute('data-sheet-full')).toBe(false);
  });

  it('посилання з full=1 одразу відкриває повний екран, сітка та сама (не перемонтована)', async () => {
    show(Three, '/documents/1?periodKey=202610&full=1');

    expect(screen.getByRole('region', { name: 'Table 1' })).toBeTruthy();
    expect(await screen.findByTestId('grid-101')).toBeTruthy();
  });

  it('Ctrl+Shift+Enter вмикає, Esc вимикає і повертає фокус на кнопку', () => {
    vi.useFakeTimers();
    show(Three);

    act(() => {
      document.body.dispatchEvent(
        new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true }),
      );
    });
    expect(new URLSearchParams(search).get('full')).toBe('1');

    act(() => {
      document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
      vi.runAllTimers();
    });
    expect(new URLSearchParams(search).get('full')).toBeNull();
    expect(document.activeElement).toBe(screen.getByTestId('sheet-full-toggle'));
  });

  it('клік, що прийшов ДО перемальовки після виходу, знову вмикає режим (а не вимикає вдруге)', () => {
    // ⛔ An e2e flake sheetFocus.spec.ts:121 (run 41186933182): the address is already without `full=1`, but the render
    // (react-router transition, `startTransition`) is not yet committed - the button shows "Exit full screen".
    // The click took its decision from the STALE `full` and "turned off" the already disabled mode a second time. Here both
    // events are in one `act`: React does not repaint between them, as in a slow transition on CI.
    show(Three, '/documents/1?periodKey=202610&full=1');
    const button = screen.getByTestId('sheet-full-toggle');

    act(() => {
      document.body.dispatchEvent(
        new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, shiftKey: true, bubbles: true, cancelable: true }),
      );
      expect(button.getAttribute('data-full')).toBe('true');
      button.click();
    });

    expect(new URLSearchParams(search).get('full')).toBe('1');
    expect(screen.getByTestId('sheet-full-toggle').getAttribute('data-full')).toBe('true');
  });

  it('Esc у редакторі комірки НЕ виходить з повного екрана і не перехоплюється', async () => {
    show(Three, '/documents/1?periodKey=202610&full=1');

    // The RevoGrid editor in the DOM: Esc belongs to it (cancel the edit).
    document.body.appendChild(document.createElement('revogr-edit'));
    const event = new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true });
    const grid = await screen.findByTestId('grid-101');
    act(() => {
      grid.dispatchEvent(event);
    });

    expect(new URLSearchParams(search).get('full')).toBe('1');
    expect(event.defaultPrevented).toBe(false);
  });

  it('shouldExitOnEscape: поле вводу і відкритий діалог мають власний Esc', () => {
    const escape = (): KeyboardEvent => new KeyboardEvent('keydown', { key: 'Escape', cancelable: true });
    expect(shouldExitOnEscape(escape())).toBe(true);

    const dialog = document.createElement('div');
    dialog.setAttribute('role', 'dialog');
    document.body.appendChild(dialog);
    expect(shouldExitOnEscape(escape())).toBe(false);
    dialog.remove();

    expect(shouldExitOnEscape(new KeyboardEvent('keydown', { key: 'Enter' }))).toBe(false);
  });

  it('isFullToggleKey: лише Ctrl/Cmd+Shift+Enter', () => {
    expect(isFullToggleKey(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true, shiftKey: true }))).toBe(true);
    expect(isFullToggleKey(new KeyboardEvent('keydown', { key: 'Enter', ctrlKey: true }))).toBe(false);
    expect(isFullToggleKey(new KeyboardEvent('keydown', { key: 'Enter', shiftKey: true }))).toBe(false);
  });
});
