import { describe, it, expect } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { AccessDiagnosticsView } from '@/api/types';
import { AccessDiagnosticsPanel } from '@/features/security/AccessDiagnosticsPanel';

/**
 * The "My groups" panel (`H-21`).
 *
 * ⛔ What is checked is not the presentation but exactly what distinguishes the panel from
 * the silence it cures: a SID that gave NOTHING must be on screen. A panel
 * that shows only matches is empty for a person without rights — i.e. the same
 * empty screen, just under another name.
 */
const Empty: AccessDiagnosticsView = {
  userId: 4,
  userName: 'ivanov',
  provider: 'Windows',
  principalSid: 'S-1-5-21-100-200-300-500',
  groupsFromTicket: true,
  groups: [],
  unmatchedSids: [],
  personalRoleCodes: [],
  effectiveRoleCodes: [],
  expiredRoleCodes: [],
  groupAssignmentsInSystem: [],
};

function show(view: AccessDiagnosticsView): void {
  render(
    <MantineProvider>
      <AccessDiagnosticsPanel view={view} />
    </MantineProvider>,
  );
}

describe('Діагностика доступу', () => {
  it('показує SID, який НЕ дав жодної ролі', () => {
    show({
      ...Empty,
      groups: [
        { sid: 'S-1-5-21-1001', matched: true, roleCodes: ['DataEntry'] },
        { sid: 'S-1-5-21-1002', matched: false, roleCodes: [] },
      ],
      unmatchedSids: ['S-1-5-21-1002'],
      effectiveRoleCodes: ['DataEntry'],
    });

    // ⛔ The main assertion of the step: the miss itself is the answer to "why do I
    // have no access" — it is taken to the AD department.
    expect(screen.getByText('S-1-5-21-1002')).toBeDefined();
    expect(screen.getByText('S-1-5-21-1001')).toBeDefined();

    const alerts = screen.getAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('myGroups.unmatched');
  });

  it('заголовок незіставлених груп отримує кількість, а не лишає сирий {count} (Y4-01)', () => {
    show({
      ...Empty,
      groups: [
        { sid: 'S-1-5-21-1001', matched: true, roleCodes: ['DataEntry'] },
        { sid: 'S-1-5-21-1002', matched: false, roleCodes: [] },
        { sid: 'S-1-5-21-1003', matched: false, roleCodes: [] },
      ],
      unmatchedSids: ['S-1-5-21-1002', 'S-1-5-21-1003'],
      effectiveRoleCodes: ['DataEntry'],
    });

    // ⛔ The `{count}` placeholder exists only in the HEADING template (en/ru/kz). Without a catalogue
    // `t()` draws the parameters next to the key — so it is visible WHERE the number was passed.
    const text = screen.getAllByRole('alert').map((a) => a.textContent).join(' ');
    expect(text).toContain('myGroups.unmatchedTitle (count=2)');
    expect(text).not.toContain('myGroups.unmatchedHint (count=');
  });

  it('порожній перелік груп чужого запису ПОЯСНЮЄТЬСЯ, а не мовчить', () => {
    // ⛔ We do not have the ticket of another's session (`P-02`). Without an explanation the emptiness
    // would read as "the person is in no groups" — an untruth that a screen
    // against silence has no right to allow.
    show({ ...Empty, groupsFromTicket: false });

    const alerts = screen.getAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('myGroups.notMine');
  });

  it('квиток без жодного SID групи названий окремо від «немає ролей»', () => {
    show(Empty);

    const alerts = screen.getAllByRole('alert');
    expect(alerts.map((a) => a.textContent).join(' ')).toContain('myGroups.noSids');
  });

  it('підміна, що скінчилася, названа окремо від відсутності ролі', () => {
    show({
      ...Empty,
      groups: [{ sid: 'S-1-5-21-1001', matched: false, roleCodes: [] }],
      unmatchedSids: ['S-1-5-21-1001'],
      expiredRoleCodes: ['Approver'],
    });

    // "The role existed, expired yesterday" is cured by extending the assignment;
    // "there was never a role" — by creating a new one.
    expect(screen.getByText(/myGroups\.expired/)).toBeDefined();
  });

  it('каталог груп показується лише тоді, коли сервер його віддав', () => {
    show({
      ...Empty,
      groupsFromTicket: false,
      groupAssignmentsInSystem: [{ sid: 'S-1-5-21-7777', roleCodes: ['Approver'] }],
    });

    expect(screen.getByText('S-1-5-21-7777')).toBeDefined();
  });

  // fx-admin-polish AC-5 (LOW): 20 role codes of a group are not repeated in the SID table and in "Effective roles".
  // Mutation: return `group.roleCodes.join(', ')` without a limit — red.
  it('довгий перелік ролей групи — числом, а не повтором усіх кодів; короткий — кодами', () => {
    const many = Array.from({ length: 20 }, (_, index) => `Role${String(index + 1)}`);
    show({
      ...Empty,
      groups: [
        { sid: 'S-1-5-21-1001', matched: true, roleCodes: many },
        { sid: 'S-1-5-21-1002', matched: true, roleCodes: ['A', 'B'] },
      ],
      effectiveRoleCodes: many,
    });

    const rows = screen.getAllByRole('row');
    const longRow = rows.find((row) => row.textContent?.includes('S-1-5-21-1001'));
    expect(longRow?.textContent).toContain('myGroups.rolesCount');
    expect(longRow?.textContent).not.toContain('Role1, Role2');
    expect(rows.find((row) => row.textContent?.includes('S-1-5-21-1002'))?.textContent).toContain('A, B');
    // The full list — once, in "Effective roles".
    expect(screen.getByText(many.join(', '))).toBeDefined();
  });
});
