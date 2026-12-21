import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { ProjectSettingsPage } from '@/pages/admin/ProjectSettingsPage';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149, group "reset after success → button disabled": "Change time zone" of a project draft that has closed
 * (still in the DOM) or is still waiting for a re-read does not send `PUT …/timezone` a second time.
 *
 * Probe on the REAL settings page (the dialog owner): window 2 — `await refresh()` (projects, then
 * the calendar), the dialog is open, `loading={changeTimeZone.isPending}` (disabled); window 3 —
 * `newTimeZoneId = null` → `disabled`, the handler is silent too (`if (newTimeZoneId !== null)`). CLOSED.
 *
 * F13: the path "selected, Cancel" on base 0c1ec8ad9 was OPEN — "Cancel" does not reset the zone, the dialog is always mounted,
 * a click on the button of a closed `Modal` sent `PUT …/timezone`. The guard in the handler: `if (!changingTimeZone || …) return`.
 * Mutation proof: without `!changingTimeZone ||` the second test goes red (`expected [ 'PUT …/timezone' ] to deeply equal []`).
 *
 * ⚠ The time zone list is replaced with a single value (rendering ~600 options in jsdom takes minutes).
 */

vi.mock('@/features/projects/timeZones', () => ({ timeZones: () => ['Asia/Atyrau'] }));

function read(url: string): unknown {
  if (url.endsWith('/api/v1/me')) {
    return {
      userId: 1,
      userName: 'admin',
      language: 'en',
      permissions: ['Project.Manage'],
      isSimulation: false,
      denies: [],
      grants: { 'Project:7': 'Manage' },
      mustChangePassword: false,
      simulatedForUserId: null,
    };
  }
  if (url.endsWith('/api/v1/projects')) {
    return {
      items: [{ id: 7, code: 'PRJ-7', status: 'Draft', periodKind: 'Monthly', periodCount: 12, currentPeriodId: null, timeZoneId: 'Asia/Aqtau' }],
      nextCursor: null,
      totalCount: 1,
    };
  }
  if (url.endsWith('/api/v1/projects/7/periods')) {
    return { projectId: 7, periodKind: 'Monthly', currentPeriodMode: 'Auto', timeZoneId: 'Asia/Aqtau', policy: { id: 1, code: 'ECR-Standard', openOffsetDays: 0, graceOffsetDays: 15, hardCloseOffsetDays: 45, yearGraceOffsetDays: 45 }, periods: [] };
  }
  // ✎ 15.12: the "Next-year project" section now contains the year-rollover recipients editor (the project list and roles).
  if (url.endsWith('/api/v1/projects/7/rollover/recipients')) {
    return { projectId: 7, recipients: [], effectiveSource: 'Owner', effective: [], mailConfigured: true };
  }
  if (url.endsWith('/api/v1/roles/approvers')) return [];

  return null;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B149: ProjectSettingsPage — один PUT …/timezone на відкриття', () => {
  it('подвійний клік, очікування перечитування і закритий діалог — рівно один PUT', async () => {
    const server = holdWrites({ read, write: () => ({ status: 204 }) });
    const gate = gateReads();
    renderKeepMounted(<ProjectSettingsPage projectId={7} />, '/admin/projects?projectId=7');

    fireEvent.click(await screen.findByRole('button', { name: '⟦periods.timezoneChange⟧' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('textbox', { name: /periods\.timeZone/ }));
    fireEvent.click(await screen.findByRole('option', { name: 'Asia/Atyrau', hidden: true }));
    const change = within(dialog).getByRole('button', { name: '⟦periods.timezoneChange⟧' });
    await waitFor(() => {
      expect(change).toHaveProperty('disabled', false);
    });

    await probeThreeWindows({
      server,
      gate,
      button: () => change,
      isOpen: () => screen.queryByRole('dialog') !== null,
      expected: ['PUT /api/v1/projects/7/timezone'],
      awaitedRead: '/api/v1/projects',
    });
    expect(server.bodies).toEqual([{ timeZoneId: 'Asia/Atyrau' }]);
  });

  it('пояс вибрано, «Cancel» — кнопка закритого діалогу (ще в DOM) нічого не шле', async () => {
    const server = holdWrites({ read, write: () => ({ status: 204 }) });
    renderKeepMounted(<ProjectSettingsPage projectId={7} />, '/admin/projects?projectId=7');

    fireEvent.click(await screen.findByRole('button', { name: '⟦periods.timezoneChange⟧' }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('textbox', { name: /periods\.timeZone/ }));
    fireEvent.click(await screen.findByRole('option', { name: 'Asia/Atyrau', hidden: true }));
    const change = within(dialog).getByRole('button', { name: '⟦periods.timezoneChange⟧' });
    await waitFor(() => {
      expect(change).toHaveProperty('disabled', false);
    });

    fireEvent.click(within(dialog).getByRole('button', { name: /common\.cancel/ }));
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
    expect(change.isConnected).toBe(true);
    fireEvent.click(change);
    await settle();
    expect(server.sent).toEqual([]);
  });
});
