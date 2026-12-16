import type { Page } from '@playwright/test';

/**
 * ✎ ux-header-clip-1366-inspector (e2e fx-issues-counters-1215, 1366 px, меню розгорнуте, інспектор відкритий): «Approve», вкладка
 * «Dec» і «YEAR …» стояли під лівим краєм інспектора — шапка документа ширша за видиму робочу область.
 *
 * Правило: для будь-якого документа (рік і місяць) і будь-якого стану місяця кожна дія шапки, кожна вкладка місяця й мітка
 * періоду — повністю в області вмісту: правий край ≤ лівого краю відкритого інспектора (від 1181 px він стискає область) або
 * вікна. Повертає перелік проблем; для діагностики — ще й найширші елементи робочої області, що виходять за межу.
 */
export async function headClipped(page: Page): Promise<string[]> {
  return page.evaluate(() => {
    const viewport = document.documentElement.clientWidth;
    const aside = document.querySelector('aside.ecr-insp');
    const limit = aside === null || viewport <= 1180 ? viewport : aside.getBoundingClientRect().left;
    const describe = (element: Element): string => {
      const id = element.getAttribute('data-testid');
      const cls = typeof element.className === 'string' ? element.className.split(/\s+/).filter(Boolean).slice(0, 2).join('.') : '';
      const text = (element.textContent ?? '').trim().replace(/\s+/g, ' ').slice(0, 24);
      return `${element.tagName.toLowerCase()}${id === null ? '' : `[${id}]`}${cls === '' ? '' : `.${cls}`} «${text}»`;
    };
    const problems: string[] = [];
    const parts = [
      ...Array.from(document.querySelectorAll('[data-testid="document-actions"] button, [data-testid="document-actions"] a')),
      ...Array.from(document.querySelectorAll('[data-testid="document-month-strip"] [data-action-month]')),
      ...Array.from(document.querySelectorAll('[data-testid="document-head-tools"] [data-inspector-triggers] button')),
      ...Array.from(document.querySelectorAll('h1.ecr-route-heading')),
      ...Array.from(document.querySelectorAll('[data-testid="doc-cr-year"]')),
    ];
    for (const part of parts) {
      const rect = part.getBoundingClientRect();
      if (rect.width === 0 && rect.height === 0) continue;
      if (rect.right > limit + 1) problems.push(`${describe(part)}: правий край ${rect.right.toFixed(0)} > ${limit.toFixed(0)}`);
    }
    if (problems.length > 0) {
      // Діагностика: де починається ширина — елементи робочої області, що виходять за вміст свого батька.
      const main = document.querySelector('#main-content') ?? document.body;
      const escapes: string[] = [];
      for (const element of Array.from(main.querySelectorAll('*'))) {
        if (escapes.length >= 12) break;
        const parent = element.parentElement;
        if (parent === null || element.closest('aside.ecr-insp') !== null) continue;
        const style = getComputedStyle(element);
        if (style.position === 'fixed' || style.position === 'absolute') continue;
        const r = element.getBoundingClientRect();
        const p = parent.getBoundingClientRect();
        const ps = getComputedStyle(parent);
        const contentRight = p.right - parseFloat(ps.paddingRight) - parseFloat(ps.borderRightWidth);
        if (r.width > 0 && r.right > contentRight + 1 && r.right > limit + 1) {
          escapes.push(`${describe(element)} w=${r.width.toFixed(0)} right=${r.right.toFixed(0)} > батько ${describe(parent)} ${contentRight.toFixed(0)}`);
        }
      }
      problems.push(`межа ${limit.toFixed(0)}; виходять: ${escapes.join(' | ') || '—'}`);
    }
    return problems;
  });
}
