import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { testTheme } from '@/test/render';
import { AssignmentsMatrix, type MatrixActions } from '../AssignmentsMatrix';
import { assignment } from './fixture';

/**
 * ✎ access-gaps AC-19: the handover of a disabled issuer (R7 — does not apply) is not hidden: the row says so with a word, and the one who issues
 * handovers sees the re-bind button; view only — a mark without a button; an active issuer — nothing.
 */
afterEach(cleanup);

const orphan = assignment({ id: 7, slice: { monthNumber: 4 }, issuerActive: false, delegatedByDisplayName: 'Gone Hryhorii' });
const alive = assignment({ id: 8, slice: { monthNumber: 5 }, issuerActive: true });

function draw(actions: MatrixActions | undefined): void {
  render(
    <MantineProvider theme={testTheme}>
      <AssignmentsMatrix view="months" assignments={[orphan, alive]} actions={actions} />
    </MantineProvider>,
  );
}

describe('AssignmentsMatrix — видавець вимкнений', () => {
  it('позначає лише передачу вимкненого видавця і переприв’язує її однією кнопкою', () => {
    const onReassignIssuer = vi.fn();
    draw({ onValidate: vi.fn(), onReturn: vi.fn(), onRemove: vi.fn(), onReassignIssuer });

    const marks = screen.getAllByTestId('assignment-issuer-inactive');
    expect(marks).toHaveLength(1);
    expect(marks[0]?.closest('tr')?.getAttribute('data-assignment-id')).toBe('7');
    expect(marks[0]?.textContent).toContain('⟦editAssign.issuerInactive (issuer=Gone Hryhorii)⟧');

    fireEvent.click(screen.getByRole('button', { name: '⟦editAssign.reassignIssuer⟧' }));
    expect(onReassignIssuer).toHaveBeenCalledWith(orphan);
  });

  it('лише перегляд: позначка є, кнопки немає', () => {
    draw(undefined);
    expect(screen.getAllByTestId('assignment-issuer-inactive')).toHaveLength(1);
    expect(screen.queryByRole('button', { name: '⟦editAssign.reassignIssuer⟧' })).toBeNull();
  });
});
