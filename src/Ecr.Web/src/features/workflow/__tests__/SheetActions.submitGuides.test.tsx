import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { clearCellNavigation, currentCellNavigation } from '@/features/grid/cellNavigation';
import { needsInputSummary, publishNeedsInput, publishUnmountedTables, resetNeedsInput, useNeedsInputEmphasis } from '@/features/grid/needsInputStore';
import { guardSubmitNeedsInput } from '../submitGuide';
import { NoticeLine } from '@/features/documents/notices/NoticeLine';
import { resetNotices } from '@/features/documents/notices/noticeStore';
import { SheetActions, useSheetActions } from '../SheetActions';

/**
 * ✎ DOCUX L9 (AC L9-1, human decision Q6): "Submit" with empty required cells — no request and no dialog,
 * focus (navigation) goes to the first empty one, a 2 px frame, the message line shows «Cannot submit: N required cells empty · Go to next
 * (F8)»; after everything is filled the message disappears, and "Submit" asks for confirmation again.
 */
const CurrentUser = {
  denies: [],
  grants: { 'Project:7': 'Submit' },
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: [],
  simulatedForUserId: null,
  userId: 9,
  userName: 'author',
};

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function Emphasis(): JSX.Element {
  return <output data-testid="emphasis">{String(useNeedsInputEmphasis())}</output>;
}

function show(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/v1/me') ? json(CurrentUser) : json(null))),
  );
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, 202601], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
  render(
    <MantineProvider>
      <MemoryRouter>
        <QueryClientProvider client={client}>
          <NoticeLine />
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
          <Emphasis />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

function needs(count: number): void {
  publishNeedsInput({
    tableInstanceId: 5,
    tableDefId: 50,
    periodKey: 202601,
    order: 5,
    labelOffset: 0,
    cells: Array.from({ length: count }, (_, index) => ({
      rowKey: `r${String(index + 1)}`,
      columnCode: 'NAME',
      level: 'block' as const,
      source: 'template' as const,
      methodologies: [],
      rowIndex: index,
      columnIndex: 0,
    })),
  });
}

afterEach(() => {
  vi.unstubAllGlobals();
  resetNeedsInput();
  resetNotices();
  clearCellNavigation();
});

describe('SheetActions: Submit веде до порожніх обов’язкових комірок (DOCUX L9)', () => {
  it('L9-1: порожні є — ні діалогу, ні запиту; перехід до першої, рамка 2 px, рядок «Cannot submit: 3…»; заповнили — зникло', async () => {
    show();
    act(() => needs(3));

    fireEvent.click(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }));

    expect(screen.queryByRole('dialog')).toBeNull();
    expect(vi.mocked(fetch).mock.calls.filter((call) => String(call[0]).includes('/submit'))).toHaveLength(0);
    expect(currentCellNavigation()).toMatchObject({ tableInstanceId: 5, rowKey: 'r1', columnCode: 'NAME' });
    expect(screen.getByTestId('emphasis').textContent).toBe('true');
    const line = await screen.findByTestId('notice-cannot-submit');
    expect(line.textContent).toContain('document.notices.cannotSubmitRequired (count=3)');
    expect(screen.getByTestId('notice-cannot-submit-next').getAttribute('aria-keyshortcuts')).toBe('F8');

    act(() => needs(1));
    expect((await screen.findByTestId('notice-cannot-submit')).textContent).toContain('(count=1)');

    act(() => needs(0));
    await waitFor(() => expect(screen.queryByTestId('notice-cannot-submit')).toBeNull());
    expect(screen.getByTestId('emphasis').textContent).toBe('false');

    fireEvent.click(screen.getByRole('button', { name: /workflow\.submitPeriod/ }));
    expect(await screen.findByRole('dialog')).toBeTruthy();
  });
});

