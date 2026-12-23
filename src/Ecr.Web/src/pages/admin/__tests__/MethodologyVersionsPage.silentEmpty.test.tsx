import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { MethodologyVersionsPage } from '@/pages/admin/MethodologyVersionsPage';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';

/**
 * "Server failure != empty" on the versions configurator
 * (`DIRECTIVE-15-FRONTEND.md` §0, L10).
 *
 * ⛔ The versions list was built via `?? []`, and a read failure made it empty SILENTLY. Emptiness has a ready-made
 * reading, and it is wrong (✎ 24.11: the formula dialog with the units list was removed together with the formula engine):
 *
 * 2. `GET …/versions` → the `Select` "Copy from" in the new version dialog. Zero
 *    options next to the "empty draft" placeholder reads as
 *    "nothing to copy from". A person who came here by the ONLY allowed
 *    way to change a published version (`FR-9.1` — a clone) creates an
 *    empty draft instead.
 *
 * ⚠ The page banner under the modal (`AsyncBoundary` above the versions table) does not
 * save case 2: the modal covers the page. That is why all assertions are searched
 * `within(dialog)` — and why `role="alert"` may appear twice in the DOM.
 *
 * ⚠ Mutation proof is in the PR description: each safeguard has its own mutation that
 * fails exactly its own case.
 */

vi.mock('@/features/methodologies/MethodologyContentPanels', () => ({
  MethodologyBindingsPanel: () => null,
  MethodologyModesForm: () => null,
}));
vi.mock('@/features/methodologies/MethodologyPublicationsPanel', () => ({ MethodologyPublicationsPanel: () => null }));
vi.mock('@/features/methodologies/TraceStepsPanel', () => ({ MethodologyTraceStepsPanel: () => null }));

const DraftVersion = {
  id: 10,
  versionNumber: '1.0',
  status: 'Draft',
  isEditable: true,
  effectiveFrom: null,
  numericMode: 'Strict',
  calendarMode: 'Actual',
  traceLevel: 'Off',
  createdByUserId: 1,
  level: 'Configuration',
  engine: 'Script',
};

const PublishedVersion = {
  ...DraftVersion,
  id: 11,
  versionNumber: '0.9',
  status: 'Published',
  isEditable: false,
  effectiveFrom: '2025-01-01',
};

/**
 * ⚠ `messageKey` is required: without it `problemText` treats `detail` as raw
 * (written by a developer, not from the catalog) and does NOT let it onto the screen — then
 * the assertion about the failure text would be falsely red for another reason.
 */
const VersionsRefusal = {
  type: 'about:blank',
  title: 'Internal Server Error',
  status: 500,
  detail: 'перелік версій методології прочитати не вдалося',
  errorCode: 'ECR-SYS-0500',
  correlationId: 'cid-versions-1',
  messageKey: 'err.ECR-SYS-0500.unexpected',
};

const Strings = {
  'methodologies.versionsTitle': 'Versions and formulas',
  'methodologies.version': 'Version',
  'methodologies.status': 'Status',
  'methodologies.modes': 'Modes',
  'methodologies.effectiveFrom': 'Effective from',
  'methodologies.effectiveFromHint': 'Periods from this date on are calculated by this version.',
  'methodologies.openVersion': 'Open',
  'methodologies.readOnly': 'Read only',
  'methodologies.readOnlyHint': 'This version is published.',
  'methodologies.newVersion': 'New version',
  'methodologies.newVersionTitle': 'New methodology version',
  'methodologies.cloneHint': 'A published version is changed only by cloning it.',
  'methodologies.versionNumber': 'Version number',
  'methodologies.versionNumberHint': 'For example, 1.1.',
  'methodologies.copyFrom': 'Copy from',
  'methodologies.copyFromHint': 'The clone keeps formulas, constants and outputs.',
  'methodologies.emptyDraft': 'Empty draft',
  'methodologies.emptyDraftWarning': 'An empty draft copies nothing. To change a version, choose it in Copy from.',
  'methodologies.level': 'Level',
  'methodologies.levelHint': 'The rung of the expressiveness ladder.',
  'methodologies.createVersion': 'Create version',
  'common.retry': 'Retry',
  'common.cancel': 'Cancel',
};

interface Scenario {
  readonly versionsFail: boolean;

  /**
   * A request that does not respond AT ALL — the "still in flight" state.
   *
   * ⚠ It is what distinguishes "not read yet" from "read, and it is empty":
   * without it the `isPending` safeguard checks nothing.
   */
  readonly hangs?: 'versions';
}

