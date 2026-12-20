import type { ReactNode } from 'react';
import axe from 'axe-core';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { theme } from '@/shared/theme/theme';
import { KeyValue } from '@/shared/ui/KeyValue';

/**
 * `UI-04`: a "label → value" list and `D15-06` - a pair without data is not
 * drawn.
 */

/**
 * ⚠ The content is mounted into its own probe node: `MantineProvider` puts next to it
 * a `<style>` with the whole theme, and `container.textContent` then contains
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

describe('KeyValue малює пари', () => {
  it('підпис і значення — списком означень, а не набором div', () => {
    const container = show(
      <KeyValue
        items={[
          { label: 'Started by', value: 'D. Akhmetova' },
          { label: 'Attempts', value: '3' },
        ]}
      />,
    );

    // ⚠ Exactly `dl`/`dt`/`dd`: a screen reader announces a definition list and allows
    // jumping between pairs, while plain `div`s are read as continuous text.
    expect(container.querySelector('dl')).not.toBeNull();
    expect(container.querySelectorAll('dt')).toHaveLength(2);
    expect(container.querySelectorAll('dd')).toHaveLength(2);
    expect(screen.getByText('D. Akhmetova').tagName.toLowerCase()).toBe('dd');
  });

  it('значення-вузол (не текст) проходить як є', () => {
    show(<KeyValue items={[{ label: 'State', value: <span>Running</span> }]} />);

    expect(screen.getByText('Running')).toBeDefined();
  });

  it('mono вмикається пропом і лише для своєї пари', () => {
    const container = show(
      <KeyValue
        items={[
          { label: 'Job', value: 'J-10427', mono: true },
          { label: 'Started by', value: 'D. Akhmetova' },
        ]}
      />,
    );

    const cells = container.querySelectorAll('dd');

    expect(cells[0]?.getAttribute('style') ?? '').toContain('monospace');
    expect(cells[1]?.getAttribute('style') ?? '').not.toContain('monospace');
  });

  it('wide не змінює змісту — лише розкладку', () => {
    show(<KeyValue wide items={[{ label: 'Attempts', value: '3' }]} />);

    expect(screen.getByText('Attempts')).toBeDefined();
    expect(screen.getByText('3')).toBeDefined();
  });
});

describe('D15-06: пара без значення не малюється', () => {
  /*
   * ⛔ What is checked is the ABSENCE of the label, not "a dash stands
   * in place of the value". A dash in a drawer reads as "the server replied, and it is
   * empty", whereas the field may be absent from the response entirely - and the screen is obliged to show
   * this difference by the absence of the row.
   */
  it('порожнє значення прибирає ПАРУ цілком — разом із підписом', () => {
    const container = show(
      <KeyValue
        items={[
          { label: 'Started by', value: 'D. Akhmetova' },
          { label: 'Finished', value: '' },
          { label: 'Attempts', value: '3' },
        ]}
      />,
    );

    expect(container.querySelectorAll('dt')).toHaveLength(2);
    expect(screen.queryByText('Finished')).toBeNull();

    // ⛔ And no dash in its place.
    expect(container.textContent).not.toContain('—');
    expect(container.textContent).not.toContain('-');
  });

  it.each([null, undefined, '   '])('порожнеча виду %o прибирає пару', (value) => {
    const container = show(
      <KeyValue items={[{ label: 'Finished', value: value as ReactNode }]} />,
    );

    expect(container.querySelector('dl')).toBeNull();
  });

  it('нуль — це дані: пара лишається', () => {
    show(<KeyValue items={[{ label: 'Issues', value: 0 }]} />);

    expect(screen.getByText('Issues')).toBeDefined();
    expect(screen.getByText('0')).toBeDefined();
  });

  it('порожні ВСІ пари — немає й списку: порожній dl теж оголошується', () => {
    const container = show(
      <KeyValue
        items={[
          { label: 'Finished', value: '' },
          { label: 'Error', value: null },
        ]}
      />,
    );

    expect(container.querySelector('dl')).toBeNull();
    expect(container.textContent).toBe('');
  });

  it('порожній перелік — так само нічого', () => {
    const container = show(<KeyValue items={[]} />);

    expect(container.textContent).toBe('');
  });

  it('підказка без значення не лишається сиротою', () => {
    const container = show(
      <KeyValue items={[{ label: 'Finished', value: '', hint: 'у UTC' }]} />,
    );

    expect(container.querySelector('[data-key-value-hint]')).toBeNull();
    expect(screen.queryByText('у UTC')).toBeNull();
  });

  it('підказка ЗІ значенням показується — перевірка не ловить усе підряд', () => {
    show(<KeyValue items={[{ label: 'Started', value: '14:01', hint: 'у UTC' }]} />);

    expect(screen.getByText('у UTC')).toBeDefined();
  });

  /*
   * a11y (axe `definition-list` / `dlitem`): in `<dl>` only `<div>` groups, and in
   * a group only `<dt>`/`<dd>`. Before the fix a wide row nested one more `<div>`,
   * and the hint was a separate `<p>` next to `<dd>`.
   */
  it.each([false, true])('wide=%s: dl → div → dt/dd без зайвих вузлів, підказка в dd', (wide) => {
    const root = show(<KeyValue wide={wide} items={[{ label: 'Started', value: '14:01', hint: 'у UTC' }]} />);

    const dl = root.querySelector('dl');
    const groups = [...(dl?.children ?? [])];
    expect(groups.map((node) => node.tagName)).toEqual(['DIV']);
    // Batch batch-4: clarification - a separate `dd` (batch2-defects d397464c), not a `span` inside the value.
    expect([...(groups[0]?.children ?? [])].map((node) => node.tagName)).toEqual(['DT', 'DD', 'DD']);
    expect(screen.getByText('у UTC').closest('dd')).not.toBeNull();
  });
});

describe('KeyValue — розмітка списку означень чиста для axe (batch-2-a, дефект 4)', () => {
  async function dlViolations(probe: HTMLElement): Promise<string[]> {
    const results = await axe.run(probe, {
      resultTypes: ['violations'],
      runOnly: { type: 'rule', values: ['definition-list', 'dlitem'] },
    });

    return results.violations.map((violation) => `${violation.id}: ${violation.nodes.map((node) => node.html).join(' | ')}`);
  }

  const items = [
    { label: 'Project', value: 'ATR', hint: 'Atyrau refinery' },
    { label: 'Period', value: '2026-09' },
  ];

  it.each([false, true])('wide=%s: dt/dd лише прямо в dl або в div-обгортці, уточнення — теж dd', async (wide) => {
    const probe = show(<KeyValue items={items} wide={wide} />);

    expect(await dlViolations(probe)).toEqual([]);
    for (const pair of probe.querySelectorAll('[data-key-value-item]')) {
      expect(pair.parentElement?.tagName).toBe('DL');
      expect([...pair.children].map((child) => child.tagName)).toEqual(
        pair.querySelector('[data-key-value-hint]') === null ? ['DT', 'DD'] : ['DT', 'DD', 'DD'],
      );
    }
  });
});
