import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import type { EffectiveAccessView } from '@/api/types';
import { EffectiveAccessPanel } from '@/features/security/EffectiveAccessPanel';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Shell, Themes, createScanClient, settleQueries } from '@/test/__tests__/a11yFixtures';

/**
 * The effective-access cross-section (`ФВ-6.16`, `D-220`) — axe with no blocking violations in both themes (`ФВ-14.16`).
 *
 * ⚠ The `/admin/security` route is scanned with the access dialog closed, and the cross-section is drawn only after
 * "Explain" — i.e. no existing run has seen it. Here — the richest state: a sheet with a project,
 * a warning about the document state, a denial, unknown groups and contributions with "inherited from".
 *
 * ⛔ Mutation proof (locally, 2026-10-02): remove `label` in `NumberInput` "effectiveAccess.projectId"
 * → red `critical · label` in both themes.
 */
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const View: EffectiveAccessView = {
  userId: 7,
  userName: 'ivanov',
  resource: 'Sheet:5',
  level: 'None',
  isDenied: true,
  denyReason: 'Deny',
  groupsFromTicket: false,
  caveat: 'DocumentStateNotConsidered',
  projectId: 3,
  contributions: [
    { source: 'Grant', roleCode: 'Prj', principalSid: null, permissionCode: null, level: 'Read', isDeny: false, scope: 'InScope', counted: true, inheritedFrom: 'Project:3' },
    { source: 'Grant', roleCode: 'Blk', principalSid: 'S-1-5-21-1', permissionCode: null, level: 'Read', isDeny: true, scope: 'Unscoped', counted: true, inheritedFrom: null },
    { source: 'Permission', roleCode: 'Old', principalSid: null, permissionCode: 'Document.View', level: 'Read', isDeny: false, scope: 'Expired', counted: false, inheritedFrom: null },
  ],
} as EffectiveAccessView;

describe('Розріз effective-access — axe без блокуючих порушень', () => {
  it.each(Themes)('тема %s: аркуш із застереженням, забороною і внесками', async (scheme) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(JSON.stringify(View), { status: 200, headers: { 'Content-Type': 'application/json' } }),
      ),
    );

    const client = createScanClient();
    const { container } = render(
      <Shell colorScheme={scheme} client={client}>
        <EffectiveAccessPanel userId={7} />
      </Shell>,
    );

    // ⚠ Fields by order, not by label: otherwise the "no label" mutation would fail on field lookup, not
    // on axe, and the proof would not be about that.
    fireEvent.change(container.querySelector('select') as HTMLSelectElement, { target: { value: 'Sheet' } });
    const [resourceId, projectId] = Array.from(container.querySelectorAll('input'));
    fireEvent.change(resourceId as HTMLInputElement, { target: { value: '5' } });
    fireEvent.change(projectId as HTMLInputElement, { target: { value: '3' } });
    fireEvent.click(screen.getByRole('button', { name: /effectiveAccess\.explain/ }));

    await waitFor(() => expect(screen.getByTestId('effective-access-caveat')).toBeDefined());
    await settleQueries(client);
    expect(screen.getAllByRole('row')).toHaveLength(4);

    const violations = await findViolations(container);
    expect(violations, describeViolations(violations)).toHaveLength(0);
  });
});
