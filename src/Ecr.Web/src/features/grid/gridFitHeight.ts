import { useEffect, type RefObject } from 'react';

/**
 * ✎ doc-head-a2 (координатор, full e2e 49869269413: issuesGoToNoPageScroll + sourceChangedAfterApproval): «Go to» / «Show rows»
 * НІКОЛИ не прокручує сторінку, а комірка-ціль мусить бути видна. Сітка `70vh` під високою шапкою A″ виходила за низ вікна, і
 * останні рядки (R40) після прокрутки ВЛАСНОГО в'юпорту сітки лишались під краєм вікна. Тому висота сітки — з доступного місця:
 * весь слот першої таблиці (заголовок, панель, сітка, рядок стану — `SlotChrome`) уміщується у вікно під шапкою, але не вище 70vh
 * і не нижче `GridMinHeight`. Значення — CSS-змінна `--ecr-grid-h` на батьку слотів: її читають сітка (`DocumentGrid`), перший
 * екран великої таблиці (`sliceHeadPreview.css`) і зарезервована висота слота (`TableSlotMinHeight`) — усі три лишаються рівні.
 */
export const GridHeightVar = '--ecr-grid-h';

/** Висота сітки: змінна з доступного місця; без неї (стенд, тести) — 70vh, як доти. */
export const GridHeight = `var(${GridHeightVar}, 70vh)`;

/** Що слот має понад саму сітку (заголовок, панель, рядок стану, проміжки) — те саме, що `+ 160px` у `TableSlotMinHeight`. */
const SlotChrome = 160;
/** Запас під слотом до низу вікна. */
const BottomGap = 8;
/** Найменша висота сітки — щоб на низькому вікні сітка не зникала. */
const GridMinHeight = '12rem';

/** Найбільша поправка на обвʼязку, якої не знає `SlotChrome` (поля сторінки, рамка панелі, нижній рядок вкладок). */
const MaxExtra = 240;
/** Найбільше, на скільки сітку можна збільшити проти `SlotChrome` (коли обвʼязка слота менша за припущену). */
const MaxGrow = 80;
/** Порожнє місце під вмістом, що лишається, коли сторінка вже не прокручується. */
const TargetSlack = 12;

/**
 * Значення змінної для слота, що починається на `slotTop` px від верху сторінки. `extra` — виміряна поправка: на скільки
 * сторінка вийшла за вікно при `extra = 0` (✎ fx-b82-ui-meds: на 1366×768 обвʼязка слота була на ~45 px більша за `SlotChrome`).
 */
export function gridHeightFor(slotTop: number, extra = 0): string {
  const top = Math.max(0, Math.round(slotTop));
  const more = Math.min(MaxExtra, Math.max(-MaxGrow, Math.round(extra)));

  return `max(${GridMinHeight}, min(70vh, calc(100dvh - ${String(top + SlotChrome + BottomGap + more)}px)))`;
}

/**
 * Ставить `--ecr-grid-h` на батька слотів за верхом ПЕРШОГО слота в координатах сторінки (не вікна: прокрутка значення не
 * змінює). Перемір — при зміні розмірів сторінки (шапка виросла/зменшилась) і вікна; змінна пишеться лише коли змінилась.
 */
export function useGridFitHeight(firstSlot: () => HTMLElement | null, enabled: boolean, host?: RefObject<HTMLElement | null>): void {
  useEffect(() => {
    if (!enabled) return undefined;
    let frame = 0;
    let applied: { parent: HTMLElement; value: string } | null = null;
    // Поправка на обвʼязку, яку фіксована `SlotChrome` не покриває: знаходиться вимірюванням реальної прокрутки сторінки.
    let extra = 0;
    const apply = (): void => {
      const slot = firstSlot();
      const parent = host?.current ?? slot?.parentElement ?? null;
      if (slot === null || parent === null) return;
      // Режим «на весь екран» (`body[data-sheet-full]`) сам задає висоту сітки: змінна для звичайного виду йому не потрібна.
      if (document.body.hasAttribute('data-sheet-full')) return;
      const value = gridHeightFor(slot.getBoundingClientRect().top + window.scrollY, extra);
      if (applied !== null && applied.parent === parent && applied.value === value) return;
      if (applied !== null && applied.parent !== parent) applied.parent.style.removeProperty(GridHeightVar);
      parent.style.setProperty(GridHeightVar, value);
      applied = { parent, value };
    };
    // Сторінка все ще вища за вікно, а сітка вища за `GridMinHeight` (тоді прокрутка неминуча) — доважуємо на надлишок. Висота
    // слота й дерева лінійна від змінної, тож зазвичай одного кроку досить; кроків не більше трьох за вимір.
    const correct = (): void => {
      // Лише для сторінки з однією видимою таблицею (передано `host`): стос із багатьох слотів прокручується за задумом.
      if (host === undefined) return;
      const root = document.documentElement;
      // ⚠ Не залежить від того, чи змонтована сітка: слот-заглушка й змонтований слот резервують ту саму висоту (`TableSlotMinHeight`),
      // тож поправка знаходиться ДО появи сітки і висота слота на монтуванні не міняється (`lazyTables.spec.ts`).
      const floor = parseFloat(getComputedStyle(root).fontSize) * 12 + SlotChrome;
      for (let step = 0; step < 3; step += 1) {
        const overflow = root.scrollHeight - root.clientHeight;
        const slot = firstSlot();
        if (slot === null) return;
        if (overflow > 0) {
          if (extra >= MaxExtra || slot.getBoundingClientRect().height <= floor + 1) return;
          extra = Math.min(MaxExtra, extra + overflow);
          apply();
          continue;
        }
        // Сторінка не прокручується, але під вмістом лишилось більше порожнього місця, ніж `TargetSlack` (✎ fx-grid-fill-bottom: сітка
        // мусить доходити до низу вікна) — повертаємо надлишок сітці. Вміст — до низу останнього блоку сторінки.
        const content = document.getElementById('main-content')?.lastElementChild;
        if (content === null || content === undefined) return;
        const slack = root.clientHeight - content.getBoundingClientRect().bottom - TargetSlack;
        if (slack <= 8 || extra <= -MaxGrow) return;
        extra = Math.max(-MaxGrow, extra - slack);
        apply();
      }
    };
    const measure = (): void => {
      frame = 0;
      apply();
      correct();
    };
    const schedule = (): void => {
      if (frame === 0) frame = window.requestAnimationFrame(measure);
    };
    measure();
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule);
    observer?.observe(document.body);
    // Висота сторінки може зрости без зміни body (оболонка тримає висоту вікна): стежимо ще й за вмістом і першим слотом.
    const main = document.getElementById('main-content');
    if (main !== null) observer?.observe(main);
    const first = firstSlot();
    if (first !== null) observer?.observe(first);
    // Шапка, сітка й дерево доходять із запізненням — повторні виміри після монтування.
    const late = [600, 1800, 4000].map((delay) => window.setTimeout(schedule, delay));
    window.addEventListener('resize', schedule);

    return () => {
      if (frame !== 0) window.cancelAnimationFrame(frame);
      late.forEach((timer) => window.clearTimeout(timer));
      observer?.disconnect();
      window.removeEventListener('resize', schedule);
      applied?.parent.style.removeProperty(GridHeightVar);
    };
  }, [firstSlot, enabled, host]);
}
