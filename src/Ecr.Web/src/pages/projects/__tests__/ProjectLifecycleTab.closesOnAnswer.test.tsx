import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectLayout } from '@/pages/projects/ProjectLayout';
import { ProjectLifecycleTab } from '@/pages/projects/ProjectLifecycleTab';
import { testTheme } from '@/test/render';

/**
 * F318: a dialog of a long action closes on the answer of the server, not after the page has been read again. Behind a lock of the job that reading
 * takes as long as the job. Meanwhile the same action cannot be started again, a reading that fails says so, and the focus is not lost.
 *
 * Mutations: await the readings before closing (each case); drop `noteProject` (archive); drop the focus effect; drop `stale`; give the page boundary
 * of `ProjectLayout` the error of a new reading as well.
 */

configure({ asyncUtilTimeout: 20_000 });

const Slow = 120_000;

type Readings = 'answer' | 'hang' | 'fail';

/** The list and the profile answer until the action is sent; what they do after it, the case says. */
function respond(status: 'Active' | 'Archived', after: Readings): { posts: string[]; readings: Readings; release: () => void } {
  const waiting: (() => void)[] = [];
  const state = {
    posts: [] as string[],
    readings: 'answer' as Readings,
    release: () => {
      state.readings = 'answer';
      waiting.splice(0).forEach((go) => go());
    },
  };
  const json = (body: unknown, code = 200): Response =>
    new Response(JSON.stringify(body), { status: code, headers: { 'Content-Type': code >= 400 ? 'application/problem+json' : 'application/json' } });
  const read = async (body: unknown): Promise<Response> => {
    if (state.readings === 'hang') await new Promise<void>((go) => waiting.push(go));
    return state.readings === 'fail' ? json({ status: 503, errorCode: 'ECR-SYS-0503', title: 'Busy' }, 503) : json(body);
  };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (init?.method === 'POST') {
        state.posts.push(url);
        state.readings = after;
        if (url.endsWith('/unarchive')) {
          return json({ projectId: 7, state: 'Returning', year: 2025, restoreRequestId: null, window: {}, jobId: 'job-1' }, 202);
        }
        return url.endsWith('/clone') ? json({ projectId: 8 }) : new Response(null, { status: 204 });
      }
      if (url.includes('/api/v1/me')) {
        return read({
          denies: [], grants: { 'Project:7': 'Manage' }, isSimulation: false, language: 'en', mustChangePassword: false,
          permissions: ['Project.Manage', 'Project.Unarchive', 'Project.DeleteWithData'], simulatedForUserId: null, userId: 1, userName: 'keeper',
        });
      }
      if (url.endsWith('/unarchive')) return read({ projectId: 7, pending: null, return: null });
      if (url.includes('/deletion-preview')) {
        return json({
          projectId: 7, code: 'DEMO2025', status, documents: [], dataMonths: [], archivedPeriodKeys: [], dependants: [], eventMaps: [], approvedMonths: [],
          counts: { cells: 0, calculationResults: 0, calculationRuns: 0, calculationIssues: 0, approvalEvents: 0, approvalStates: 0, submissionSnapshots: 0, periods: 12 },
          warnings: [], blocker: null, incomplete: null, calcSubjectStreams: [], calcSubjectStreamData: null,
        });
      }
      if (url.includes('/documents/summary')) {
        return json({ draft: 0, partlySubmitted: 0, submitted: 0, approved: 0, rejected: 0, withIssues: 0, noApproval: 0 });
      }
      if (url.includes('/rollover')) {
        return json({
          projectId: 7, predecessor: null, successor: null, status: null, targetYear: 2027, createdAutomatically: false,
          createdAt: null, activatedAt: null, message: null, rolloverEnabled: null, rolloverLeadDays: null, eligible: false,
          suggestedCode: null, canCreate: false, effectiveRolloverEnabled: true, effectiveRolloverLeadDays: 60, activationWarnings: [],
        });
      }
      if (url.includes('/archive-readiness')) return json(null, 404);
      if (url.includes('/periods')) {
        return read({
          projectId: 7, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'UTC',
          policy: { id: 1, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 },
          periods: [{
            id: 12, periodKey: 202512, year: 2025, sequence: 12, state: 'Closed', startsAt: '2025-12-01T00:00:00Z', endsAt: '2026-01-01T00:00:00Z',
            graceEndsAt: '2026-01-15T00:00:00Z', reopenedUntil: null, isCurrent: false,
          }],
        });
      }
      if (url.includes('/api/v1/projects')) {
        return read({
          items: [{
            id: 7, code: 'DEMO2025', status, periodKind: 'Monthly', periodCount: 12, currentPeriodId: null, timeZoneId: 'UTC',
            effectiveWindowOffsetDays: 45, windowOffsetSource: 'System', windowEndsAtUtc: '2026-02-15T00:00:00Z',
          }],
          nextCursor: null, totalCount: 1,
        });
      }
      return json(null);
    }),
  );
  return state;
}

