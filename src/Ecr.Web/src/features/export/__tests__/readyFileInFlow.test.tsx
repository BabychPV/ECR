import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { act, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { notifications } from '@mantine/notifications';
import { CalcResultsExport } from '@/features/calcResults/CalcResultsExport';
import type { ExportFormat } from '@/features/export/exportFormat';
import { ExportButton } from '@/features/export/ExportButton';
import { renderWithQuery } from '@/test/render';

/** A tester's finding: the notice «Download…» lay over the title and the buttons of the page and took their clicks until it was closed. */
vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn(), hide: vi.fn() } }));

beforeEach(() => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const job = String(input).includes('/jobs/');
    const body = job ? { jobId: 'job-1', state: 'Succeeded', percent: 100, message: 'key-1', error: null } : { jobId: 'job-1' };

    return new Response(JSON.stringify(body), { status: job ? 200 : 202, headers: { 'Content-Type': 'application/json' } });
  }));
});
afterEach(() => {
  vi.unstubAllGlobals();
  vi.mocked(notifications.show).mockClear();
});

const pinned = (): unknown[] => vi.mocked(notifications.show).mock.calls.filter(([notice]) => notice.autoClose === false);

it('a document: the finished workbook is a link in the page, not a notice over it, and it can be closed', async () => {
  const startRef: { current: ((format: ExportFormat) => void) | null } = { current: null };
  renderWithQuery(<ExportButton documentId={5} periodKey={202603} language="en" withTrigger={false} startRef={startRef} />);
  act(() => startRef.current?.('csv'));

  const link = await screen.findByRole('link', { name: '⟦document.exportReadyCsv⟧' });
  expect(link.getAttribute('href')).toBe('/api/v1/documents/5/export/key-1');
  expect(pinned()).toEqual([]);

  await userEvent.setup().click(screen.getByRole('button'));
  expect(screen.queryByRole('link')).toBeNull();
});

it('calculation results: the same', async () => {
  const props = { onClose: () => undefined, documentId: 6, documentKey: 'D-6', year: 2026, filters: {} as never, filtered: false };
  renderWithQuery(<CalcResultsExport opened {...props} />);
  await userEvent.setup().click(await screen.findByTestId('cr-export-go'));

  await waitFor(() => expect(screen.getByText('⟦calcResults.exportReady⟧').closest('a')?.getAttribute('href')).toContain('key-1'));
  expect(pinned()).toEqual([]);
});
