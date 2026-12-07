import { useEffect, useReducer, useState } from 'react';

/**
 * ⛔ integ-fx-grid-freshness AC-3 (тестер A-03: «100», введене по 60 мс/символ у свіжий документ, збережено як «10»): нове
 * `source` RevoGrid (`dataSourceChanged` → `setData`) посеред вводу перемальовує редактор — `revogr-edit` отримує новий
 * `editCell` із моделі, і набране після першого символу губиться. Фонове перечитування зрізу (кінець перерахунку, чужа
 * правка, «Refresh») тепер не доходить до сітки, доки редактор комірки відкритий: нові рядки віддаються, щойно він закрився.
 *
 * ⚠ Тримається лише `source` сітки: рядок формули, підсумки й «потрібне значення» читають свіжі рядки, як і доти.
 */

const EditWrapper = '.edit-input-wrapper';

/** Як часто, поки рядки притримано, перевіряти, чи редактор уже закрився. */
export const EditorCloseCheckMs = 50;

/** Чи відкритий у контейнері редактор комірки RevoGrid. */
export function editorOpenIn(container: ParentNode | null): boolean {
  return container !== null && container.querySelector(EditWrapper) !== null;
}

/**
 * `value`, але поки в `containerOf()` відкритий редактор комірки — попереднє значення; нове віддається після закриття.
 *
 * @param containerOf Контейнер сітки (читається щоразу: вузол з'являється після першого зрізу).
 */
export function useHeldWhileEditing<T>(value: T, containerOf: () => ParentNode | null): T {
  const [held, setHeld] = useState(value);
  const [, recheck] = useReducer((tick: number) => tick + 1, 0);
  const holding = held !== value && editorOpenIn(containerOf());

  // Похідний стан (дозволений React-патерн): редактора немає — прийняти нове значення.
  if (held !== value && !holding) setHeld(value);

  useEffect(() => {
    if (!holding) return undefined;
    const check = (): void => {
      if (!editorOpenIn(containerOf())) recheck();
    };
    // ✎ integ-fx-grid-requests AC-4: редактор зникає — нові рядки віддаються СПОЛУКОЮ з цим (спостерігач DOM), а не за ≤ 50 мс:
    // зафіксоване значення сітка малює з `source` (а не з власного сховища), тож у ці мілісекунди комірка «поверталась» до старого.
    const container = containerOf();
    const observer = container !== null && typeof MutationObserver !== 'undefined' ? new MutationObserver(check) : null;
    if (container !== null) observer?.observe(container as Node, { childList: true, subtree: true });
    const timer = setInterval(check, EditorCloseCheckMs);

    return () => {
      observer?.disconnect();
      clearInterval(timer);
    };
  }, [holding, containerOf]);

  return holding ? held : value;
}
