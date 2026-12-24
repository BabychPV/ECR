import type { Page, Response } from '@playwright/test';

/**
 * What happened between a click on a cell, Ctrl+V and the save that never came (e2e run 51598606170: 90 s without a PATCH, the cause not in the log).
 * The answer goes into the text of the error: the log of a red run is enough, no trace is needed.
 */
interface Watched { __pasteLog?: string[] }

/** Notes from now on what the page gets: the focus, the keys, the paste, the messages. Call it before the click. */
export async function watchPaste(page: Page): Promise<void> {
  await page.evaluate(() => {
    const log: string[] = [];
    (window as unknown as Watched).__pasteLog = log;
    const name = (at: EventTarget | null): string => {
      if (!(at instanceof Element)) return at === window ? 'window' : at === document ? 'document' : String(at);
      const cell = at.closest('.rgCell');

      return cell === null ? `${at.tagName.toLowerCase()}${at.id === '' ? '' : `#${at.id}`}` : `cell ${cell.getAttribute('data-rgrow') ?? '?'}/${cell.getAttribute('aria-colindex') ?? '?'}`;
    };
    const note = (text: string): void => { if (log.length < 80) log.push(`${String(Math.round(performance.now()))} ${text}`); };
    for (const kind of ['pointerdown', 'mousedown', 'focuscell', 'afterfocus', 'focusin', 'focusout', 'keydown', 'aftercolumnsset', 'aftersourceset', 'visibilitychange']) {
      window.addEventListener(kind, (event) => note(`${kind} ${event instanceof KeyboardEvent ? `${event.ctrlKey ? 'Ctrl+' : ''}${event.key} ` : ''}${name(event.target)}`), true);
    }
    window.addEventListener('blur', (event) => { if (event.target === window) note('the page lost the focus'); }, true);
    window.addEventListener('paste', (event) => {
      const text = event.clipboardData?.getData('text/plain') ?? null;
      // After everybody else: taken or not.
      setTimeout(() => note(`paste ${name(event.target)} text=${JSON.stringify(text)} taken=${String(event.defaultPrevented)}`), 0);
    }, true);
    new MutationObserver((changes) => {
      for (const node of changes.flatMap((change) => [...change.addedNodes])) {
        const message = node instanceof Element ? (node.matches('[role="alert"], [role="dialog"]') ? node : node.querySelector('[role="alert"], [role="dialog"]')) : null;
        if (message !== null) note(`message ${JSON.stringify((message.textContent ?? '').trim().slice(0, 200))}`);
      }
    }).observe(document.body, { childList: true, subtree: true });
  });
}

/** The save asked for after the paste; when it does not come, the error says what the page saw. */
export async function savedAfterPaste(page: Page, saved: Promise<Response>): Promise<Response> {
  try {
    return await saved;
  } catch (error) {
    const state = await page.evaluate(async () => {
      const text = (at: Element): string => (at.textContent ?? '').trim().slice(0, 300);
      const active = document.activeElement;
      const clipboard = await Promise.race([
        navigator.clipboard.readText().catch((reason: unknown) => `not readable: ${String(reason)}`),
        new Promise<string>((resolve) => { setTimeout(() => resolve('no answer in 5 s'), 5000); }),
      ]);
      const selection = document.getSelection();

      return {
        pageHasFocus: document.hasFocus(), visibility: document.visibilityState, clipboard,
        active: active === null ? null : `${active.tagName.toLowerCase()} ${active.getAttribute('data-rgrow') ?? ''}/${active.getAttribute('aria-colindex') ?? ''}`,
        textSelection: selection === null || selection.anchorNode === null ? null : `${selection.anchorNode.parentElement?.tagName.toLowerCase() ?? ''} ${JSON.stringify(selection.toString().slice(0, 60))}`,
        cursors: document.querySelectorAll('revogr-focus .focused-cell, revogr-focus[class*="focused-cell"]').length,
        editors: document.querySelectorAll('.edit-input-wrapper').length,
        dialogs: [...document.querySelectorAll('[role="dialog"], [role="alertdialog"]')].map(text),
        messages: [...document.querySelectorAll('[role="alert"]')].map(text),
        log: (window as unknown as Watched).__pasteLog ?? ['the page was loaded anew'],
      };
    }).catch((reason: unknown) => ({ log: [`the page does not answer: ${String(reason)}`] }));
    const { log, ...rest } = state;
    throw new Error(`No save after the paste. ${JSON.stringify(rest)}\n${log.join('\n')}`, { cause: error });
  }
}
