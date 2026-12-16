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

/** Значення змінної для слота, що починається на `slotTop` px від верху сторінки. */
export function gridHeightFor(slotTop: number): string {
  const top = Math.max(0, Math.round(slotTop));

  return `max(${GridMinHeight}, min(70vh, calc(100dvh - ${String(top + SlotChrome + BottomGap)}px)))`;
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
    const measure = (): void => {
      frame = 0;
      const slot = firstSlot();
      const parent = host?.current ?? slot?.parentElement ?? null;
      if (slot === null || parent === null) return;
      const value = gridHeightFor(slot.getBoundingClientRect().top + window.scrollY);
      if (applied !== null && applied.parent === parent && applied.value === value) return;
      if (applied !== null && applied.parent !== parent) applied.parent.style.removeProperty(GridHeightVar);
      parent.style.setProperty(GridHeightVar, value);
      applied = { parent, value };
    };
    const schedule = (): void => {
      if (frame === 0) frame = window.requestAnimationFrame(measure);
    };
    measure();
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(schedule);
    observer?.observe(document.body);
    window.addEventListener('resize', schedule);

    return () => {
      if (frame !== 0) window.cancelAnimationFrame(frame);
      observer?.disconnect();
      window.removeEventListener('resize', schedule);
      applied?.parent.style.removeProperty(GridHeightVar);
    };
  }, [firstSlot, enabled, host]);
}
