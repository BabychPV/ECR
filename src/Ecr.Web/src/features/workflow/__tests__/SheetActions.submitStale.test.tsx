import { confirmSubmit } from '@/test/confirmSubmit';
import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen, waitFor, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions } from '../SheetActions';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * F-05 (commits `d62b3065`, `4d1259ca`): the server refuses to submit a sheet with
 * stale methodology results - `422 ECR-SUB-4221` with
 * `messageKey = err.ECR-SUB-4221.staleMethodologyResults`.
 *
 * ⛔ What this test proves: the refusal reaches the toast with the SPECIFIC key text,
 * not with the generic code name. Path: `apiFetch` (`api/client.ts`,
 * `problemBodyOf`: `messageKey` - a flat body extension → `extensions2`) →
 * `useMutation.onError = showApiError` (`SheetActions.tsx`) → `problemText`
 * (`messageKey` present ⇒ `detail` was already assembled by the server from the catalog in the user's
 * language) → `notifications.show({ message: detail })`.
 *
 * ⚠ The client does NOT call `t(messageKey)`: the text by key is resolved by the SERVER
 * (`ExceptionHandlingMiddleware.ResolveGenericMessageAsync`), and for a key that is
 * not in the catalog it returns the developer's raw sentence. So the mock below models
 * exactly this resolver over the real `09-seed.sql`: `detail` is the `en` string from the
 * MERGE block by `messageKey`, or the raw sentence from `SubmitSheetHandler` if there is
 * no key there. This way the test catches both a key mismatch between code and seed, and
 * a generic toast on the client.
 *
 * ⚠ The `err.ECR-SUB-4221` title in the catalog is the generic "Submission is
 * blocked" (previously "Orphaned rows block submission", wrong for this reason).
 * The test checks that it is NOT in the toast: a generic title does not say what to do.
 */

const StaleKey = 'err.ECR-SUB-4221.staleMethodologyResults';

/** Raw sentence of `SubmitSheetHandler` - what the server returns without a key in the catalog. */
const RawHandlerMessage =
  'Подання неможливе: результати методологій застаріли — входи документа змінилися після прогону розрахунку.';

const GenericTitle = 'Submission is blocked';

/** en catalog (`#UiEn` portions) - the same approach as in `sheet-fill-summary.label.test.ts`. */
function seedMergeBlock(): string {
  return readSeedEnCatalog();
}

/** `en` text by key in MERGE; `null` - no such key. */
function catalogText(key: string): string | null {
  const escaped = key.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const row = new RegExp(`\\(N'${escaped}',\\s*N'en',\\s*N'((?:[^']|'')*)'`).exec(seedMergeBlock());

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

/**
 * Server response to Submit in the `ExceptionHandlingMiddleware` shape:
 * the details lie flat next to the standard `problem+json` members.
 *
 * @param messageKey Key with which the handler throws; `null` - without a key.
 */
function mockFetch(messageKey: string | null): void {
  const detail = (messageKey === null ? null : catalogText(messageKey)) ?? RawHandlerMessage;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/api/v1/me')) return json(CurrentUser);

      if (url.includes('/api/v1/documents/1/submit') && init?.method === 'POST') {
        const problem: Record<string, unknown> = {
          type: 'https://ecr.example.com/errors/ECR-SUB-4221',
          title: GenericTitle,
          status: 422,
          detail,
          instance: '/api/v1/documents/1/submit',
          errorCode: 'ECR-SUB-4221',
          correlationId: 'corr-stale-1',
          calculatedAt: '2026-09-25T10:00:00Z',
          inputsChangedAt: '2026-09-25T11:00:00Z',
        };
        if (messageKey !== null) problem['messageKey'] = messageKey;

        return json(problem, 422, 'application/problem+json');
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  client.setQueryData(['document', 1, 202601], Summary);

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions documentId={1} sheetDefId={42} periodKey={202601} state="Draft" />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** Messages of all toasts shown during the test. */
function toastMessages(spy: { mock: { calls: unknown[][] } }): string[] {
  return spy.mock.calls.map((call) => String((call[0] as { message: unknown }).message));
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('SheetActions: відмова Submit через застарілі результати методологій (F-05)', () => {
  it('ключ є в каталозі й каже, що робити: перерахувати перед поданням', () => {
    const text = catalogText(StaleKey);

    expect(text, `09-seed.sql: у MERGE немає ключа ${StaleKey} (en)`).not.toBeNull();
    expect(text?.toLowerCase()).toContain('out of date');
    expect(text?.toLowerCase()).toContain('recalculate');
  });

  it('422 з messageKey staleMethodologyResults — тост несе текст ключа, а не загальну назву', async () => {
    const spy = vi.spyOn(notifications, 'show');
    mockFetch(StaleKey);
    show();

    fireEvent.click(await screen.findByRole('button', { name: /submit/i }));
    await confirmSubmit();

    const expected = catalogText(StaleKey);
    expect(expected).not.toBeNull();

    await waitFor(() => {
      expect(toastMessages(spy)).toContain(expected);
    });

    const shown = toastMessages(spy).join('\n');
    expect(shown).not.toContain(GenericTitle);
    expect(shown).not.toContain(RawHandlerMessage);
  });

  it('контроль: без messageKey подробиця ховається, і тост показує лише загальне', async () => {
        // ⚠ Control branch: proves that the previous test depends exactly on
        // `messageKey`, and not on the toast showing any `detail`.
    const spy = vi.spyOn(notifications, 'show');
    vi.spyOn(console, 'debug').mockImplementation(() => undefined);
    mockFetch(null);
    show();

    fireEvent.click(await screen.findByRole('button', { name: /submit/i }));
    await confirmSubmit();

    await waitFor(() => {
      expect(spy).toHaveBeenCalled();
    });

    const shown = toastMessages(spy);
    expect(shown).not.toContain(RawHandlerMessage);
    expect(shown).toContain(`${GenericTitle} · ECR-SUB-4221`);
  });
});