describe('Submit guidance: річна розкладка й незмонтовані таблиці (доручення координатора)', () => {
  function yearCells(): void {
    const cell = (rowKey: string, columnCode: string, columnIndex: number, ownerPeriodKey: number | null) => ({
      rowKey,
      columnCode,
      level: 'block' as const,
      source: 'template' as const,
      methodologies: [],
      rowIndex: 0,
      columnIndex,
      ownerPeriodKey,
    });
    publishNeedsInput({
      tableInstanceId: 9,
      tableDefId: 90,
      periodKey: 202601,
      order: 9,
      labelOffset: 0,
      cells: [cell('r1', 'NAME', 0, null), cell('r1', 'M04', 4, 202604), cell('r1', 'M05', 5, 202605)],
    });
  }

  it('«Submit: квітень» рахує лише квітень і колонки без місяця; травень не заважає; без фільтра — усе', () => {
    yearCells();
    expect(needsInputSummary(202604).count).toBe(2);
    expect(needsInputSummary(202606).count).toBe(1);
    expect(needsInputSummary().count).toBe(3);

    expect(guardSubmitNeedsInput(202604)).toBe(true);
    expect(currentCellNavigation()).toMatchObject({ rowKey: 'r1', columnCode: 'NAME' });
  });

  it('таблиці, ще не відкриті прокруткою, — названо в рядку «Cannot submit…», а не мовчки', async () => {
    show();
    act(() => {
      needs(1);
      publishUnmountedTables(3);
    });
    fireEvent.click(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }));
    const line = await screen.findByTestId('notice-cannot-submit');
    expect(line.textContent).toContain('grid.needsInput.otherTables (count=3)');
  });
});

describe('Submit guidance: відмова сервера через порожні входи (ECR-SUB-4221 validationBlocked)', () => {
  it('сервер знайшов порожні входи, яких клієнт не бачив, — не тост, а перехід і «Cannot submit…»', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.includes('/api/v1/me')) return json(CurrentUser);
        if (url.includes('/submit') && init?.method === 'POST') {
          // The server knows rows the person did not edit either: the list after the refusal brings them.
          needs(2);
          return new Response(
            JSON.stringify({ status: 422, title: 't', errorCode: 'ECR-SUB-4221', messageKey: 'err.ECR-SUB-4221.validationBlocked', messages: [] }),
            { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
          );
        }
        return json(null);
      }),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
    render(
      <MantineProvider>
        <MemoryRouter>
          <QueryClientProvider client={client}>
            <NoticeLine />
            <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }));
    fireEvent.click(await screen.findByRole('button', { name: '⟦document.submit⟧' }));

    const line = await screen.findByTestId('notice-cannot-submit', {}, { timeout: 5_000 });
    expect(line.textContent).toContain('(count=2)');
    expect(currentCellNavigation()).toMatchObject({ rowKey: 'r1' });
  });
});

