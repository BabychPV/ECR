import { useSyncExternalStore } from 'react';

/**
 * ✎ doc-header-redesign (макет v5, рядок 3): місця в шапці документа для елементів, що живуть в інших чанках —
 * кнопки інспектора («Issues · Discussion · History», `DocumentInspector`) і згорнута «Document header»
 * (`DocumentHeaderPanel`). Шапка реєструє елемент-місце ref-ом, власники малюють у нього порталом; поки місця немає
 * (чанк шапки ще вантажиться, окремий рендер у тестах), власник малює на своєму місці, як раніше.
 */
/** ✎ doc-head-a2: `strip` — місце смуги місяців у рядку назви документа (`PageHeader` сторінки). */
export type HeadSlotName = 'header' | 'inspector' | 'inspectorBelow' | 'strip';

const slots: Record<HeadSlotName, HTMLElement | null> = { header: null, inspector: null, inspectorBelow: null, strip: null };
const listeners = new Set<() => void>();

function setSlot(name: HeadSlotName, element: HTMLElement | null): void {
  if (slots[name] === element) return;
  slots[name] = element;
  for (const listener of listeners) listener();
}

/** Ref-колбеки місць (стабільні: однакова функція між рендерами). */
export const headSlotRef = {
  header: (element: HTMLElement | null): void => setSlot('header', element),
  inspector: (element: HTMLElement | null): void => setSlot('inspector', element),
  /** ✎ fx-sheet-header-ui: «Discussion · History» — рядком ПІД кнопками дій, праворуч. */
  inspectorBelow: (element: HTMLElement | null): void => setSlot('inspectorBelow', element),
  strip: (element: HTMLElement | null): void => setSlot('strip', element),
} as const;

function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

/** Елемент-місце в шапці або `null` (шапки немає — малювати на своєму місці). */
export function useHeadSlot(name: HeadSlotName): HTMLElement | null {
  return useSyncExternalStore(
    subscribe,
    () => slots[name],
    () => null,
  );
}