function mockApi(options: Scenario): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: {
            'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
          },
        });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      // ⚠ `endsWith`, not `includes`: `/api/v1/methodologies/…` contains the substring
      // `/api/v1/me` (the first letters of "me"thodologies!).
      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'test',
          language: 'en',
          permissions: ['Calculation.EditFormula'],
          isSimulation: false,
        });
      }

      /** A response that will not come: the request stays in flight until the end of the test. */
      const never = (): Promise<Response> => new Promise<Response>(() => {});

      if (url.endsWith('/api/v1/methodologies/1/bindings/summary')) {
        return json({ scriptVersion: null, total: 0, templateVersions: [] });
      }

      if (url.endsWith('/api/v1/methodologies/1/versions')) {
        if (options.hangs === 'versions') return never();

        return options.versionsFail
          ? json(VersionsRefusal, 500)
          : json([DraftVersion, PublishedVersion]);
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/methodologies/1/versions']}>
          <Routes>
            <Route path="/admin/methodologies/:id/versions" element={<MethodologyVersionsPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/**
 * The FAILURE banner inside the dialog — and only it.
 *
 * ⚠ `within(dialog).getByRole('alert')` is not suitable: `role="alert"` is set by
 * any Mantine `Alert`, and the new version dialog has its own — the explanation
 * about the clone (`methodologies.cloneHint`). So "there is an alert in the dialog" would be
 * green even before the fix. They are told apart by the stable failure code, which only
 * `ErrorAlert`.
 */
function refusalIn(dialog: HTMLElement): HTMLElement | undefined {
  return within(dialog)
    .queryAllByRole('alert')
    .find((alert) => (alert.textContent ?? '').includes('ECR-SYS-0500'));
}

/** Prepares the screen and returns `userEvent`, with the catalog already loaded. */
async function arrange(options: Scenario): Promise<ReturnType<typeof userEvent.setup>> {
  mockApi(options);
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const user = userEvent.setup();

  show();

  return user;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyVersionsPage: відмова читання не виглядає як «нічого не заведено»', () => {
  it(
    'перелік версій не приїхав — у діалозі нової версії причина з кодом, а не «копіювати нема з чого»',
    async () => {
      const user = await arrange({ versionsFail: true });

      await user.click(await screen.findByRole('button', { name: 'New version' }));

      const dialog = await screen.findByRole('dialog', { name: 'New methodology version' });

      /*
       * ⛔ MAIN assertion. Before the fix `all` was built as
       * `versions.data ?? []`, and a read failure made "Copy from" empty —
       * i.e. the dialog itself offered to create an empty draft instead of a clone.
       *
       * ⚠ `within(dialog)`: the page under the modal shows its own banner via
       * `AsyncBoundary`, so `screen.getByRole('alert')` would fail with "Found
       * multiple elements».
       */
      const alert = await waitFor(() => {
        const found = refusalIn(dialog);

        if (found === undefined) throw new Error('банера відмови в діалозі нової версії немає');

        return found;
      });

      expect(alert.textContent ?? '').toContain('перелік версій методології прочитати не вдалося');

      expect(within(dialog).queryByLabelText('Copy from')).toBeNull();
    },
    30_000,
  );

  it(
    'версії приїхали — «Copy from» доступний, і банера в діалозі нової версії немає',
    async () => {
      const user = await arrange({ versionsFail: false });

      await screen.findByTestId('script-versions');
      await user.click(await screen.findByRole('button', { name: 'New version' }));

      const dialog = await screen.findByRole('dialog', { name: 'New methodology version' });

      await waitFor(() => {
        expect(within(dialog).getByLabelText('Copy from')).toHaveProperty('disabled', false);
      });

      expect(refusalIn(dialog)).toBeUndefined();
      expect(within(dialog).queryByRole('button', { name: 'Retry' })).toBeNull();
    },
    30_000,
  );

  it(
    'FP-3: версії є, джерело не обрано — попередження, що порожня чернетка нічого не копіює; з обраним джерелом його немає',
    async () => {
      /*
       * ⛔ "First-face" pass 2026-10-11, P2: "New version" by default creates an EMPTY
       * draft, and someone who just wants to change a constant does not see that "Copy from" must be chosen.
       */
      const user = await arrange({ versionsFail: false });

      await screen.findByTestId('script-versions');
      await user.click(await screen.findByRole('button', { name: 'New version' }));

      const dialog = await screen.findByRole('dialog', { name: 'New methodology version' });

      await waitFor(() => {
        expect(within(dialog).getByLabelText('Copy from')).toHaveProperty('disabled', false);
      });
      expect(within(dialog).getByTestId('empty-draft-warning').textContent).toContain('copies nothing');

      // A source was chosen — this is already a clone, the warning disappears.
      await user.click(within(dialog).getByLabelText('Copy from'));
      await user.click(await screen.findByRole('option', { name: /1\.0/ }));

      await waitFor(() => {
        expect(within(dialog).queryByTestId('empty-draft-warning')).toBeNull();
      });
    },
    30_000,
  );

  it(
    'FP-3: перелік версій не приїхав — попередження про порожню чернетку не вигадується',
    async () => {
      const user = await arrange({ versionsFail: true });

      await user.click(await screen.findByRole('button', { name: 'New version' }));
      const dialog = await screen.findByRole('dialog', { name: 'New methodology version' });

      await waitFor(() => expect(refusalIn(dialog)).toBeDefined());
      expect(within(dialog).queryByTestId('empty-draft-warning')).toBeNull();
    },
    30_000,
  );

  it(
    'версії ще в дорозі — «Copy from» НЕДОСТУПНИЙ, а не порожній',
    async () => {
      const user = await arrange({ versionsFail: false, hangs: 'versions' });

      await user.click(await screen.findByRole('button', { name: 'New version' }));

      const dialog = await screen.findByRole('dialog', { name: 'New methodology version' });

      /*
       * ⛔ The most expensive moment is exactly this: the dialog is opened as the FIRST thing, even before
       * the versions table has rendered. An available empty list here would mean
       * "nothing to copy from" exactly when the client does not yet know
       * anything.
       */
      expect(within(dialog).getByLabelText('Copy from')).toHaveProperty('disabled', true);
      expect(refusalIn(dialog)).toBeUndefined();
    },
    30_000,
  );
});
