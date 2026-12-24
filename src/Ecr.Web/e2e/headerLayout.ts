import type { Locator, Page } from '@playwright/test';

/**
 * Text inside `scope` that does not fit its place: a clipped element (an ellipsis counts too), the chosen option of a
 * selector, the text of an input. Each is named with its text. `[]` - everything can be read without a tooltip.
 */
export async function cutTexts(scope: Locator): Promise<string[]> {
  return scope.evaluate((root) => {
    const cut: string[] = [];
    const canvas = document.createElement('canvas').getContext('2d')!;
    const widthOf = (element: Element, text: string): number => {
      canvas.font = getComputedStyle(element).font;
      return canvas.measureText(text).width;
    };
    for (const element of [root, ...root.querySelectorAll<HTMLElement>('*')] as HTMLElement[]) {
      const style = getComputedStyle(element);
      // Text for screen readers only is hidden on purpose.
      if (element.getClientRects().length === 0 || style.clipPath !== 'none' || style.visibility === 'hidden') continue;
      if (element instanceof HTMLSelectElement || element instanceof HTMLInputElement) {
        const text = element instanceof HTMLSelectElement ? (element.selectedOptions[0]?.text ?? '') : element.value;
        if (element instanceof HTMLInputElement && !['text', 'search', ''].includes(element.type)) continue;
        const room = element.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
        if (widthOf(element, text) > room + 1) cut.push(text);
        continue;
      }
      const text = element.textContent?.trim() ?? '';
      const own = [...element.childNodes].some((node) => node.nodeType === Node.TEXT_NODE && node.textContent?.trim() !== '');
      const clips = style.overflowX !== 'visible' && style.overflowX !== 'auto' && style.overflowX !== 'scroll';
      if (clips && text !== '' && (element.scrollWidth > element.clientWidth + 1 || (own && element.scrollHeight > element.clientHeight + 2))) cut.push(text);
    }
    return cut;
  });
}

/** Parts of `scope` that reach outside the window at the right or the left; the page itself must not scroll sideways. */
export async function outsideWindow(page: Page, scope: Locator): Promise<string[]> {
  const sideways = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  const outside = await scope.evaluate((root) =>
    [root, ...root.querySelectorAll('*')]
      .filter((element) => element.getClientRects().length > 0 && getComputedStyle(element).clipPath === 'none')
      .filter((element) => {
        const box = element.getBoundingClientRect();
        return box.width > 1 && (box.right > window.innerWidth + 1 || box.left < -1);
      })
      .map((element) => `${element.tagName.toLowerCase()}.${element.getAttribute('class') ?? ''}`),
  );
  return sideways > 0 ? [`the page scrolls sideways by ${sideways} px`, ...outside] : outside;
}
