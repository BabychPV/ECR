import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { loadCatalog, setLanguage } from '@/shared/i18n';
import { PeriodPicker } from '@/shared/ui/PeriodPicker';
import { renderWithMantine } from '@/test/render';

/**
 * The period picker field shows the HUMAN name of the month in the interface language ("October 2026" /
 * "October 2026" in Russian / "October 2026" in Kazakh), not the technical key `202610`, and without duplicating it in a label.
 * The key stays the value for the API (`onChange`) and is visible only when editing.
 * The formatter is the same as in `A2-10` (`formatMonthYear` via `formatPeriodKey`).
 */

const Catalogs: Record<string, Record<string, string>> = {
  ru: { 'periods.monthOf': '{month} {year}', 'periods.month.10': 'Октябрь' },
  kz: { 'periods.monthOf': '{month} {year}', 'periods.month.10': 'Қазан' },
};

beforeAll(async () => {
  for (const lang of ['ru', 'kz']) {
    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(
          new Response(JSON.stringify({ languageCode: lang, revision: 1, strings: Catalogs[lang] }), {
            status: 200,
            headers: { 'Content-Type': 'application/json', ETag: `"public-${lang}-1"` },
          }),
        ),
      ),
    );
    await loadCatalog(lang, 'public');
    vi.unstubAllGlobals();
  }
  // `loadCatalog` makes the loaded language active: without a reset the first test in
  // shuffled order (`--sequence.shuffle`) starts with `kz`, not with `en`.
  setLanguage('en');
});

afterEach(() => {
  cleanup();
  setLanguage('en');
});

afterAll(() => {
  setLanguage('en');
  localStorage.clear();
});

const field = (): HTMLInputElement =>
  screen.getByRole<HTMLInputElement>('textbox', { name: '⟦documents.period⟧' });

describe('PeriodPicker: людська назва в полі', () => {
  it.each([
    ['en', 'October 2026'],
    ['ru', 'Октябрь 2026'],
    ['kz', 'Қазан 2026'],
  ])('%s: поле показує «%s», а не 202610', (language, expected) => {
    setLanguage(language);
    renderWithMantine(<PeriodPicker value={202610} onChange={vi.fn()} />);

    expect(field().value).toBe(expected);
    expect(screen.queryByDisplayValue('202610')).toBeNull();
    // Without duplication: the name is only in the field, there is no separate label text.
    expect(screen.queryByText(expected)).toBeNull();
  });

  it('ключ лишається значенням: у фокусі видно назву, набір YYYYMM замінює її й віддає число (UI-13)', async () => {
    const onChange = vi.fn();
    const user = userEvent.setup();
    renderWithMantine(<PeriodPicker value={202610} onChange={onChange} />);

    await user.click(field());
    // ⛔ UI-13: in focus the person sees the name, not the technical `202610`.
    expect(field().value).toBe('October 2026');

    await user.type(field(), '202611', { initialSelectionStart: 0, initialSelectionEnd: field().value.length });
    // While the user is typing, the field shows what was typed.
    expect(field().value).toBe('202611');
    expect(onChange).toHaveBeenLastCalledWith(202611);

    await user.tab();
    expect(field().value).toBe('November 2026');
  });

  it('клавіатура: Tab веде ‹ → вибір місяця → поле → ›; у полі й у фокусі назва', async () => {
    const user = userEvent.setup();
    renderWithMantine(<PeriodPicker value={202610} onChange={vi.fn()} />);

    await user.tab();
    expect(document.activeElement).toBe(screen.getByRole('button', { name: '⟦period.previous⟧' }));
    await user.tab();
    expect(document.activeElement).toBe(screen.getByRole('button', { name: '⟦period.choose⟧' }));
    await user.tab();
    expect(document.activeElement).toBe(field());
    expect(field().value).toBe('October 2026');
    await user.tab();
    expect(document.activeElement).toBe(screen.getByRole('button', { name: '⟦period.next⟧' }));
  });

  it('один сегментований контрол (макет): ‹ поле › в одній групі з ім\'ям, без видимого підпису «Period»', () => {
    renderWithMantine(<PeriodPicker value={202610} onChange={vi.fn()} />);

    const group = screen.getByRole('group', { name: '⟦period.group⟧' });
    for (const name of ['⟦period.previous⟧', '⟦period.next⟧']) {
      expect(group.contains(screen.getByRole('button', { name }))).toBe(true);
    }
    expect(group.contains(field())).toBe(true);
    expect(screen.queryByText('⟦documents.period⟧')).toBeNull();
  });
});
