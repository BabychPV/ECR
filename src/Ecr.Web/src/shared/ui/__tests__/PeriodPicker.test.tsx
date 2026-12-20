import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, screen } from '@testing-library/react';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { renderWithMantine } from '@/test/render';

/**
 * `PeriodPicker` (UI-06, `docs/build/DIRECTIVE-15-FRONTEND.md:129`; the same
 * item — `DIRECTIVE-14-UIUX.md` U.3).
 *
 * ⛔ Replaces the `NumberInput` labelled `Period: 202609` in `DocumentsPage` and
 * `DocumentPage` (`DIRECTIVE-14-UIUX.md:110-112`). BEHAVIOUR is checked:
 * (1) direct entry of `periodKey` works the same as in the old field — the same
 * `documents.period` label, the same `YYYYMM` number format;
 * (2) the arrows step by CALENDAR, not `periodKey ± 1` (`R-A6`) — December
 * leads to January of the next year, not to the invalid `…13`.
 */

afterEach(() => {
  cleanup();
});

describe('PeriodPicker: пряме введення periodKey — те саме поле, що й раніше', () => {
  it('має підпис `documents.period`, як замінений NumberInput', async () => {
    renderWithMantine(<PeriodPicker value={202609} onChange={vi.fn()} />);

    expect(await screen.findByLabelText('⟦documents.period⟧')).toBeTruthy();
  });

  it('дозволяє передати власний підпис (`label`)', () => {
    renderWithMantine(<PeriodPicker value={202609} onChange={vi.fn()} label="Custom" />);

    expect(screen.getByLabelText('Custom')).toBeTruthy();
  });

  it('уведене число потрапляє в onChange так само, як у старому полі', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={202512} onChange={onChange} />);

    fireEvent.change(screen.getByLabelText('⟦documents.period⟧'), {
      target: { value: '202601' },
    });

    expect(onChange).toHaveBeenCalledWith(202601);
  });

  it('порожнє поле дає `null`, а не старе значення — виклик сам вирішує, що робити далі', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={202609} onChange={onChange} />);

    fireEvent.change(screen.getByLabelText('⟦documents.period⟧'), { target: { value: '' } });

    expect(onChange).toHaveBeenCalledWith(null);
  });

  it('показує людську назву періоду мовою інтерфейсу в самому полі', () => {
    renderWithMantine(<PeriodPicker value={202609} onChange={vi.fn()} />);

    expect(screen.getByDisplayValue('September 2026')).toBeTruthy();
  });
});

describe('PeriodPicker: стрілки крокують КАЛЕНДАРЕМ (R-A6), не арифметикою periodKey', () => {
  it(
    'грудень → «вперед» → січень НАСТУПНОГО року (не 202513)',
    () => {
      const onChange = vi.fn();
      renderWithMantine(<PeriodPicker value={202512} onChange={onChange} />);

      fireEvent.click(screen.getByRole('button', { name: '⟦period.next⟧' }));

      /*
       * ⛔ Mutation proof: return `shiftPeriod` to `value + delta` —
       * the click would give `onChange(202513)` (invalid periodKey), and this line
       * would turn red. This is exactly the defect described by DIRECTIVE-14-UIUX.md:110-112 and
       * forbidden by R-A6.
       */
      expect(onChange).toHaveBeenCalledWith(202601);
      expect(onChange).not.toHaveBeenCalledWith(202513);
    },
  );

  it('січень → «назад» → грудень ПОПЕРЕДНЬОГО року (не 202600)', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={202601} onChange={onChange} />);

    fireEvent.click(screen.getByRole('button', { name: '⟦period.previous⟧' }));

    expect(onChange).toHaveBeenCalledWith(202512);
    expect(onChange).not.toHaveBeenCalledWith(202600);
  });

  it('звичайний крок усередині року — просто сусідній місяць', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={202605} onChange={onChange} />);

    fireEvent.click(screen.getByRole('button', { name: '⟦period.next⟧' }));
    expect(onChange).toHaveBeenCalledWith(202606);
  });

  it('період не обрано (`null`) — обидві стрілки вимкнені: крокувати нізвідки', () => {
    renderWithMantine(<PeriodPicker value={null} onChange={vi.fn()} />);

    expect(screen.getByRole('button', { name: '⟦period.previous⟧' })).toHaveProperty(
      'disabled',
      true,
    );
    expect(screen.getByRole('button', { name: '⟦period.next⟧' })).toHaveProperty('disabled', true);
  });

  it('клік по вимкненій стрілці не викликає onChange', () => {
    const onChange = vi.fn();
    renderWithMantine(<PeriodPicker value={null} onChange={onChange} />);

    fireEvent.click(screen.getByRole('button', { name: '⟦period.next⟧' }));

    expect(onChange).not.toHaveBeenCalled();
  });

  it('`disabled` вимикає й стрілки, і поле вводу', () => {
    renderWithMantine(<PeriodPicker value={202609} onChange={vi.fn()} disabled />);

    expect(screen.getByRole('button', { name: '⟦period.previous⟧' })).toHaveProperty(
      'disabled',
      true,
    );
    expect(screen.getByRole('button', { name: '⟦period.next⟧' })).toHaveProperty('disabled', true);
    expect(screen.getByLabelText('⟦documents.period⟧')).toHaveProperty('disabled', true);
  });
});

