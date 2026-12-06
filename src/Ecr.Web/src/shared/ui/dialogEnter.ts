import type { KeyboardEvent } from 'react';

/**
 * `Enter` у полі діалогу = основна дія (G1, тестер 06.12: B-01…B-06 — «Enter не сабмітить» у діалогах нової
 * версії, аркуша, рядка, користувача, каналу).
 *
 * Основна дія — кнопка з `data-dialog-primary`, а без позначки — ОСТАННЯ заповнена (`filled`, без `variant` або
 * `variant="filled"`) кнопка діалогу. Так однаково працюють і оболонка `FormModal`, і кожен `Modal` застосунку
 * (дефолт теми `dialogDefaults.ts`), без правки ста шістдесяти діалогів поодинці.
 *
 * ⛔ Коли `Enter` НЕ натискає нічого:
 * - не з текстового поля (кнопка, посилання, прапорець) — там `Enter` робить своє рідне;
 * - `textarea` і редактор (`contenteditable`) — там `Enter` переносить рядок; `Ctrl+Enter` із `textarea` — дія;
 * - поле-список (`role="combobox"`, `aria-haspopup`): `Enter` вибирає пункт списку, а не зберігає форму;
 * - подію вже взяв хтось інший (`defaultPrevented`), набір IME, модифікатори;
 * - основна кнопка вимкнена або зайнята (`data-loading`) — вимкнена кнопка не обіцяє дії;
 * - небезпечна дія (колір `statusError`) без явної позначки: `ConfirmModal` тримає фокус на «Cancel» (`L6`), і
 *   `Enter` у полі «введіть назву» не має видаляти за людину.
 */
const NotFilled = new Set(['default', 'subtle', 'light', 'outline', 'transparent', 'white']);

function isDanger(button: HTMLElement): boolean {
  return (button.getAttribute('style') ?? '').includes('statusError');
}

function usable(button: HTMLButtonElement): boolean {
  return !button.disabled && button.getAttribute('data-disabled') !== 'true' && !button.hasAttribute('data-loading');
}

/** Основна кнопка діалогу `root` або `null`, якщо її немає чи вона зараз нічого не зробить. */
export function dialogPrimary(root: ParentNode): HTMLButtonElement | null {
  const marked = root.querySelectorAll<HTMLButtonElement>('button[data-dialog-primary]');
  const explicit = marked.item(marked.length - 1) as HTMLButtonElement | null;
  if (explicit !== null) return usable(explicit) ? explicit : null;

  const candidates = Array.from(root.querySelectorAll<HTMLButtonElement>('button.mantine-Button-root')).filter(
    (button) => !NotFilled.has(button.getAttribute('data-variant') ?? 'filled') && button.closest('[data-dialog-no-enter]') === null,
  );
  const last = candidates[candidates.length - 1];
  if (last === undefined || isDanger(last)) return null;

  return usable(last) ? last : null;
}

/** Чи `Enter` із цього вузла — «зберегти форму», а не рідна дія самого вузла. */
export function isSubmitEnter(event: Pick<KeyboardEvent, 'key' | 'shiftKey' | 'altKey' | 'metaKey' | 'ctrlKey' | 'defaultPrevented' | 'target'> & {
  readonly nativeEvent?: { readonly isComposing?: boolean };
}): boolean {
  if (event.key !== 'Enter' || event.defaultPrevented || event.shiftKey || event.altKey || event.metaKey) return false;
  if (event.nativeEvent?.isComposing === true) return false;

  const target = event.target as HTMLElement | null;
  if (target === null || typeof target.tagName !== 'string') return false;
  if (target.closest('[data-dialog-no-enter]') !== null) return false;

  if (target.tagName === 'TEXTAREA') return event.ctrlKey;
  if (event.ctrlKey || target.tagName !== 'INPUT') return false;

  const input = target as HTMLInputElement;
  if (['button', 'submit', 'reset', 'checkbox', 'radio', 'file', 'range', 'color'].includes(input.type)) return false;
  if (input.getAttribute('role') === 'combobox' || input.hasAttribute('aria-haspopup')) return false;

  return true;
}

/**
 * Обробник `keydown` діалогу: `Enter` у полі натискає основну кнопку.
 *
 * ⚠ Після натиску — `preventDefault()`: зовнішній обробник (дефолт теми на корені `Modal`) бачить подію вже взятою
 * й не натискає вдруге.
 */
export function submitOnEnter(event: KeyboardEvent<HTMLElement>): void {
  if (!isSubmitEnter(event)) return;

  const scope = (event.target as HTMLElement).closest('[role="dialog"]') ?? event.currentTarget;
  const primary = dialogPrimary(scope);
  if (primary === null) return;

  event.preventDefault();
  primary.click();
}
