import type { ReactNode } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { TwoLine, hasContent } from '@/shared/ui/TwoLine';

/**
 * `UI-04`: two lines in a cell, and `D15-06` - an element without data is not rendered.
 */

/**
 * ⚠ The content is mounted into its own probe node: `MantineProvider` puts next to it
 * a `<style>` with the entire theme, and `container.textContent` then contains
 * twenty kilobytes of CSS, not the component text - exactly what this file
 * checks for emptiness.
 */
function show(node: ReactNode): HTMLElement {
  const { container } = render(
    <MantineProvider theme={theme}>
      <div data-probe="">{node}</div>
    </MantineProvider>,
  );

  const probe = container.querySelector<HTMLElement>('[data-probe]');
  if (probe === null) throw new Error('пробний вузол не змонтувався');

  return probe;
}

afterEach(cleanup);

describe('TwoLine малює те, що є', () => {
  it('обидва рядки', () => {
    show(<TwoLine primary="Excel export" secondary="J-10427" />);

    expect(screen.getByText('Excel export')).toBeDefined();
    expect(screen.getByText('J-10427')).toBeDefined();
  });

  it('моноширинний другий рядок — за пропом, не завжди', () => {
    const container = show(<TwoLine primary="Air emissions" secondary="B12" mono />);
    const code = container.querySelector('[data-two-line-secondary]');

    expect(code?.getAttribute('style') ?? '').toContain('monospace');
  });

  it('без mono другий рядок моноширинним не стає', () => {
    const container = show(<TwoLine primary="Air emissions" secondary="B12" />);
    const code = container.querySelector('[data-two-line-secondary]');

    expect(code?.getAttribute('style') ?? '').not.toContain('monospace');
  });
});

describe('D15-06: елемент без даних не малюється', () => {
  /*
   * ⛔ What is checked is NOT "a dash in place" but the ABSENCE of the node. A dash is
   * also a placeholder: it takes up a line, is read by a screen reader, and
   * is indistinguishable from a real value "—" in the data.
   */
  it('порожній другий рядок не лишає ні «—», ні порожнього вузла', () => {
    const container = show(<TwoLine primary="Excel export" secondary="" />);

    expect(screen.getByText('Excel export')).toBeDefined();
    expect(container.querySelector('[data-two-line-secondary]')).toBeNull();
    expect(container.textContent).toBe('Excel export');
  });

  it('другий рядок із самих пробілів — так само порожній', () => {
    const container = show(<TwoLine primary="Excel export" secondary="   " />);

    expect(container.querySelector('[data-two-line-secondary]')).toBeNull();
  });

  it('порожній ПЕРШИЙ рядок теж зникає, а не з’їдає другий', () => {
    const container = show(<TwoLine secondary="J-10427" />);

    expect(container.querySelector('[data-two-line-primary]')).toBeNull();
    expect(screen.getByText('J-10427')).toBeDefined();
  });

  it('немає нічого — немає й обгортки: жодного вузла-привида', () => {
    const container = show(<TwoLine primary={null} secondary={undefined} />);

    expect(container.querySelector('[data-two-line]')).toBeNull();
    expect(container.textContent).toBe('');
  });
});

describe('hasContent: що вважається порожнечею (D15-06)', () => {
  it.each([null, undefined, false, '', '   ', []])('порожнє: %o', (value) => {
    expect(hasContent(value as ReactNode)).toBe(false);
  });

  /*
   * ⛔ `0` is DATA, not emptiness. The opposite interpretation is the very defect
   * that `D15-06` warns against: "0 issues" for a reviewed document is
   * a meaningful answer, and hiding it means lying by silence.
   */
  it.each([0, '0', 'x', ['a']])('не порожнє: %o', (value) => {
    expect(hasContent(value as ReactNode)).toBe(true);
  });

  it('масив із самих порожніх елементів порожній, з одним непорожнім — ні', () => {
    expect(hasContent(['', null, '  '])).toBe(false);
    expect(hasContent(['', 'B12'])).toBe(true);
  });
});
