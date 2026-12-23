/**
 * Утримання фокуса клавіатури там, де Mantine його губить (WCAG 2.4.3, `ФВ-14.16`).
 *
 * ⚠ Три місця, де фокус тихо падає на `<body>`, і всі три — не вада екрана, а
 * поведінка бібліотеки чи браузера:
 *   — `Button loading` ставить `disabled`: натиснута кнопка втрачає фокус саме
 *     тоді, коли людина чекає на результат, і після відповіді `Tab` починається
 *     з початку сторінки;
 *   — `Modal` повертає фокус лише на зміну `opened`; діалог, змонтований за
 *     умовою (`{editing && <Modal opened …/>}`), розмонтовується без неї;
 *   — прибраний рядок списку забирає з собою кнопку, на якій був фокус.
 *
 * ⛔ Фокус повертається лише тоді, коли він справді загубився (`<body>` або
 * від'єднаний вузол): якщо людина тим часом перейшла деінде, її не смикаємо.
 */
export function focusIsLost(): boolean {
  const active = document.activeElement;
  return active === null || active === document.body || !active.isConnected;
}

/** Фокус на вузол наступним тактом — після того, як діалог відпустить пастку. */
export function focusSoon(target: HTMLElement | null | undefined, onlyIfLost = false): void {
  if (target === null || target === undefined) return;
  window.setTimeout(() => {
    if (!target.isConnected) return;
    if (onlyIfLost && !focusIsLost()) return;
    target.focus();
  }, 0);
}