/**
 * Root of the defect `e2e/keyboardPath.spec.ts:39` (run 2026-09-22, 28/29,
 * `keyboardPath.spec.ts:101`): `page.getByLabel(/Period|Period/i).first()`
 * resolves NOT to the input field but to the «‹» button (`period.previous`). Both
 * arrow aria-labels also contain the substring «period» («Previous period»/«Next
 * period», `Sql/09-seed.sql:1214-1215`), and the test above (line 100-108) already
 * proves: when `value === null` (documents right after login, period not yet
 * chosen), BOTH arrows are disabled. A disabled element is not a «focusable
 * area» (HTML specification) — `target.focus()` on it does NOT move focus,
 * and the `expectFocusRing` check failed with «focus on <body>»: not because the field
 * is unreachable from the keyboard, but because the locator resolved to something other than the field.
 *
 * The same class of defect is already described in the file for `Password`
 * (`e2e/keyboardPath.spec.ts:256-261`): the password visibility toggle button also
 * had an aria-label with the substring «password». The fix is the same: narrow the search to
 * the `textbox` role — `NumberInput` renders `<input type="text">`
 * (role `textbox`), `ActionIcon` — `<button>` (role `button`), so the role
 * unambiguously rejects both arrows.
 */
describe('PeriodPicker: e2e/keyboardPath.spec.ts:101 — локатор поля не має плутати його зі стрілками', () => {
  it('getAllByLabelText(/period/i) без ролі повертає П\'ЯТЬ елементів, коли період не обрано', () => {
    renderWithMantine(<PeriodPicker value={null} onChange={vi.fn()} />);

    // ⛔ This is the trap the old e2e locator fell into: three elements, not
    // one — both arrows and the field at once match /period/i.
    // ⚠ The order of this array does NOT reproduce the DOM order (RTL first returns
    // elements found via association with `<label>`, and only then —
    // those found via `aria-label`), so index `[0]` is deliberately not
    // checked here: the next test takes the real DOM order directly.
    // ✎ UI-13: two more — the control group (`period.group`) and the grid button
    // (`period.choose`); the `textbox` role is still unambiguous.
    expect(screen.getAllByLabelText(/period/i)).toHaveLength(5);
    expect(screen.getAllByRole('textbox', { name: /period/i })).toHaveLength(1);
  });

  it('DOM-порядок: кнопка «previous» стоїть у документі ПЕРЕД полем — так само, як бачить Playwright getByLabel().first()', () => {
    renderWithMantine(<PeriodPicker value={null} onChange={vi.fn()} />);

    const previousButton = screen.getByRole('button', { name: '⟦period.previous⟧' });
    const field = screen.getByRole('textbox', { name: /period/i });

    // `DOCUMENT_POSITION_FOLLOWING`: `field` comes AFTER `previousButton` in the
    // document — this is the order in which Playwright walks the DOM for
    // `getByLabel(...).first()` (unlike `getAllByLabelText` above,
    // Playwright does not distinguish the source of the accessible name — only DOM order).
    const fieldFollowsButton = Boolean(
      previousButton.compareDocumentPosition(field) & Node.DOCUMENT_POSITION_FOLLOWING,
    );
    expect(fieldFollowsButton).toBe(true);
  });

  it('мутаційний доказ: перший у DOM-порядку елемент — вимкнена кнопка «previous», і вона НЕ приймає programmatic-фокус', () => {
    renderWithMantine(<PeriodPicker value={null} onChange={vi.fn()} />);

    // What `page.getByLabel(/Period|Period/i).first()` actually resolves to
    // before the fix: the first element with the substring «period» in its label in DOM order.
    const previousButton = screen.getByRole('button', { name: '⟦period.previous⟧' });
    expect(previousButton).toHaveProperty('disabled', true);

    expect(document.activeElement).toBe(document.body);
    previousButton.focus();

    // ⛔ A line that catches a regression of the test's own assumption: if the arrow
    // were accidentally made focusable (`disabled` removed without changing the cause
    // of the defect), `.focus()` would work, `activeElement` would change to
    // `previousButton`, and this comparison would turn red — signalling that
    // the scenario above no longer reproduces what the e2e caught ("focus on <body>").
    expect(document.activeElement).toBe(document.body);
    expect(document.activeElement).not.toBe(previousButton);
  });

  it('фікс: getByRole("textbox", {name: /period/i}) однозначно резолвиться в поле і приймає фокус', () => {
    renderWithMantine(<PeriodPicker value={null} onChange={vi.fn()} />);

    const field = screen.getByRole('textbox', { name: /period/i });
    expect(field).toBe(screen.getByLabelText('⟦documents.period⟧'));

    expect(document.activeElement).not.toBe(field);
    field.focus();

    // ⛔ Mutation proof: return the locator `e2e/keyboardPath.spec.ts:101`
    // to `getByLabel(...).first()` — the test above («mutation proof: first in
    // DOM order...») shows directly why this turns red: the first element in
    // DOM order is the disabled «previous» button, not this field, and focus
    // never reaches it programmatically.
    expect(document.activeElement).toBe(field);
  });
});