function Where(): JSX.Element {
  return <output data-testid="where">{useLocation().pathname}</output>;
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/projects/7/lifecycle']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <Where />
          <Routes>
            <Route path="/projects/:id" element={<ProjectLayout />}>
              <Route path="lifecycle" element={<ProjectLifecycleTab projectId={7} />} />
              <Route path="templates" element={<p>templates</p>} />
            </Route>
            <Route path="/projects" element={<p>projects</p>} />
          </Routes>
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

const where = (): string | null => screen.getByTestId('where').textContent;
const button = (key: string): HTMLButtonElement => screen.getByRole('button', { name: `⟦${key}⟧` });

/** Opens the dialog of a row as a keyboard does: the button has the focus. */
async function open(key: string): Promise<HTMLElement> {
  await waitFor(() => expect(button(key).disabled).toBe(false));
  button(key).focus();
  fireEvent.click(button(key));
  return screen.findByRole('dialog');
}

const type = (dialog: HTMLElement, name: RegExp, value: string): void => {
  fireEvent.change(within(dialog).getByRole('textbox', { name }), { target: { value } });
};

async function confirm(dialog: HTMLElement, key: string): Promise<void> {
  const go = within(dialog).getByRole<HTMLButtonElement>('button', { name: `⟦${key}⟧` });
  await waitFor(() => expect(go.disabled).toBe(false));
  fireEvent.click(go);
}

const closed = (): Promise<void> => waitFor(() => expect(screen.queryByRole('dialog')).toBeNull(), { timeout: 5_000 });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ProjectLifecycleTab: a dialog closes on the answer (F318)', () => {
  it(
    'return from the archive: closed, its progress is shown and has the focus, a second one cannot be started',
    async () => {
      const state = respond('Archived', 'hang');
      show();
      const dialog = await open('projects.unarchive.action');
      type(dialog, /projects\.unarchive\.reason⟧/, 'Correction');
      await confirm(dialog, 'projects.unarchive.confirm');

      await closed();
      const progress = document.querySelector('[data-unarchive-return="Queued"]');
      expect(progress).not.toBeNull();
      await waitFor(() => expect(document.activeElement).toBe(progress));
      expect(button('projects.unarchive.action').disabled).toBe(true);
      expect(state.posts).toHaveLength(1);
    },
    Slow,
  );

  it(
    'archiving: closed, the page says so and offers it no more, the focus stays with the actions',
    async () => {
      respond('Active', 'hang');
      show();
      await confirm(await open('projects.lifecycle.archive'), 'periods.archive');

      await closed();
      expect(button('projects.lifecycle.archive').disabled).toBe(true);
      await screen.findByRole('button', { name: '⟦projects.unarchive.action⟧' });
      await waitFor(() => expect(document.activeElement).toBe(document.querySelector('[data-project-lifecycle]')));
    },
    Slow,
  );

  it(
    'a reading after the action that fails is said on the page and can be repeated',
    async () => {
      const state = respond('Active', 'fail');
      show();
      await confirm(await open('projects.lifecycle.archive'), 'periods.archive');

      await closed();
      const said = (): HTMLElement[] => [...document.querySelectorAll<HTMLElement>('[data-not-read-again]')];
      // The list (said by the layout) and the calendar (said by the tab); the tab itself stays.
      await waitFor(() => expect(said()).toHaveLength(2));
      for (const one of said()) {
        expect(one.textContent).toContain('⟦projects.notReadAgain⟧');
        expect(one.textContent).toContain('ECR-SYS-0503');
      }
      expect(button('projects.lifecycle.archive').disabled).toBe(true);

      state.release();
      for (const one of said()) fireEvent.click(within(one).getByRole('button', { name: '⟦common.retry⟧' }));
      await waitFor(() => expect(said()).toHaveLength(0));
    },
    Slow,
  );

  it(
    'cloning: closed, the button is busy until the clone can be opened',
    async () => {
      const state = respond('Active', 'hang');
      show();
      const dialog = await open('projects.lifecycle.clone');
      type(dialog, /periods\.code/, 'DEMO2026');
      await confirm(dialog, 'periods.clone');

      await closed();
      expect(button('projects.lifecycle.clone').disabled).toBe(true);
      expect(where()).toBe('/projects/7/lifecycle');
      expect(state.posts).toEqual(['/api/v1/projects/7/clone']);

      state.release();
      await waitFor(() => expect(where()).toBe('/projects/8/templates'));
    },
    Slow,
  );

  it(
    'cloning: the clone is opened although the list could not be read again',
    async () => {
      respond('Active', 'fail');
      show();
      const dialog = await open('projects.lifecycle.clone');
      type(dialog, /periods\.code/, 'DEMO2026');
      await confirm(dialog, 'periods.clone');

      await waitFor(() => expect(where()).toBe('/projects/8/templates'));
    },
    Slow,
  );

  it(
    'deleting with the data: the list of projects is opened without waiting for its new reading',
    async () => {
      respond('Active', 'hang');
      show();
      const dialog = await open('projects.lifecycle.purge');
      await waitFor(() => expect(dialog.querySelector('[data-purge-counts]')).not.toBeNull());
      type(dialog, /projects\.purge\.typeCode/, 'DEMO2025');
      type(dialog, /projects\.purge\.reason/, 'Made by mistake');
      await confirm(dialog, 'projects.purge.confirm');

      await waitFor(() => expect(where()).toBe('/projects'), { timeout: 5_000 });
      expect(screen.queryByRole('button', { name: '⟦projects.lifecycle.purge⟧' })).toBeNull();
    },
    Slow,
  );
});
