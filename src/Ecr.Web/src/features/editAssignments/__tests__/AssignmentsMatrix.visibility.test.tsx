import { cleanup, render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { afterEach, describe, expect, it } from 'vitest';
import { testTheme } from '@/test/render';
import { AssignmentsMatrix } from '../AssignmentsMatrix';
import type { AssignmentRecipient } from '../types';
import { assignment } from './fixture';

/**
 * RC20 D-2: the matrix names an executor who does not see the document/sheet (`visibility: NotVisible`), - otherwise the owner
 * would think the handover works. `Visible` and `Unknown` (AD groups unknown) are not marked.
 */
function recipient(userId: number, displayName: string, visibility: NonNullable<AssignmentRecipient['visibility']>): AssignmentRecipient {
  return {
    userId,
    displayName,
    status: 'Assigned',
    isActive: true,
    filledAt: null,
    returnCount: 0,
    returnReason: null,
    returnedAt: null,
    visibility,
  };
}

afterEach(cleanup);

describe('AssignmentsMatrix — видимість виконавця', () => {
  it('позначає лише NotVisible і не плутає Visible та Unknown з відмовою', () => {
    const march = assignment({
      id: 5,
      slice: { monthNumber: 3 },
      recipients: [
        recipient(1, 'Visible Vira', 'Visible'),
        recipient(2, 'Hidden Hanna', 'NotVisible'),
        recipient(3, 'Unknown Ulas', 'Unknown'),
      ],
    });

    render(
      <MantineProvider theme={testTheme}>
        <AssignmentsMatrix view="months" assignments={[march]} actions={undefined} />
      </MantineProvider>,
    );

    const marks = screen.getAllByTestId('recipient-not-visible');
    expect(marks).toHaveLength(1);
    expect(marks[0]?.textContent).toContain('⟦editAssign.notVisible⟧');
    // The hint is available not only via title: the screen reader sees it as text.
    expect(within(marks[0] as HTMLElement).getByText('⟦editAssign.notVisibleHint⟧')).toBeDefined();
    // The mark stands next to Hidden Hanna, not next to the others.
    expect(marks[0]?.closest('div')?.textContent).toContain('Hidden Hanna');
  });
});
