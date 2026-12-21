import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { CalcSubjectPanel } from '@/features/calcSubjects/CalcSubjectPanel';
import type { CalcSubject } from '@/features/calcSubjects/api';
import { JobTrackerProvider } from '@/features/calcSubjects/jobTracker';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-window (stage 4, §7.6): «Return to work» on an approved month of the stream — only with the right
 * `Calculation.ReopenSubjectPeriod`; a dialog with a REQUIRED reason; a server refusal (project window closed) stays in
 * the dialog. Texts come from the real en catalog.
 *
 * ⛔ Mutations (local): in `CalcSubjectPanel` remove `canReopen` from the button condition — red «no right, no button»; in
 * `ReopenPeriodDialog` send `reason` without `trim()` — red «reason is required…».
 */

configure({ asyncUtilTimeout: 30_000 });

const Catalog: Record<string, string> = {};
for (const row of readSeedEnCatalog().matchAll(/\(N'([^']+)',\s*N'[a-z]{2}',\s*N'((?:[^']|'')*)'/g)) {
  Catalog[row[1] ?? ''] = (row[2] ?? '').replace(/''/g, "'");
}

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json' },
  });
}

const Subject = {
  id: 7, code: 'TEST_STREAM_A', name: 'Test stream A', methodologyId: 3, methodologyCode: 'TEST_METHOD', dataSourceCode: 'TEST_SRC',
  grain: 'Event', isActive: true,
} as CalcSubject;

const Open = { periodKey: 209703, status: 'Open', lastRunId: 41, sourceRows: 2, resultRows: 4, calculatedAt: '2097-04-02T08:00:00Z', approvedAt: null, compositionChanged: false };
const Approved = { ...Open, periodKey: 209702, status: 'Approved', lastRunId: 40, approvedAt: '2097-03-05T08:00:00Z' };

function serve(options: { readonly refuse?: boolean } = {}): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split('?')[0] ?? '';
      const method = String(init?.method ?? 'GET');
      const body = init?.body === undefined || init.body === null ? null : (JSON.parse(String(init.body)) as unknown);

      if (path.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
      if (method !== 'GET') sent.push({ method, path, body });

      if (path.endsWith('/periods/209702/reopen')) {
        return options.refuse === true
          ? json(
              {
                status: 409, errorCode: 'ECR-CALC-0409', messageKey: 'err.ECR-CALC-0409.calcSubjectReopenOutsideWindow',
                title: 'refused', code: 'TEST_STREAM_A', periodKey: '209702', projectCode: 'KSH_2097',
              },
              409,
            )
          : json({ ...Approved, status: 'Open', approvedAt: null });
      }
      if (path.endsWith('/calc-subjects/7/periods')) return json([Open, Approved]);
      if (path.includes('/results')) return json({ items: [], truncated: false });
      return json(null);
    }),
  );
  return sent;
}

async function show(canReopen: boolean): Promise<void> {
  await loadCatalog('en', 'private');
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <JobTrackerProvider>
            <CalcSubjectPanel subject={Subject} canRun canApprove canReopen={canReopen} reportDatasetsPath="/admin/report-datasets" />
          </JobTrackerProvider>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('flaring-approve-209702');
}

async function open(): Promise<HTMLElement> {
  fireEvent.click(screen.getByTestId('flaring-reopen-209702'));
  return screen.findByRole('dialog', { name: /^Return .* of Test stream A to work\?$/ });
}

const primary = (dialog: HTMLElement): HTMLButtonElement =>
  within(dialog).getByRole('button', { name: 'Return to work' }) as HTMLButtonElement;

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('повернення погодженого місяця потоку в роботу', () => {
  it('кнопка — лише на погодженому місяці й лише з правом', async () => {
    serve();
    await show(true);

    expect(screen.getByTestId('flaring-reopen-209702').textContent).toBe('Return to work');
    expect(screen.queryByTestId('flaring-reopen-209703')).toBeNull();
  });

  it('значок стану погодженого місяця поруч із «Return to work» не стискається (було обрізано до «APP…»)', async () => {
    serve();
    await show(true);

    // ⛔ Mutation: remove `width: max-content` from the state badge in `CalcSubjectPanel` — red.
    const badge = screen.getByTestId('flaring-status-209702');
    expect(badge.textContent).toBe('Approved');
    expect(badge.style.width).toBe('max-content');
    expect(badge.style.flexShrink).toBe('0');
  });

  it('без права кнопки немає', async () => {
    serve();
    await show(false);

    expect(screen.queryByTestId('flaring-reopen-209702')).toBeNull();
  });

  it('причина обов\'язкова; підтвердження шле обрізану причину', async () => {
    const sent = serve();
    await show(true);
    const dialog = await open();

    expect(primary(dialog).disabled).toBe(true);
    fireEvent.click(primary(dialog));
    expect(sent).toEqual([]);

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: '  PI data fixed  ' } });
    await waitFor(() => expect(primary(dialog).disabled).toBe(false));
    fireEvent.click(primary(dialog));

    await waitFor(() => expect(sent.length).toBe(1));
    expect(sent[0]).toEqual({
      method: 'POST', path: '/api/v1/calc-subjects/7/periods/209702/reopen', body: { reason: 'PI data fixed' },
    });
  });

  it('відмова сервера (вікно проєкту закрите) лишається в діалозі з текстом каталогу', async () => {
    serve({ refuse: true });
    await show(true);
    const dialog = await open();

    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Reason' }), { target: { value: 'PI data fixed' } });
    await waitFor(() => expect(primary(dialog).disabled).toBe(false));
    fireEvent.click(primary(dialog));

    await waitFor(() =>
      expect(dialog.textContent).toContain(
        'Month 209702 of calculation TEST_STREAM_A belongs to project KSH_2097, and the window of that project is closed. Extend the project window first.',
      ),
    );
  });
});
