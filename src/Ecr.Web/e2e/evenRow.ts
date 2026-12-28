import type { Page } from '@playwright/test';

/**
 * What stands unevenly in the rows of fields on the page (F292): in one line of a row the fields, and the boxes of what has no
 * label (a switch, a button: `FilterInline`), have one top, bottom and height, and the labels one top. A row that wraps is looked at line by line. Empty - all is even.
 */
export async function unevenFields(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const seen = (element: Element): boolean => {
      const box = element.getBoundingClientRect();
      return box.width > 1 && box.height > 1;
    };
    interface Field { name: string; top: number; bottom: number; height: number; label: number | undefined }
    const wrong: string[] = [];

    // A box stands beside fields outside a filter row too: the actions of a page header.
    const rows = new Set([
      ...document.querySelectorAll('[data-filter-row]'),
      ...Array.from(document.querySelectorAll('[data-filter-inline]')).flatMap((box) => box.parentElement ?? []),
    ]);
    for (const row of rows) {
      const lines: Field[][] = [];
      for (const input of row.querySelectorAll('.mantine-Input-input, [data-filter-inline]:not([data-summary-strip])')) {
        if (!seen(input)) continue;
        const box = input.getBoundingClientRect();
        const label = input.closest('.mantine-InputWrapper-root')?.querySelector('.mantine-InputWrapper-label') ?? null;
        const field: Field = {
          name: label?.textContent ?? input.getAttribute('aria-label') ?? input.textContent ?? '?',
          top: box.top, bottom: box.bottom, height: box.height, label: label?.getBoundingClientRect().top,
        };
        const line = lines.find(([first]) => first !== undefined && Math.abs(first.bottom - field.bottom) < box.height / 2);
        if (line === undefined) lines.push([field]);
        else line.push(field);
      }
      for (const line of lines) {
        for (const side of ['top', 'bottom', 'height', 'label'] as const) {
          const values = line.flatMap((field) => field[side] ?? []);
          if (Math.max(...values) - Math.min(...values) <= 0.5) continue;
          wrong.push(`${side}: ${line.map((field) => `${field.name} ${String(field[side]?.toFixed(1))}`).join(', ')}`);
        }
      }
    }

    return wrong;
  });
}

/** The baselines of the visible texts found by `selector`; one number in a line - one baseline. */
export async function baselines(page: Page, selector: string): Promise<{ text: string; y: number }[]> {
  return page.evaluate((wanted) => Array.from(document.querySelectorAll(wanted)).filter((element) => element.getBoundingClientRect().width > 1).map((element) => {
    const mark = document.createElement('span');
    mark.style.cssText = 'display:inline-block;width:0;height:0';
    element.append(mark);
    const y = mark.getBoundingClientRect().bottom;
    mark.remove();

    return { text: element.textContent ?? '', y: Math.round(y * 10) / 10 };
  }), selector);
}
