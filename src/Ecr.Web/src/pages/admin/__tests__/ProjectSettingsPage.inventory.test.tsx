import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ProjectSettingsPage } from '@/pages/admin/ProjectSettingsPage';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * ✎ project-general-ui (human 18.12: "this functionality must stay too, and all the other parameters that are really needed"):
 * an INVENTORY of everything the project's General tab provides, and proof that after the rework into compact rows every action is reachable —
 * under the same rights. The texts are keys (`⟦key⟧`): the button name stayed full, as before the rework.
 *
 * Inventory (row → action → right):
 *  Periods        — Current period → Pin… (Period.Configure + Manage) · Project window → Change window… (Manage) ·
 *                   Project owner → Change owner… (Manage) · Window system default → System default… (global Project.Manage)
 *  Close policy   — Manage period policies… (global Project.Manage)
 *  Year end       — Next-year project → Change year rollover… (Manage) · Rollover recipients → Edit… (Manage) ·
 *                   Rollover system default → Year rollover system defaults… (global)
 *  Time zone etc. — Site time zone → Change… (draft + Manage) · Archive settings… (global)
 *  PI data        — Strict PI stream rules → Enable… (Manage; present only with the `streamEnforcement` field)
 */
configure({ asyncUtilTimeout: 30_000 });

const Actions = [
  'projectSettings.pinAction',
  'projects.window.change',
  'projects.owner.change',
  'projects.windowDefault.action',
  'projectSettings.policiesAction',
  'projects.rollover.settings.change',
  'projects.general.recipientsEdit',
  'projects.rollover.defaults.action',
  'periods.timezoneChange',
  'projects.archiveSettings.action',
  'projects.streamRules.enable',
] as const;

const Groups = ['periods', 'closePolicy', 'yearEnd', 'zoneArchive', 'piData'] as const;
const Rows = [
  'current-period', 'window', 'owner', 'window-default', 'policies', 'rollover', 'rollover-recipients', 'rollover-default',
  'time-zone', 'archive-settings', 'stream-rules',
] as const;

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
}

function serve(options: { readonly grants: Record<string, string>; readonly permissions: string[]; readonly status: string }): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input).split('?')[0] ?? '';

      if (url.endsWith('/api/v1/me')) {
        return json({
          userId: 1, userName: 'admin', language: 'en', permissions: options.permissions, isSimulation: false,
          denies: [], grants: options.grants, mustChangePassword: false, simulatedForUserId: null,
        });
      }
      if (url.endsWith('/settings/current-period')) {
        return json({ mode: 'Auto', currentPeriodKey: 202603, automaticPeriodKey: 202603, pinnedPeriodId: null, pinnedReason: null });
      }
      if (url.endsWith('/api/v1/projects/7/periods')) {
        return json({ projectId: 7, periodKind: 'Monthly', timeZoneId: 'Asia/Atyrau', policy: { id: 1, code: 'STD', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 }, periods: [] });
      }
      if (url.endsWith('/api/v1/projects/7/rollover')) {
        return json({
          projectId: 7, predecessor: null, successor: null, status: null, targetYear: 2027, createdAutomatically: false,
          createdAt: null, activatedAt: null, message: null, rolloverEnabled: null, rolloverLeadDays: null, eligible: true,
          suggestedCode: 'PRJ_2027', canCreate: true, effectiveRolloverEnabled: true, effectiveRolloverLeadDays: 60,
          activationWarnings: [],
        });
      }
      if (url.endsWith('/rollover/recipients')) {
        return json({ projectId: 7, recipients: [], effectiveSource: 'Owner', effective: [], mailConfigured: true });
      }
      if (url.endsWith('/api/v1/projects')) {
        return json({
          items: [
            {
              id: 7, code: 'PRJ', status: options.status, periodKind: 'Monthly', periodCount: 12, currentPeriodId: null,
              timeZoneId: 'Asia/Atyrau', effectiveWindowOffsetDays: 45, windowOffsetSource: 'System',
              windowEndsAtUtc: '2027-02-14T19:00:00Z', ownerUserId: 3, ownerDisplayName: 'Aigerim S.', streamEnforcement: 'Legacy',
            },
          ],
          nextCursor: null,
          totalCount: 1,
        });
      }

      return json(null);
    }),
  );
}

function wrap(children: JSX.Element): JSX.Element {
  return (
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>{children}</QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>
  );
}

const button = (name: string): HTMLElement | null => screen.queryByRole('button', { name: `⟦${name}⟧` });

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ProjectSettingsPage, вкладка General: перелік дій після переробки на групи рядків', () => {
  it('усі права, чернетка: кожна колишня дія є, у п\'яти групах і одинадцяти рядках', async () => {
    serve({ grants: { 'Project:7': 'Manage' }, permissions: ['Project.Manage', 'Period.Configure', 'Security.ManageUsers'], status: 'Draft' });
    render(wrap(<ProjectSettingsPage projectId={7} view="general" />));

    // The policy manager and the dialogs are behind `import()`, the rollover rows come after the requests: we wait for each action.
    for (const action of Actions) await waitFor(() => expect(button(action), action).not.toBeNull());
    for (const group of Groups) expect(document.querySelector(`[data-settings-group]`), group).not.toBeNull();
    expect([...document.querySelectorAll('[data-settings-group]')].map((g) => g.getAttribute('data-settings-group'))).toEqual([
      'periods', 'close-policy', 'year-end', 'time-zone-archive', 'pi-data',
    ]);
    expect([...document.querySelectorAll('[data-setting-row]')].map((r) => r.getAttribute('data-setting-row'))).toEqual([...Rows]);
    // The explanation is not on the page: the row has only "?", and the long text is in the dialog.
    expect(document.querySelector('[data-current-period-explain]')).toBeNull();
    expect(document.querySelectorAll('[data-setting-row] [data-hint-text]').length).toBeGreaterThanOrEqual(Rows.length);
  });

  it('без гранта Manage: рядки видно, жодної дії зміни немає (F-19)', async () => {
    serve({ grants: { 'Project:7': 'Read' }, permissions: [], status: 'Active' });
    render(wrap(<ProjectSettingsPage projectId={7} view="general" />));

    await waitFor(() => expect(document.querySelector('[data-setting-row="window"]')).not.toBeNull());
    await waitFor(() => expect(document.querySelector('[data-setting-row="stream-rules"]')).not.toBeNull());
    for (const action of Actions) expect(button(action), action).toBeNull();
  });

  it('каталог en має підписи груп і короткі кнопки рядків', () => {
    const catalog = readSeedEnCatalog();
    for (const key of ['group.periods', 'group.closePolicy', 'group.yearEnd', 'group.zoneArchive', 'group.piData', 'change', 'edit', 'manage'])
      expect(catalog, key).toContain(`projects.general.${key}'`);
  });
});
