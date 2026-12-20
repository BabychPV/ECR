import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { renderWithMantine } from '@/test/render';

/**
 * "Period": while the field is in focus, it holds EXACTLY what was typed - the external `value` does not
 * write into it.
 *
 * ⛔ Live stand (2026-09-24, `drop-repro.mjs`, 5 of 5): on `/` Ctrl+A, Delete and
 * typing `202608` gave `202608202609` in the field. The period autoselect appended
 * `202609` to a field the person was already typing in - and the field accepted it, because
 * the draft "went stale" when `value` changed. Here this is reproduced without the page:
 * between keystrokes `value` changes from outside (the URL echo `null`, then
 * the "autoselect" `202609`, then a late echo of an intermediate value).
 *
 * ⛔ Mutation proof (verified): in `useFieldDraft.ts` replace
 * `if (!focused) setValue(external)` with `setValue(external)` - i.e.
 * restore writing the external value into the field while typing - both
 * first cases go red (the field has `202609…`/`202512`, not what was typed).
 */

afterEach(() => {
  cleanup();
});

const periodInput = (): HTMLInputElement =>
  screen.getByRole<HTMLInputElement>('textbox', { name: '⟦documents.period⟧' });

describe('PeriodPicker: зовнішній value не перебиває набір', () => {
  it('очистити → ззовні підставили 202609 → набір 202608 дає в полі рівно 202608', async () => {
    const onChange = vi.fn();
    const user = userEvent.setup();
    const { rerender } = renderWithMantine(<PeriodPicker value={202609} onChange={onChange} />);
    const input = periodInput();

    await user.clear(input);
    expect(onChange.mock.calls).toEqual([[null]]);

    // The URL echo (`null`), followed by the autoselect of the current period.
    rerender(<PeriodPicker value={null} onChange={onChange} />);
    rerender(<PeriodPicker value={202609} onChange={onChange} />);
    expect(input.value).toBe('');

    await user.type(input, '2026');
    // A late external value in the middle of typing.
    rerender(<PeriodPicker value={202512} onChange={onChange} />);
    await user.type(input, '08');

    expect(input.value).toBe('202608');
    expect(onChange.mock.calls.at(-1)).toEqual([202608]);
  });

  it('повний набір, а value ще старе (адреса запізнюється) — поле лишає набране й після blur', async () => {
    const onChange = vi.fn();
    const user = userEvent.setup();
    const { rerender } = renderWithMantine(<PeriodPicker value={202512} onChange={onChange} />);
    const input = periodInput();

    await user.type(input, '202608', { initialSelectionStart: 0, initialSelectionEnd: input.value.length });
    // The echo has not arrived yet, but "something old" has arrived from outside.
    rerender(<PeriodPicker value={202511} onChange={onChange} />);
    expect(input.value).toBe('202608');

    // Out of focus the field shows the human name of the typed key (not "202511" from the late value).
    fireEvent.blur(input);
    expect(input.value).toBe('August 2026');
    expect(onChange.mock.calls).toEqual([[202608]]);

    // And now the URL caught up - the same value, the field unchanged.
    rerender(<PeriodPicker value={202608} onChange={onChange} />);
    expect(input.value).toBe('August 2026');
  });

  it('поле НЕ у фокусі — зміна value ззовні (навігація, «Назад») видна одразу', () => {
    const { rerender } = renderWithMantine(<PeriodPicker value={202609} onChange={vi.fn()} />);

    act(() => {
      rerender(<PeriodPicker value={202610} onChange={vi.fn()} />);
    });

    // The name in the interface language in the field itself; there is no technical key on screen.
    expect(periodInput().value).toBe('October 2026');
    expect(screen.queryByText('202610')).toBeNull();
  });
});
