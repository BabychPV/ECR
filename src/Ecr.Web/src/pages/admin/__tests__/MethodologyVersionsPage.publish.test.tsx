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
 * Publishing a version from the configurator screen (audit, Critical: «on
 * `MethodologyVersionsPage` there is no publish control element at all»).
 *
 * ⛔ Before the fix this screen — the very one where a version is brought to readiness
 * (formulas, constants, outputs, rules, required columns, golden set,
 * bindings) — had no «Publish» button ANYWHERE: neither in the versions table row, nor in the
 * expanded panel. The only working path was on another screen
 * (`MethodologiesPage.tsx`, the methodology list), which a person who has just
 * filled in all the version panels is not obliged to know about.
 *
 * Mutation check: the first test catches the OLD behaviour (no «Publish» button
 * at all on this screen) — before the fix it failed because `findByRole` did not
 * find the button in either of the two places. The second test is a gate by right and
 * status: the button does not appear without `Calculation.Publish` and does not appear
 * for an already published version. The third is end-to-end: filling in the reason and
 * date and clicking «Publish» really sends `POST …/publish` with the body the server
 * expects (`PublishMethodologyHandler`), and shows a «green» diff.
 */

vi.mock('@/features/methodologies/MethodologyContentPanels', () => ({
  MethodologyBindingsPanel: () => null,
  MethodologyModesForm: () => null,
}));
vi.mock('@/features/methodologies/MethodologyPublicationsPanel', () => ({ MethodologyPublicationsPanel: () => null }));
vi.mock('@/features/methodologies/TraceStepsPanel', () => ({ MethodologyTraceStepsPanel: () => null }));

const DraftVersion: {
  id: number;
  versionNumber: string;
  status: string;
  isEditable: boolean;
  effectiveFrom: string | null;
  numericMode: string;
  calendarMode: string;
  traceLevel: string;
  createdByUserId: number;
  level: string;
  engine: string;
} = {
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
  // ✎ 24.11: working versions are scripts only; a formula version has no publish from the screen.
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
  'methodologies.publish': 'Publish',
  'methodologies.publishTitle': 'Publish methodology version',
  'methodologies.reason': 'Reason for the change',
  'methodologies.reasonHint': 'Recorded in the change log.',
  'methodologies.published': 'The version has been published.',
  'methodologies.diffTitle': 'What the publication changed in the numbers',
  'methodologies.diffNumeric': 'Arithmetic',
  'methodologies.diffCalendar': 'Calendar convention',
  'methodologies.diffChanges': 'Differences on the golden set',
  'methodologies.diffNone': 'No number changed.',
  'methodologies.recalcQueued': 'Recalculation queued: periods {periods}, jobs {jobs}.',
  'methodologies.recalcNone': 'No calculated periods of this version to recalculate.',
  'methodologies.recalcFailedPeriods': 'Recalculation could not be queued: periods {periods}.',
  'methodologies.recalcFailed': 'The recalculation could not be queued.',
  'common.cancel': 'Cancel',
};

