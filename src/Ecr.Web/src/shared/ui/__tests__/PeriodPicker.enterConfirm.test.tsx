import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { renderWithMantine } from '@/test/render';

/**
 * A4-02 (acceptance №4): after Enter the picker behaves the SAME on all screens - the field releases focus and
 * shows the period name. Before this happened only on DocumentPage (the content was remounted), while on
 * the document list, in slices and in the campaign the field stayed in focus with the key `202610` until Tab.
 *
 * ⛔ Mutation proof (verified): remove `onKeyDown` in `PeriodPicker` - all "Enter" cases go red
 * (the field is in focus and shows the key).
 *
 * Consumers are modelled in the way they hold the value: state in the parent (document list,
 * campaign, slices - `useUrlNumber`), `value ?? previous` (DocumentPage, dialogs), and the project periodicity.
 */

afterEach(() => {
  cleanup();
});

const periodInput = (): HTMLInputElement =>
  screen.getByRole<HTMLInputElement>('textbox', { name: '⟦documents.period⟧' });

/** Controlled consumer: the value is in the parent state (like the URL in lists). */
function Controlled({ keepOnClear = false, periodKind }: { keepOnClear?: boolean; periodKind?: string }): JSX.Element {
  const [period, setPeriod] = useState<number | null>(202609);

  return (
    <PeriodPicker
      value={period}
      periodKind={periodKind}
      onChange={(next) => setPeriod(keepOnClear ? (next ?? period) : next)}
    />
  );
}

describe('PeriodPicker: Enter підтверджує — blur і назва', () => {
  it('керований споживач (список документів / зрізи / кампанія): Enter після набору → фокус вийшов, назва', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Controlled />);
    const input = periodInput();

    await user.click(input);
    await user.keyboard('202610');
    expect(document.activeElement).toBe(input);
    expect(input.value).toBe('202610');

    await user.keyboard('{Enter}');

    expect(document.activeElement).not.toBe(input);
    expect(input.value).toBe('October 2026');
  });

  it('споживач `value ?? попереднє` (DocumentPage, діалоги): Enter → blur і назва', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Controlled keepOnClear />);
    const input = periodInput();

    await user.click(input);
    await user.keyboard('202508{Enter}');

    expect(document.activeElement).not.toBe(input);
    expect(input.value).toBe('August 2025');
  });

  it('квартальний проєкт: Enter → blur і назва кварталу', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Controlled periodKind="Quarterly" />);
    const input = periodInput();

    await user.click(input);
    await user.keyboard('202603{Enter}');

    expect(document.activeElement).not.toBe(input);
    expect(input.value).not.toBe('202603');
    expect(input.value.length).toBeGreaterThan(0);
  });

  it('Enter без змін (поле лише відкрите, значення повне) теж знімає фокус і лишає назву', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Controlled />);
    const input = periodInput();

    await user.click(input);
    // UI-13: in focus the field keeps the name selected (the first digit replaces it with the key) - the key is not shown.
    expect(input.value).toBe('September 2026');
    await user.keyboard('{Enter}');

    expect(document.activeElement).not.toBe(input);
    expect(input.value).toBe('September 2026');
  });

  it('неповний набір: Enter нічого не підтверджує — фокус лишається, onChange не кличеться', async () => {
    const onChange = vi.fn();
    const user = userEvent.setup();
    renderWithMantine(<PeriodPicker value={202609} onChange={onChange} />);
    const input = periodInput();

    await user.click(input);
    await user.keyboard('2026{Enter}');

    expect(document.activeElement).toBe(input);
    expect(input.value).toBe('2026');
    expect(onChange).not.toHaveBeenCalled();
  });

  it('після Enter кнопка › далі крокує від підтвердженого періоду', async () => {
    const user = userEvent.setup();
    renderWithMantine(<Controlled />);
    const input = periodInput();

    await user.click(input);
    await user.keyboard('202610{Enter}');
    expect(document.activeElement).not.toBe(input);

    await user.click(screen.getByRole('button', { name: '⟦period.next⟧' }));
    expect(periodInput().value).toBe('November 2026');
  });
});
