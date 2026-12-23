import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { mantineProviderProps } from '@/shared/theme/provider';
import { describe as describeViolations, findViolations } from '@/test/a11y';
import { Themes } from '@/test/__tests__/a11yFixtures';
import { DueText, MonthHead, MonthStrip, ResultRow, RoleText, WarnRow } from '../DocumentHeadParts';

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
    expect(buttons[2]!.getAttribute('aria-label')).toBe('⟦document.actionMonth.option (period=March 2026, status=⟦documents.strip.returned⟧)⟧');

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

  it('no state (a month the table does not have) - no chip, not an empty frame', () => {
    show(<MonthHead periodKey={202603} status={null} />);
    expect(screen.getByTestId('document-head-month').textContent).toBe('March 2026');
    expect(screen.queryByTestId('document-head-status')).toBeNull();
  });

});

describe('doc-head-a2 (макет A″): смуга — назви місяців і знак стану', () => {
  it('кожна кнопка — коротка назва місяця + знак стану; Late з календаря; aria-label «May 2026 — Submitted»', () => {
    show(
      <MonthStrip
        months={[...Months, { periodKey: 202605, status: 'Draft' }]}
        selected={202602}
        onSelect={() => undefined}
        periods={[{ periodKey: 202605, state: 'Grace', graceEndsAt: null, endsAt: '2026-06-30T00:00:00Z' }]}
      />,
    );
    const buttons = [...screen.getByTestId('document-month-strip').querySelectorAll<HTMLButtonElement>('button')];
    expect(buttons.map((b) => b.querySelector('.ecr-month-strip-name')?.textContent)).toEqual(['Jan', 'Feb', 'Mar', 'Apr', 'May']);
    expect(buttons.map((b) => b.getAttribute('data-strip-cell'))).toEqual(['approved', 'submitted', 'returned', 'unknown', 'late']);
    expect(buttons.map((b) => b.querySelector('.ecr-month-strip-glyph')?.textContent ?? '')).toEqual(['✓', '●', '↩', '', '!']);
    expect(buttons[1]!.getAttribute('title')).toBe(buttons[1]!.getAttribute('aria-label'));
    // Календаря для квітня немає — стан аркуша словом («Draft»), а не «Unknown».
    expect(buttons[3]!.getAttribute('aria-label')).toBe('⟦document.actionMonth.option (period=April 2026, status=⟦status.sheet.Draft⟧)⟧');
  });

  it('легенди-попапа на місяці більше немає (стан — у назві/знаку і в aria-label)', () => {
    show(<MonthStrip months={Months} selected={202602} onSelect={() => undefined} waiting={new Map([[202603, 'decide' as const]])} next={202603} />);
    expect(screen.queryByTestId('document-month-legend-popup')).toBeNull();
    expect(screen.queryByRole('tooltip')).toBeNull();
  });
});

describe('doc-head-a2: рядок 2 і рядки з причиною', () => {
  it('Due: звичайний — приглушений; ≤ 2 днів — ⏰ і data-urgent; прострочено — «overdue»', () => {
    const { rerender } = render(
      <MantineProvider>
        <DueText due={{ day: '2026-12-20', daysLeft: 5, urgent: false }} />
      </MantineProvider>,
    );
    const due = screen.getByTestId('document-head-due');
    expect(due.getAttribute('data-urgent')).toBeNull();
    expect(due.textContent).toMatch(/^⟦document\.head\.due \(date=/);
    rerender(
      <MantineProvider>
        <DueText due={{ day: '2026-12-17', daysLeft: 1, urgent: true }} />
      </MantineProvider>,
    );
    expect(screen.getByTestId('document-head-due').getAttribute('data-urgent')).toBe('true');
    expect(screen.getByTestId('document-head-due').textContent).toContain('⏰');
    expect(screen.getByTestId('document-head-due').textContent).toContain('document.head.dueSoon');
    rerender(
      <MantineProvider>
        <DueText due={{ day: '2026-12-10', daysLeft: -6, urgent: true }} />
      </MantineProvider>,
    );
    expect(screen.getByTestId('document-head-due').textContent).toContain('document.head.overdue');
  });

  it('роль: «View only — approved» замість «read-only»', () => {
    show(<RoleText role="viewApproved" />);
    expect(screen.getByTestId('document-head-role').textContent).toBe('⟦document.head.role.viewApproved⟧');
  });

  it('попередження: тег (PROBLEM/CHECK) + текст + дія, клік — дія', () => {
    const onAction = vi.fn();
    show(<WarnRow tone="problem" kind="sourceChanged" text="Source changed" action="Review changes" onAction={onAction} />);
    const row = screen.getByTestId('document-head-warn');
    expect(row.getAttribute('data-tone')).toBe('problem');
    expect(row.textContent).toContain('⟦document.head.tag.problem⟧');
    fireEvent.click(screen.getByTestId('document-head-warn-sourceChanged'));
    expect(onAction).toHaveBeenCalledTimes(1);
  });

  it('смуга: мітка «чекає» (title/aria) і одна «Next waiting ›»', () => {
    const onSelect = vi.fn();
    const waiting = new Map<number, 'decide' | 'submit'>([[202603, 'decide']]);
    show(<MonthStrip months={Months} selected={202602} onSelect={onSelect} waiting={waiting} next={202603} />);
    const cell = screen.getByTestId('document-month-strip').querySelector('[data-action-month="202603"]')!;
    expect(cell.getAttribute('data-waiting')).toBe('decide');
    expect(cell.getAttribute('title')).toContain('document.head.strip.waitDecide');
    fireEvent.click(screen.getByTestId('document-head-next-waiting'));
    expect(onSelect).toHaveBeenCalledWith(202603);
  });
});

describe('axe — обидві теми', () => {
  it.each(Themes)('тема %s', async (scheme) => {
    const container = show(
      <>
        <MonthHead periodKey={202602} status="Submitted" />
        <MonthStrip months={Months} selected={202602} onSelect={() => undefined} />
        <DueText due={{ day: '2026-12-17', daysLeft: 1, urgent: true }} />
        <RoleText role="viewApproved" />
        <WarnRow tone="check" kind="recalculatedAfterSubmit" text="Recalculated" action="Compare" onAction={() => undefined} />
        <ResultRow>
          <span>Mar approved.</span>
        </ResultRow>
      </>,
      scheme,
    );
    const violations = await findViolations(container);
    expect(violations, describeViolations(violations)).toEqual([]);
  });
});
