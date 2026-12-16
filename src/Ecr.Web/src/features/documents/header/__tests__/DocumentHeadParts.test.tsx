import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { mantineProviderProps } from '@/shared/theme/provider';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Themes } from '@/test/__tests__/a11yFixtures';
import { MonthHead, MonthStrip, NextStepLine, StatusLegend } from '../DocumentHeadParts';

/**
 * ✎ doc-header-redesign AC-1 (макет v5): колір = стан — чип, смужка й легенда беруть ОДНУ клітинку палітри (`data-cell`), а
 * стан названо й текстом (чип, легенда) чи в `aria-label` (смужка), не лише кольором; вибраний місяць — `aria-pressed`.
 */
const Months = [
  { periodKey: 202601, status: 'Approved' },
  { periodKey: 202602, status: 'Submitted' },
  { periodKey: 202603, status: 'Rejected' },
  { periodKey: 202604, status: 'Draft' },
];

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function show(node: JSX.Element, scheme: 'light' | 'dark' = 'light'): HTMLElement {
  return render(
    <MantineProvider {...mantineProviderProps} forceColorScheme={scheme}>
      <main>
        <h1>Document</h1>
        {node}
      </main>
    </MantineProvider>,
  ).container;
}

describe('смужка місяців', () => {
  it('кожен місяць — кнопка зі станом у aria-label, колір = стан, вибраний — aria-pressed; клік вибирає місяць', () => {
    const onSelect = vi.fn();
    show(<MonthStrip months={Months} selected={202602} onSelect={onSelect} />);

    const strip = screen.getByTestId('document-month-strip');
    expect(strip.getAttribute('aria-label')).toBe('⟦document.strip.label (year=2026)⟧');
    const buttons = [...strip.querySelectorAll<HTMLButtonElement>('button')];
    expect(buttons.map((b) => b.getAttribute('data-cell'))).toEqual(['approved', 'submitted', 'returned', 'draft']);
    expect(buttons.map((b) => b.getAttribute('aria-pressed'))).toEqual(['false', 'true', 'false', 'false']);
    expect(buttons[2]!.getAttribute('aria-label')).toBe('⟦document.actionMonth.option (period=March 2026, status=⟦status.sheet.Rejected⟧)⟧');

    fireEvent.click(buttons[3]!);
    expect(onSelect).toHaveBeenCalledWith(202604);
  });

  it('місяців немає (стани ще не прийшли) — смужки немає, а не вигадані стани', () => {
    show(<MonthStrip months={[]} selected={null} onSelect={() => undefined} />);
    expect(screen.queryByTestId('document-month-strip')).toBeNull();
  });
});

describe('чип місяця і легенда — та сама палітра', () => {
  it('чип: «Month YYYY» + слово стану, клітинка — як у смужки', () => {
    show(<MonthHead periodKey={202603} status="Rejected" />);
    expect(screen.getByTestId('document-head-month').textContent).toBe('March 2026');
    const chip = screen.getByTestId('document-head-status');
    expect(chip.getAttribute('data-cell')).toBe('returned');
    expect(chip.textContent).toBe('⟦status.sheet.Rejected⟧');
  });

  it('назва аркуша — перед місяцем: «Dust Producing Activities · January 2026»; повна назва — у title (fx-month-state-partly)', () => {
    show(<MonthHead periodKey={202601} status="Submitted" sheetName="Dust Producing Activities" />);
    const sheet = screen.getByTestId('document-head-sheet');
    expect(sheet.textContent).toBe('Dust Producing Activities');
    expect(sheet.getAttribute('title')).toBe('Dust Producing Activities');
    expect(screen.getByTestId('document-head-month').textContent).toBe('January 2026');
    expect(screen.getByTestId('document-head-status').getAttribute('data-status')).toBe('Submitted');
    expect(screen.getByTestId('document-head-title').textContent).toBe('Dust Producing Activities · January 2026');
  });

  it('копія аркуша — назва копії (та сама, що на вкладці)', () => {
    show(<MonthHead periodKey={202601} status="Draft" sheetName="Stationary (copy 2)" />);
    expect(screen.getByTestId('document-head-sheet').textContent).toBe('Stationary (copy 2)');
  });

  it('довга назва — обрізається трикрапкою (CSS), повний текст у title, місяць і стан лишаються', () => {
    const long = 'Very long sheet name '.repeat(8).trim();
    show(<MonthHead periodKey={202601} status="Submitted" sheetName={long} />);
    const sheet = screen.getByTestId('document-head-sheet');
    expect(sheet.textContent).toBe(long);
    expect(sheet.getAttribute('title')).toBe(long);
    expect(sheet.className).toContain('ecr-head-sheet');
    expect(screen.getByTestId('document-head-month').textContent).toBe('January 2026');
  });

  it('без назви аркуша — як було: лише місяць', () => {
    show(<MonthHead periodKey={202601} status="Submitted" />);
    expect(screen.queryByTestId('document-head-sheet')).toBeNull();
    expect(screen.getByTestId('document-head-title').textContent).toBe('January 2026');
  });

  it('стан невідомий — порожній чип без кольору стану', () => {
    show(<MonthHead periodKey={202603} status={null} />);
    const chip = screen.getByTestId('document-head-status');
    expect(chip.getAttribute('data-cell')).toBe('unknown');
    expect(chip.textContent).toBe('');
  });

  it('легенда: Draft / Submitted / Returned / Approved — словом і клітинкою палітри', () => {
    show(<StatusLegend />);
    const items = [...screen.getByTestId('document-month-legend').querySelectorAll('[data-legend-state]')];
    expect(items.map((i) => i.querySelector('[data-cell]')?.getAttribute('data-cell'))).toEqual(['draft', 'submitted', 'returned', 'approved']);
    expect(items.map((i) => i.textContent)).toEqual([
      '⟦status.sheet.Draft⟧',
      '⟦status.sheet.Submitted⟧',
      '⟦status.sheet.Rejected⟧',
      '⟦status.sheet.Approved⟧',
    ]);
  });
});

