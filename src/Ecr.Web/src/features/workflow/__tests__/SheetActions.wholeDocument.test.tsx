import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import type { JSX } from 'react';
import { useSheetActions } from '../SheetActions';
import { testTheme } from '@/test/render';

/**
 * b29 (P-1202-RECALC-FULL-DOC, AC-2): "Recalculate whole document" — an action model item only with the right
 * `Calculation.Recalculate`; sends `sheetDefId: null` (the whole document, one task in dependency order), and the approved
 * sheets that the server skipped are shown as a list with links.
 *
 * Mutation proofs (local): (1) send `sheetDefId: at.sheetDefId` — red "sends null"; (2) remove the right condition —
 * red "no item without the right"; (3) do not show `RecalcSkippedList` — red "skipped list".
 */
const posted: unknown[] = [];

function mockServer(permissions: string[], outcome: unknown): void {
  posted.length = 0;
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown): Response =>
        new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
      if (url.includes('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 9,
          userName: 'tester',
        });
      }
      if (url.endsWith('/api/v1/documents/1/recalculate') && init?.method === 'POST') {
        posted.push(JSON.parse(String(init.body)));
        return json(outcome);
      }
      return json({});
    }),
  );
}

function Harness(): JSX.Element {
  const actions = useSheetActions({ documentId: 1, sheetDefId: 2, periodKey: 202401, state: 'Draft' });
  const whole = actions.recalculate?.runWholeDocument ?? null;
  return (
    <>
      {whole !== null && (
        <button type="button" onClick={whole}>
          whole-document
        </button>
      )}
      <span data-testid="ready">{actions.recalculate === null ? 'no-recalc' : 'recalc'}</span>
      {actions.dialogs}
    </>
  );
}

function renderHarness(): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <Harness />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const approvedSheet = {
  documentId: 1,
  documentCode: 'DOC-1',
  documentName: null,
  sheetDefId: 7,
  sheetCode: 'LAND',
  sheetName: { en: 'Land' },
  sheetDisplayName: null,
  sheetCopyId: null,
  periodKey: 202401,
};

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetActions: Recalculate whole document', () => {
  it('з правом Calculation.Recalculate шле sheetDefId: null (увесь документ)', async () => {
    mockServer(['Document.View', 'Calculation.Recalculate'], { jobId: 'job-1', skipped: [], skippedTruncated: false });
    renderHarness();

    await userEvent.click(await screen.findByRole('button', { name: 'whole-document' }));

    await waitFor(() => expect(posted).toHaveLength(1));
    expect(posted[0]).toEqual({ periodKey: 202401, sheetDefId: null, full: false });
  });

  it('без права Calculation.Recalculate пункту немає (лише перерахунок аркуша)', async () => {
    mockServer(['Document.View'], { jobId: 'job-1' });
    renderHarness();

    await waitFor(() => expect(screen.getByTestId('ready').textContent).toBe('recalc'));
    expect(screen.queryByRole('button', { name: 'whole-document' })).toBeNull();
  });

  it('затверджені аркуші, пропущені сервером, — перелік із посиланням на аркуш', async () => {
    mockServer(['Document.View', 'Calculation.Recalculate'], {
      jobId: 'job-2',
      skipped: [approvedSheet],
      skippedTruncated: false,
    });
    renderHarness();

    await userEvent.click(await screen.findByRole('button', { name: 'whole-document' }));

    // ⚠ The list is a native `<details>` (collapsed): the links are in the document, but outside the accessibility tree until expanded.
    const links = await screen.findAllByRole('link', { name: /DOC-1 · (Land|LAND) · 202401/, hidden: true }, { timeout: 5000 });
    expect(links[0]?.getAttribute('href')).toBe('/documents/1?periodKey=202401&focusMonth=1&sheet=LAND');
  });
});
