import { useEffect, useRef, useState } from 'react';
import { pickDecisionMonth, useDecisionPicks } from '@/features/workflow/decisionTarget';
import type { SheetActionsModel } from '@/features/workflow/SheetActions';

/** Що з моделі дій потрібно для вибору місяця. */
type MonthActions = Pick<SheetActionsModel, 'submit' | 'approve' | 'reopen' | 'recall' | 'monthStates'>;

/**
 * ✎ P-1204-ACTION-BAR-A: місяць за замовчуванням — НАЙСТАРІШИЙ, що чекає дії цієї людини (подати чи затвердити/
 * відхилити); немає таких — найранішій затверджений, який вона може повернути, далі — той, що можна відкликати.
 * Чисте правило (тест); `null` — над жодним місяцем дій немає.
 */
export function defaultActionMonth(actions: MonthActions, preferred: number | null = null): number | null {
  // ✎ D-6: місяць із посилання черги погодження (`?decide=`), якщо людина може його вирішувати, — попереду решти.
  if (preferred !== null && (actions.approve?.options ?? []).includes(preferred)) return preferred;

  const waiting = [...(actions.approve?.options ?? []), ...(actions.submit?.options ?? [])];
  if (waiting.length > 0) return Math.min(...waiting);

  const returnable = actions.reopen?.options ?? [];
  if (returnable.length > 0) return Math.min(...returnable);

  const recallable = actions.recall.map((recall) => recall.periodKey).filter((key): key is number => key !== null);

  return recallable.length > 0 ? Math.min(...recallable) : null;
}

/**
 * Вибраний місяць панелі дій річного документа: явний вибір людини (меню місяців, позначка в заголовку колонки,
 * посилання «Review» черги) або місяць за замовчуванням. Цілі дій (`submit`, `approve`/`reject`, `reopen`) моделі
 * наводяться на вибраний місяць тими самими `pick`, що й ▾ раніше, — права, запити й підтвердження не змінено.
 */
export function useActionMonth(
  documentId: number,
  sheetDefId: number,
  actions: MonthActions,
  preferred: number | null = null,
): { readonly active: boolean; readonly selected: number | null; readonly choose: (periodKey: number) => void } {
  const active = actions.monthStates.length > 0;
  const picks = useDecisionPicks(documentId, sheetDefId);
  const [chosen, setChosen] = useState<{ readonly sheetDefId: number; readonly periodKey: number } | null>(null);

  const keys = actions.monthStates.map((month) => month.periodKey);
  const chosenHere = chosen !== null && chosen.sheetDefId === sheetDefId && keys.includes(chosen.periodKey) ? chosen.periodKey : null;
  const selected = active ? (chosenHere ?? defaultActionMonth(actions, preferred)) : null;

  const decide = (actions.approve?.options ?? []).join(',');
  const reopen = (actions.reopen?.options ?? []).join(',');
  const submit = actions.submit;
  const submitOptions = (submit?.options ?? []).join(',');

  // Ціль дій моделі — на вибраний місяць (лише там, де цей місяць узагалі доступний для дії).
  useEffect(() => {
    if (selected === null) return;
    if (decide.split(',').includes(String(selected))) pickDecisionMonth(documentId, sheetDefId, selected, 'Submitted');
    if (reopen.split(',').includes(String(selected))) pickDecisionMonth(documentId, sheetDefId, selected, 'Approved');
    if (submit !== null && !submit.checking && submit.periodKey !== selected && submitOptions.split(',').includes(String(selected))) {
      submit.pick(selected);
    }
  }, [documentId, sheetDefId, selected, decide, reopen, submitOptions, submit?.periodKey, submit?.checking]);

  // Позначка стану в заголовку колонки / `?decide` задають ціль ззовні — панель іде за нею.
  const last = useRef({ decide: picks.decide, reopen: picks.reopen });
  useEffect(() => {
    const before = last.current;
    last.current = { decide: picks.decide, reopen: picks.reopen };
    const next = picks.decide !== before.decide ? picks.decide : picks.reopen !== before.reopen ? picks.reopen : null;
    if (next !== null && next !== selected) setChosen({ sheetDefId, periodKey: next });
  }, [picks.decide, picks.reopen]);

  return { active, selected, choose: (periodKey) => setChosen({ sheetDefId, periodKey }) };
}