describe('b47: Submit недоступний, поки йде власний перерахунок (calc-status), і вмикається сам', () => {
  const job = (kind: string) => ({ kind, state: 'Running', own: true, startedByDisplayName: null, queuePosition: null, estimatedStartAt: null, stepDone: null, stepTotal: null, currentPeriodKey: null, percent: null });
  const status = (jobs: unknown[]) => ({ activeJobs: jobs, staleMonths: [], resultsStale: false, resultsStaleSince: null, calculatedAt: null, lastFailure: null });

  function mount(jobs: unknown[]): { client: QueryClient; posts: () => number } {
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/v1/me') ? json(CurrentUser) : json(null))),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
    client.setQueryData(['document', 1, 202601, 'calc-status'], status(jobs));
    render(
      <MantineProvider>
        <MemoryRouter>
          <QueryClientProvider client={client}>
            <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );
    return { client, posts: () => vi.mocked(fetch).mock.calls.filter((call) => String(call[0]).includes('/submit')).length };
  }

  it('жива власна задача — кнопка aria-disabled, клік діалогу не відкриває; задача скінчилась — кнопка сама вмикається', async () => {
    const { client } = mount([job('auto')]);
    const button = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    expect(button.getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(button);
    expect(screen.queryByRole('dialog')).toBeNull();

    act(() => client.setQueryData(['document', 1, 202601, 'calc-status'], status([])));
    await waitFor(() => expect(screen.getByRole('button', { name: /workflow\.submitPeriod/ }).getAttribute('aria-disabled')).toBeNull());
    fireEvent.click(screen.getByRole('button', { name: /workflow\.submitPeriod/ }));
    expect(await screen.findByRole('dialog')).toBeTruthy();
  });

  // ✎ doc-head-a2 (defect 2): the reason for unavailability — briefly next to the button: «Wait: recalculating N of M» (a step from calc-status),
  // «Wait: queued, position N» in the queue; the job finished — no reason.
  it('waitText: «recalculating N of M» з кроку задачі; у черзі — позиція; без задачі — немає', async () => {
    function Probe(): JSX.Element {
      const model = useSheetActions({ documentId: 1, sheetDefId: 42, periodKey: 202601, state: 'Draft', lock: null });
      return <span data-testid="wait">{model.submit?.waitText ?? 'none'}</span>;
    }
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/v1/me') ? json(CurrentUser) : json(null))),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
    client.setQueryData(['document', 1, 202601, 'calc-status'], status([{ ...job('auto'), stepDone: 3, stepTotal: 12 }]));
    render(
      <MantineProvider>
        <MemoryRouter>
          <QueryClientProvider client={client}>
            <Probe />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );
    await waitFor(() => expect(screen.getByTestId('wait').textContent).toBe('⟦document.head.waitRecalculating (done=3, total=12)⟧'));
    act(() => client.setQueryData(['document', 1, 202601, 'calc-status'], status([{ ...job('auto'), state: 'Queued', queuePosition: 2 }])));
    await waitFor(() => expect(screen.getByTestId('wait').textContent).toBe('⟦document.head.waitQueued (position=2)⟧'));
    act(() => client.setQueryData(['document', 1, 202601, 'calc-status'], status([])));
    await waitFor(() => expect(screen.getByTestId('wait').textContent).toBe('none'));
  });

  it('каскад від джерела кнопку не вимикає (для нього своя відмова сервера)', async () => {
    mount([job('cascade')]);
    const button = await screen.findByRole('button', { name: /workflow\.submitPeriod/ });
    expect(button.getAttribute('aria-disabled')).toBeNull();
  });
});

describe('Submit одразу після правок: власний перерахунок ще йде (RC b18, ownRecalculationPending)', () => {
  it('не тупик і не помилка: рядок «edits are being recalculated» із «Submit again»; повтор подає, повідомлення знімається', async () => {
    let posts = 0;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.includes('/api/v1/me')) return json(CurrentUser);
        if (url.includes('/submit') && init?.method === 'POST') {
          posts += 1;
          return posts === 1
            ? new Response(
                JSON.stringify({ status: 422, title: 't', errorCode: 'ECR-SUB-4221', messageKey: 'err.ECR-SUB-4221.ownRecalculationPending' }),
                { status: 422, headers: { 'Content-Type': 'application/problem+json' } },
              )
            : new Response(null, { status: 204 });
        }
        return json(null);
      }),
    );
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], { businessKey: 'DOC-1', createdAt: '2026-01-01T00:00:00Z', id: 1, nameL10n: null, projectId: 7, sheetCount: 1, sheetStates: { S1: 'Draft' } });
    render(
      <MantineProvider>
        <MemoryRouter>
          <QueryClientProvider client={client}>
            <NoticeLine />
            <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
          </QueryClientProvider>
        </MemoryRouter>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /workflow\.submitPeriod/ }));
    fireEvent.click(await screen.findByRole('button', { name: '⟦document.submit⟧' }));

    const notice = await screen.findByTestId('notice-submit-waits-recalc', {}, { timeout: 5_000 });
    expect(notice.textContent).toContain('document.notices.submitWaitsRecalc');
    fireEvent.click(screen.getByTestId('notice-submit-again'));

    await waitFor(() => expect(posts).toBe(2));
    await waitFor(() => expect(screen.queryByTestId('notice-submit-waits-recalc')).toBeNull());
  });
});
