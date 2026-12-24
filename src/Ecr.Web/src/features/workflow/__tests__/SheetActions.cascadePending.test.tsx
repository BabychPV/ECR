import { confirmSubmit } from '@/test/confirmSubmit';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';
import { readSeedEnCatalog } from '@/test/seedSql';
import { calcStatusKey } from '@/features/documents/calcStatus/useDocumentCalcStatus';

/**
 * F5 (human decision "Forbid while recalculation is in progress"): the server refuses to submit and approve a month that
 * awaits a cascade from a source document change — `422 ECR-SUB-4221` with `messageKey = err.ECR-SUB-4221.sourceCascadePending`.
 *
 * ⛔ Buttons are not disabled in advance: the "awaiting cascade" state lives seconds to a minute, and no existing page request
 * carries it (polling the queue for the sake of a button is a new request and growth of the `DocumentPage` bundle). We prove that the refusal reaches
 * the toast with the SPECIFIC text of the catalogue key (the same path as `SheetActions.submitStale.test.tsx`: the text by
 * key is resolved by the server, the mock models it per the real seed).
 */

const CascadeKey = 'err.ECR-SUB-4221.sourceCascadePending';

const GenericTitle = 'Submission is blocked';

/** The `en` text by key in the `#UiEn` portions; `null` — no such key. */
function catalogText(key: string): string | null {
  const escaped = key.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const row = new RegExp(`\\(N'${escaped}',\\s*N'en',\\s*N'((?:[^']|'')*)'`).exec(readSeedEnCatalog());

  return row?.[1]?.replace(/''/g, "'") ?? null;
}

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

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: 1,
  nameL10n: null,
  projectId: 7,
  sheetCount: 1,
  sheetStates: { S1: 'Draft' },
};

const json = (body: unknown, status = 200, type = 'application/json'): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': type } });

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) return json(CurrentUser);

      if (url.includes('/api/v1/documents/1/submit') && init?.method === 'POST') {
        return json(
          {
            type: 'https://ecr.example.com/errors/ECR-SUB-4221',
            title: GenericTitle,
            status: 422,
            detail: catalogText(CascadeKey),
            instance: '/api/v1/documents/1/submit',
            errorCode: 'ECR-SUB-4221',
            correlationId: 'corr-f5-1',
            messageKey: CascadeKey,
            periodKey: '202601',
          },
          422,
          'application/problem+json',
        );
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('SheetActions: відмова Submit, поки місяць чекає каскаду джерела (F5)', () => {
  it('ключ є в каталозі й каже: змінився документ-джерело, йде перерахунок, далі повторити', () => {
    const text = catalogText(CascadeKey);

    expect(text, `seed/features: немає ключа ${CascadeKey} (en)`).not.toBeNull();
    expect(text).toContain('a source document changed');
    expect(text, 'no name of one source template').not.toContain('HSE400');
    expect(text?.toLowerCase()).toContain('recalculation');
    expect(text, 'what to do next').toContain('then submit or approve again');
    expect(text?.toLowerCase(), 'no promise of a time').not.toContain('minute');
  });

  it('422 з messageKey sourceCascadePending — тост несе текст ключа, а не загальну назву', async () => {
    const spy = vi.spyOn(notifications, 'show');
    mockFetch();

    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], Summary);
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: /submit/i }));
    await confirmSubmit();

    const expected = catalogText(CascadeKey);
    await waitFor(() => {
      expect(spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message))).toContain(expected);
    });
    expect(spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message)).join('\n')).not.toContain(
      GenericTitle,
    );
  });
});

describe('SheetActions: the newest values of the source are on their way', () => {
  it('Submit is disabled in advance and says why on focus; it works again when they are there', async () => {
    mockFetch();
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 1, 202601], Summary);
    const status = (sourceRefresh: unknown): unknown => ({ activeJobs: [], staleMonths: [], calculatedAt: null, resultsStale: false, sourceRefresh });
    client.setQueryData(calcStatusKey(1, 202601), status({ state: 'Reading', percent: 40, sources: 'Meters', failedAt: null }));
    render(
      <MantineProvider>
        <QueryClientProvider client={client}>
          <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
        </QueryClientProvider>
      </MantineProvider>,
    );

    const submit = await screen.findByRole('button', { name: /submit/i });
    expect(submit.getAttribute('aria-disabled')).toBe('true');
    fireEvent.focus(submit);
    await waitFor(() => expect(document.body.textContent).toContain('err.ECR-SUB-4221.sourceRefreshPending'));

    client.setQueryData(calcStatusKey(1, 202601), status(null));
    await waitFor(() => expect(submit.getAttribute('aria-disabled')).toBeNull());
  });
});
