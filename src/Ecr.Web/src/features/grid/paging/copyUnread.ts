import { t } from '@/shared/i18n';
import { showDone, showWarning } from '@/shared/ui/notify';

export { namesForCopy } from './copyNames';
export { readRange } from './loadRange';

/** The copy cannot be made for a reason of its own, in words for the person (what, why, what next). */
export class CopyRefused extends Error {
  constructor(readonly inWords: string) {
    super(inWords);
  }
}

/** A copy whose rows (or totals) are not here yet. */
export interface UnreadCopy {
  /** The table it belongs to: closing it stops the copy (`leaveTable`). */
  readonly owner: object;
  /** What is copied, in one string: another Ctrl+C on the same block after a refusal of the browser needs no reading. */
  readonly block: string;
  /** Reads what is missing and gives the text for the clipboard. */
  readonly read: (signal: AbortSignal) => Promise<{ readonly text: string; readonly rows: number }>;
  /** The line «reading» in the toolbar. */
  readonly busy: (on: boolean) => void;
}

/** How long the text of a copy the browser refused waits for the next Ctrl+C. */
const RefusedMs = 60_000;

/** One clipboard, one copy: the next one replaces it. */
let current: { readonly owner: object; readonly abort: AbortController } | null = null;
let refused: { readonly owner: object; readonly block: string; readonly made: { readonly text: string; readonly rows: number }; readonly timer: ReturnType<typeof setTimeout> } | null = null;
/** Our own copy command is running: its event is not a new Ctrl+C. */
let putting = false;

export const isPutting = (): boolean => putting;

/** The table is closed: nobody waits for its rows any more. */
export function leaveTable(owner: object): void {
  if (refused?.owner === owner) forgetRefused();
  if (current?.owner === owner) cancel();
}

function forgetRefused(): void {
  if (refused !== null) clearTimeout(refused.timer);
  refused = null;
}

/** Stopped by the person: the clipboard keeps what it had, and that is said. */
function cancel(): void {
  if (current === null || current.abort.signal.aborted) return;
  current.abort.abort();
  showWarning(t('grid.copyCancelled'));
}

function onEscape(event: KeyboardEvent): void {
  if (event.key !== 'Escape') return;
  cancel();
  // This Escape has done its work: it closes neither the full screen nor a panel. An open field takes it as well.
  if (!(event.target instanceof Element && event.target.closest('input,textarea,select,[contenteditable="true"]') !== null)) {
    event.preventDefault();
    event.stopImmediatePropagation();
  }
}

/**
 * Reads what a copy needs, then puts the whole block on the clipboard. ⛔ Call it in the event of the person: a page may write to the clipboard
 * only then, so the write is STARTED here and takes its text when it has been read (`ClipboardItem` over a promise). The text is let go at the
 * end; only one the browser refused is kept, for a minute, so that the next Ctrl+C succeeds at once.
 */
export async function copyUnread({ owner, block, read, busy }: UnreadCopy): Promise<void> {
  current?.abort.abort();
  const own = { owner, abort: new AbortController() };
  current = own;
  const { signal } = own.abort;
  const ready = refused?.owner === owner && refused.block === block ? refused.made : null;
  forgetRefused();
  const stopped = new Promise<never>((_, reject) => signal.addEventListener('abort', () => reject(new DOMException('Stopped.', 'AbortError')), { once: true }));
  const made = Promise.race([ready === null ? read(signal) : Promise.resolve(ready), stopped]);
  const written = startWrite(made.then(({ text }) => text));
  busy(true);
  window.addEventListener('keydown', onEscape, true);
  try {
    const done = await made;
    if ((await written) || (!signal.aborted && (await writeNow(done.text)))) {
      if (!signal.aborted) showDone(t('grid.copyDone', { count: done.rows }));
    } else if (!signal.aborted) {
      refused = { owner, block, made: done, timer: setTimeout(forgetRefused, RefusedMs) };
      showWarning(t('grid.copyRefused'));
    }
  } catch (error) {
    if (!signal.aborted) showWarning(error instanceof CopyRefused ? error.inWords : t('grid.copyNotRead'));
  } finally {
    // A copy that replaced this one has its own line and its own Escape.
    if (current === own) {
      current = null;
      window.removeEventListener('keydown', onEscape, true);
      busy(false);
    } else if (current?.owner !== owner) busy(false);
  }
}

/** `false` - this browser (or this page) does not take a text that comes later. */
function startWrite(text: Promise<string>): Promise<boolean> {
  const later = text.then((value) => new Blob([value], { type: 'text/plain' }));
  later.catch(() => undefined);
  try {
    return navigator.clipboard.write([new ClipboardItem({ 'text/plain': later })]).then(() => true, () => false);
  } catch {
    return Promise.resolve(false);
  }
}

/** The text is here: by the clipboard of the page, or - it is not given over plain http - by the copy command, which the browser allows for a few seconds after a key. */
async function writeNow(text: string): Promise<boolean> {
  try {
    await navigator.clipboard.writeText(text);

    return true;
  } catch {
    // No clipboard of the page, or it is not allowed now.
  }
  let put = false;
  const onCopy = (event: ClipboardEvent): void => {
    event.clipboardData?.setData('text/plain', text);
    event.preventDefault();
    event.stopImmediatePropagation();
    put = true;
  };
  putting = true;
  window.addEventListener('copy', onCopy, true);
  try {
    return document.execCommand('copy') && put;
  } catch {
    return false;
  } finally {
    window.removeEventListener('copy', onCopy, true);
    putting = false;
  }
}
