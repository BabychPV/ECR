import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen } from '@testing-library/react';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { renderWithMantine } from '@/test/render';

/**
 * `X-34`: quarter 202504 in the period picker was labelled «April 2025», and the › arrow
 * led to 202505 — a period that does not exist in a quarterly project. `Sequence` is
 * the period number within the year, not the month (`R-A6`).
 *
 * ⚠ Without `periodKind` the behaviour is the same monthly one (`PeriodPicker.test.tsx`):
 * the prop is added, not changed.
 */

afterEach(() => {
  cleanup();
});

describe('PeriodPicker: періодичність проєкту', () => {
  it('квартальний проєкт — «четвертий квартал», а не квітень', () => {
    renderWithMantine(<PeriodPicker value={202504} onChange={vi.fn()} periodKind="Quarterly" />);

    // ⛔ The mutation «ignore `periodKind`» returns «April 2025».
    expect(screen.getByDisplayValue('⟦periods.quarterOf (quarter=4, year=2025)⟧')).toBeTruthy();
    expect(screen.queryByDisplayValue('April 2025')).toBeNull();
  });

  it('квартальний проєкт — › з четвертого кварталу веде в перший наступного року', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={202504} onChange={onChange} periodKind="Quarterly" />);

    fireEvent.click(screen.getByRole('button', { name: '⟦period.next⟧' }));

    // ⛔ A monthly step would give 202505 — there is no such period in the project.
    expect(onChange).toHaveBeenCalledWith(202601);
  });

  it('квартальний проєкт — ‹ з першого кварталу веде в четвертий попереднього року', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={202601} onChange={onChange} periodKind="Quarterly" />);

    fireEvent.click(screen.getByRole('button', { name: '⟦period.previous⟧' }));

    expect(onChange).toHaveBeenCalledWith(202504);
  });

  it('без periodKind — як і було, місяць', () => {
    renderWithMantine(<PeriodPicker value={202504} onChange={vi.fn()} />);

    expect(screen.getByDisplayValue('April 2025')).toBeTruthy();
  });
});