/** Fake `fetch` with a controllable list of versions and the call permission. */
function mockApi(options: {
  versions: (typeof DraftVersion)[];
  permissions: string[];
  recalculation?: { queuedPeriods: number; queuedJobs: number; failedPeriods: number; failed: boolean };
}): { publishCalls: { url: string; body: unknown }[] } {
  const publishCalls: { url: string; body: unknown }[] = [];
  let versions = options.versions;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';

      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), {
          status,
          headers: { 'Content-Type': 'application/json' },
        });

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      // ⚠ `endsWith`, not `includes`: `/api/v1/methodologies/...` contains
      // the substring `/api/v1/me` (the first letters of "me"thodologies!).
      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1,
          userName: 'test',
          language: 'en',
          permissions: options.permissions,
          isSimulation: false,
        });
      }

      if (url.includes('/api/v1/units')) {
        return json([]);
      }

      if (/\/methodologies\/1\/versions\/\d+\/publish$/.test(url) && method === 'POST') {
        const body: unknown = JSON.parse(String(init?.body ?? '{}'));
        publishCalls.push({ url, body });

        const versionId = Number(url.match(/versions\/(\d+)\/publish$/)?.[1]);
        versions = versions.map((version) =>
          version.id === versionId
            ? {
                ...version,
                status: 'Published',
                isEditable: false,
                effectiveFrom: (body as { effectiveFrom: string }).effectiveFrom,
              }
            : version,
        );

        return json({
          methodologyVersionId: versionId,
          previousVersionId: null,
          numeric: { before: 'Strict', after: 'Strict' },
          calendar: { before: 'Actual', after: 'Actual' },
          changes: [],
          warnings: [],
          recalculation: options.recalculation ?? {
            queuedPeriods: 3,
            queuedJobs: 1,
            failedPeriods: 0,
            failed: false,
          },
        });
      }

      if (/\/methodologies\/1\/versions\/\d+\/formulas$/.test(url)) {
        return json([]);
      }

      if (url.endsWith('/api/v1/methodologies/1/versions')) {
        return json(versions);
      }

      throw new Error(`Немає мока для ${method} ${url}`);
    }),
  );

  return { publishCalls };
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

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyVersionsPage: публікація версії', () => {
  it(
    'з правом Calculation.Publish кнопка «Publish» з\'являється для чернетки',
    async () => {
      mockApi({ versions: [DraftVersion], permissions: ['Calculation.Publish'] });
      await loadCatalog('en', 'public');
      await loadCatalog('en', 'private');
      show();

      await screen.findByTestId('script-versions');

      // ⛔ MAIN regression assertion: before the fix this query found
      // no "Publish" button on this screen at all.
      const publishButtons = await screen.findAllByRole('button', { name: 'Publish' });
      expect(publishButtons.length).toBeGreaterThan(0);
    },
    30_000,
  );

  it(
    'без права Calculation.Publish кнопки «Publish» немає',
    async () => {
      mockApi({ versions: [DraftVersion], permissions: ['Calculation.EditFormula'] });
      await loadCatalog('en', 'public');
      await loadCatalog('en', 'private');
      show();

      await screen.findByTestId('script-versions');
      expect(screen.queryByRole('button', { name: 'Publish' })).toBeNull();
    },
    30_000,
  );

  it(
    'для вже опублікованої версії кнопки «Publish» немає навіть із правом',
    async () => {
      mockApi({ versions: [PublishedVersion], permissions: ['Calculation.Publish'] });
      await loadCatalog('en', 'public');
      await loadCatalog('en', 'private');
      show();

      await screen.findByTestId('script-versions');
      expect(screen.queryByRole('button', { name: 'Publish' })).toBeNull();
    },
    30_000,
  );

  it(
    'заповнення причини й дати та клік «Publish» у діалозі шле POST .../publish з тілом ' +
      'changeReason+effectiveFrom і показує diff',
    async () => {
      const { publishCalls } = mockApi({
        versions: [DraftVersion],
        permissions: ['Calculation.Publish'],
      });
      await loadCatalog('en', 'public');
      await loadCatalog('en', 'private');
      const user = userEvent.setup();
      show();

      await screen.findByTestId('script-versions');

      const [publishButton] = await screen.findAllByRole('button', { name: 'Publish' });
      await user.click(publishButton!);

      const dialog = await screen.findByRole('dialog', { name: 'Publish methodology version' });

      // ⛔ An empty form does NOT send a request: both fields are required on the server
      // (`ECR-CALC-0422`), and the confirm button is disabled while they are empty.
      expect(publishCalls).toHaveLength(0);

      const reason = within(dialog).getByLabelText('Reason for the change');
      await user.type(reason, 'Оновлено коефіцієнт викидів на 2026 рік');

      // A1-02: the date field is `DateOnlyField` (lazy, strict parsing), not the native `type="date"`.
      const effectiveFrom = await within(dialog).findByLabelText('Effective from', {}, { timeout: 10_000 });
      await user.type(effectiveFrom, '2026-01-01');

      // The confirm button is the one INSIDE the dialog: the row and
      // header buttons with the same label stay outside it.
      await user.click(within(dialog).getByRole('button', { name: 'Publish' }));

      await waitFor(() => {
        expect(publishCalls).toHaveLength(1);
      });

      expect(publishCalls[0]!.url).toBe('/api/v1/methodologies/1/versions/10/publish');
      expect(publishCalls[0]!.body).toEqual({
        changeReason: 'Оновлено коефіцієнт викидів на 2026 рік',
        effectiveFrom: '2026-01-01',
      });

      // The diff is shown AFTER publishing: the diff modal title is visible.
      const diff = await screen.findByRole('dialog', {
        name: 'What the publication changed in the numbers',
      });

      // fx-publish-failed-run-counts AC-2: the publisher sees what was queued for recalculation.
      expect(within(diff).getByTestId('publish-recalculation').textContent).toBe(
        'Recalculation queued: periods 3, jobs 1.',
      );
      expect(within(diff).queryByRole('alert')).toBeNull();

      // The version is re-read as published: the row "Publish" button is gone.
      await waitFor(() => {
        expect(screen.queryByRole('button', { name: 'Publish' })).toBeNull();
      });
    },
    30_000,
  );
  it.each([
    [
      // Review MED: every enqueue failed — no «no calculated periods» line contradicting the failure.
      { queuedPeriods: 0, queuedJobs: 0, failedPeriods: 12, failed: false },
      null,
      'Recalculation could not be queued: periods 12.',
    ],
    [
      { queuedPeriods: 11, queuedJobs: 1, failedPeriods: 12, failed: false },
      'Recalculation queued: periods 11, jobs 1.',
      'Recalculation could not be queued: periods 12.',
    ],
    [
      { queuedPeriods: 0, queuedJobs: 0, failedPeriods: 0, failed: true },
      null,
      'The recalculation could not be queued.',
    ],
  ])(
    'fx-publish-failed-run-counts: збій постановки перерахунку видно в діалозі diff (%#)',
    async (recalculation, info, alert) => {
      mockApi({ versions: [DraftVersion], permissions: ['Calculation.Publish'], recalculation });
      await loadCatalog('en', 'public');
      await loadCatalog('en', 'private');
      const user = userEvent.setup();
      show();

      await screen.findByTestId('script-versions');
      const [publishButton] = await screen.findAllByRole('button', { name: 'Publish' });
      await user.click(publishButton!);
      const dialog = await screen.findByRole('dialog', { name: 'Publish methodology version' });
      await user.type(within(dialog).getByLabelText('Reason for the change'), 'synthetic');
      await user.type(
        await within(dialog).findByLabelText('Effective from', {}, { timeout: 10_000 }),
        '2026-01-01',
      );
      await user.click(within(dialog).getByRole('button', { name: 'Publish' }));

      const diff = await screen.findByRole('dialog', {
        name: 'What the publication changed in the numbers',
      });
      const block = within(diff).getByTestId('publish-recalculation');
      expect(within(block).getByRole('alert').textContent).toBe(alert);
      // A failure with nothing queued has no «queued»/«none» line that would look like a success.
      if (info === null) expect(block.textContent).toBe(alert);
      else expect(block.textContent).toBe(`${info}${alert}`);
    },
    30_000,
  );
});
