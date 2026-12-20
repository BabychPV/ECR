import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { notifications } from '@mantine/notifications';
import { ExportButton } from '../ExportButton';
import { testTheme } from '@/test/render';

/**
 * Export layout in the document action panel (`U-15`, `U-25`).
 *
 * ⚠ jsdom does not measure widths, so this checks the STRUCTURE that determines
 * the width: that the button row gets no new element from the export state, and
 * that both button labels are always in the DOM (width = the longer of the two).
 * This suite does not replace a visual check at 1280 px.
 */

vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }));

/** Job state returned by polling; changes in the middle of a test. */
let jobState: 'Running' | 'Succeeded' = 'Running';

function mockServer(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/export') && !url.includes('/jobs/')) {
        return new Response(JSON.stringify({ jobId: 'job-9' }), {
          status: 202,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/jobs/job-9')) {
        return new Response(
          JSON.stringify({
            jobId: 'job-9',
            state: jobState,
            percent: jobState === 'Succeeded' ? 100 : 40,
            message: jobState === 'Succeeded' ? 'export-key-9' : null,
            error: null,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(): HTMLElement {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  const { container } = render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ExportButton documentId={1} periodKey={202601} language="en" />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return container;
}

/**
 * «Fingerprint» of what the export puts in the button row: tags of the direct children
 * of the root. A direct child of the row is what takes space in it — a new element
 * here is exactly what overflowed the row in `U-25`.
 */
function rowFootprint(container: HTMLElement): string[] {
  return [...container.children].flatMap((root) => [
    root.tagName,
    ...[...root.children].map((child) => child.tagName),
  ]);
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(notifications.show).mockClear();
  jobState = 'Running';
});

describe('U-15 · формат і кнопка експорту — одна одиниця', () => {
  it('перемикач формату стоїть В ОДНІЙ групі з кнопкою «Export», і кнопка — перша', () => {
    mockServer();
    show();

    const unit = screen.getByRole('group', { name: '⟦document.export⟧' });

    // ⛔ Both inside the group: a switch outside it again stands «on its own»
    // next to the import, and the grouping is not visible by anything.
    const button = within(unit).getByRole('button', { name: '⟦document.export⟧' });
    const formats = within(unit).getByRole('radiogroup', { name: '⟦document.exportFormat⟧' });

    // ⛔ The order is half of the fix: next to «Import from Excel» the
    // word «Export» must appear, not a bare list of formats. The switch
    // BEFORE the button is exactly the layout from the screenshot `admin-20-document.png`.
    expect(button.compareDocumentPosition(formats) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });
});

describe('U-25 · стан експорту не змінює рядка кнопок', () => {
  it('ні задача в роботі, ні готовий файл не додають елемента в рядок', async () => {
    mockServer();
    const container = show();

    const idle = rowFootprint(container);

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: '⟦document.export⟧' }));

    await waitFor(() =>
      expect(screen.getByRole('button').getAttribute('data-export-state')).toBe('running'),
    );
    expect(rowFootprint(container)).toEqual(idle);

    jobState = 'Succeeded';

    // ⛔ The finished file arrives as a toast (`notifications.show`), not as a
    // link in the row: a link in the row was the element that
    // pushed «Delete document» onto the second row.
    await waitFor(() => expect(notifications.show).toHaveBeenCalled(), { timeout: 10_000 });

    expect(rowFootprint(container)).toEqual(idle);
    expect(screen.queryByRole('link')).toBeNull();
  }, 20_000);

  it('кнопка в роботі зберігає видимий підпис, а «Building...» чує читалка; у спокої зайвого підпису немає', async () => {
    mockServer();
    show();

    // ✎ 2026-10-06: at rest the button does NOT reserve room for «Building...» — exactly
    // this reserve made it wider than its neighbours (the person's screenshot). The mutation «bring back the
    // hidden second label» is red here.
    expect(screen.getByRole('button').textContent).toBe('⟦document.export⟧');

    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: '⟦document.export⟧' }));

    const button = screen.getByRole('button');
    await waitFor(() => expect(button.getAttribute('data-export-state')).toBe('running'));

    // ⛔ Mantine's `loading` hides the label and leaves only the spinner — «Export» in
    // progress became a nameless circle. `data-loading` must not be present here.
    expect(button.hasAttribute('data-loading')).toBe(false);

    const running = within(button).getByTestId('export-running-label');
    expect(running.textContent).toContain('⟦document.exportBuilding⟧');
    expect(running.getAttribute('aria-hidden')).toBe('false');

    // ⛔ The visible label is the same as at rest, so the button width between
    // states does not jump (`U-25`), and the work is shown by the strip (`exportButton.css`).
    expect(button.textContent).toContain('⟦document.export⟧');
  });
});