describe('легенда — popup на місяці (fx-dochead-legend-popup)', () => {
  it('hover на місяці показує легенду зі статусом цього місяця виділеним; aria-describedby; Esc закриває', async () => {
    show(<MonthStrip months={Months} selected={202602} onSelect={() => undefined} />);
    expect(screen.queryByRole('tooltip')).toBeNull();

    const march = screen.getByTestId('document-month-strip').querySelectorAll('button')[2]!;
    await userEvent.hover(march);
    const popup = await screen.findByRole('tooltip');
    expect(popup.querySelectorAll('[data-legend-state]')).toHaveLength(4);
    const active = popup.querySelectorAll('[data-active="true"]');
    expect(active).toHaveLength(1);
    expect(active[0]!.getAttribute('data-legend-state')).toBe('Rejected');
    expect(march.getAttribute('aria-describedby')).toBe(popup.id);

    await userEvent.keyboard('{Escape}');
    await waitFor(() => expect(screen.queryByRole('tooltip')).toBeNull());
  });

  it('клік мишею на місяці закриває легенду, і вона не лишається, поки вказівник на місяці; відведення — теж закриває', async () => {
    const onSelect = vi.fn();
    show(<MonthStrip months={Months} selected={null} onSelect={onSelect} />);
    const april = screen.getByTestId('document-month-strip').querySelectorAll('button')[3]!;
    await userEvent.hover(april);
    await screen.findByTestId('document-month-legend-popup');
    await userEvent.click(april);
    expect(onSelect).toHaveBeenCalledWith(202604);
    await waitFor(() => expect(screen.queryByTestId('document-month-legend-popup')).toBeNull());
    await userEvent.unhover(april);
    expect(screen.queryByTestId('document-month-legend-popup')).toBeNull();
  });

  it('focus (Tab) теж показує легенду, blur — закриває', async () => {
    show(<MonthStrip months={Months} selected={null} onSelect={() => undefined} />);
    const january = screen.getByTestId('document-month-strip').querySelectorAll('button')[0]!;
    await userEvent.tab();
    const popup = await screen.findByRole('tooltip');
    expect(popup.querySelector('[data-active="true"]')?.getAttribute('data-legend-state')).toBe('Approved');
    expect(document.activeElement).toBe(january);
    await userEvent.click(document.body);
    await waitFor(() => expect(screen.queryByRole('tooltip')).toBeNull());
  });
});
describe('рядок «Next step»', () => {
  it('заголовок + речення; «Open issues» — лише коли проблеми є', () => {
    const { rerender } = render(
      <MantineProvider>
        <NextStepLine step={{ kind: 'decision', text: 'decide' }} issues={false} />
      </MantineProvider>,
    );
    const line = screen.getByTestId('document-next-step');
    expect(line.textContent).toBe('⟦document.next.title.decision⟧⟦document.next.decide⟧');
    expect(screen.queryByTestId('document-next-step-issues')).toBeNull();

    rerender(
      <MantineProvider>
        <NextStepLine step={{ kind: 'next', text: 'submit' }} issues />
      </MantineProvider>,
    );
    expect(screen.getByTestId('document-next-step-issues').textContent).toBe('⟦document.next.openIssues⟧');
  });

  it('дії ще вантажаться — рядок на місці (завантаження), без вигаданого кроку', () => {
    render(
      <MantineProvider>
        <NextStepLine step={null} issues={false} />
      </MantineProvider>,
    );
    expect(screen.getByTestId('document-next-step').getAttribute('data-next-kind')).toBeNull();
  });
});

describe('axe — обидві теми', () => {
  it.each(Themes)('тема %s', async (scheme) => {
    const container = show(
      <>
        <MonthHead periodKey={202602} status="Submitted" />
        <MonthStrip months={Months} selected={202602} onSelect={() => undefined} />
        <NextStepLine step={{ kind: 'next', text: 'submit' }} issues />
        <StatusLegend />
      </>,
      scheme,
    );
    const violations = await findViolations(container);
    expect(violations, describeViolations(violations)).toEqual([]);
  });
});
