import { useEffect, useRef, useState } from 'react';
import { pickDecisionMonth, useDecisionPicks, useMarkedMonth } from '@/features/workflow/decisionTarget';
import type { SheetActionsModel } from '@/features/workflow/SheetActions';

/** /** What of the action model is needed to choose a month. */
type MonthActions = Pick<SheetActionsModel, 'submit' | 'approve' | 'reopen' | 'recall' | 'monthStates'>;

/**
 * ✎ P-1204-ACTION-BAR-A: the default month is the OLDEST one waiting for this person's action (submit or approve/
 * reject); if none — the earliest approved one she can return, then — the one that can be withdrawn.
 * A pure rule (test); `null` — no actions over any month.
 */
export function defaultActionMonth(actions: MonthActions, preferred: number | null = null): number | null {
  // ✎ D-6: the month from the approval-queue link (`?decide=`), if the person can decide it, — ahead of the rest.
  if (preferred !== null && (actions.approve?.options ?? []).includes(preferred)) return preferred;

  const waiting = [...(actions.approve?.options ?? []), ...(actions.submit?.options ?? [])];
  if (waiting.length > 0) return Math.min(...waiting);

  const returnable = actions.reopen?.options ?? [];
  if (returnable.length > 0) return Math.min(...returnable);

  const recallable = actions.recall.map((recall) => recall.periodKey).filter((key): key is number => key !== null);

  return recallable.length > 0 ? Math.min(...recallable) : null;
}

/** The chosen month kept outside: in the address of the page, one for the strip, the title, the decisions and the grid. */
export interface MonthInAddress {
  readonly month: number | null;
  readonly choose: (periodKey: number) => void;
}

/**
 * The selected month of the yearly document's action panel: an explicit person choice (month menu, marker in the column header,
 * the queue's "Review" link) or the default month. The model's action targets (`submit`, `approve`/`reject`, `reopen`)
 * are pointed at the selected month by the same `pick` as the ▾ before — permissions, requests and confirmations are unchanged.
 */
export function useActionMonth(
  documentId: number,
  sheetDefId: number,
  actions: MonthActions,
  preferred: number | null = null,
  address: MonthInAddress | null = null,
): { readonly active: boolean; readonly selected: number | null; readonly choose: (periodKey: number) => void } {
  const active = actions.monthStates.length > 0;
  const picks = useDecisionPicks(documentId, sheetDefId);
  const [own, setOwn] = useState<{ readonly sheetDefId: number; readonly periodKey: number } | null>(null);
  const chosen = address === null ? own : address.month === null ? null : { sheetDefId, periodKey: address.month };
  const setChosen = (next: { readonly sheetDefId: number; readonly periodKey: number }): void =>
    address === null ? setOwn(next) : address.choose(next.periodKey);

  const keys = actions.monthStates.map((month) => month.periodKey);
  const chosenHere = chosen !== null && chosen.sheetDefId === sheetDefId && keys.includes(chosen.periodKey) ? chosen.periodKey : null;
  const selected = active ? (chosenHere ?? defaultActionMonth(actions, preferred)) : null;

  const decide = (actions.approve?.options ?? []).join(',');

  // ✎ fx-returned-reason-year-strip: a link names the month («Returned» in My tasks). A RETURNED month is chosen, once: the page drops the
  // parameter from the address right after. Any other month that is not waiting for a decision is still ignored (the queue's rule).
  const named = preferred !== null && actions.monthStates.some((month) => month.periodKey === preferred && month.status === 'Rejected') ? preferred : null;
  useEffect(() => {
    if (named !== null) setChosen({ sheetDefId, periodKey: named });
  }, [named, sheetDefId]);
  const reopen = (actions.reopen?.options ?? []).join(',');
  const submit = actions.submit;
  const submitOptions = (submit?.options ?? []).join(',');

  // The target this hook itself has set: its echo below is not a person's choice, or the default month would undo the one a link named.
  const issued = useRef<number | null>(null);

  // The model's action target — on the selected month (only where that month is available for the action at all).
  useEffect(() => {
    if (selected === null) return;
    if (decide.split(',').includes(String(selected))) {
      issued.current = selected;
      pickDecisionMonth(documentId, sheetDefId, selected, 'Submitted');
    }
    if (reopen.split(',').includes(String(selected))) {
      issued.current = selected;
      pickDecisionMonth(documentId, sheetDefId, selected, 'Approved');
    }
    if (submit !== null && !submit.checking && submit.periodKey !== selected && submitOptions.split(',').includes(String(selected))) {
      submit.pick(selected);
    }
  }, [documentId, sheetDefId, selected, decide, reopen, submitOptions, submit?.periodKey, submit?.checking]);

  // The state marker in the column header / `?decide` set the target from outside — the panel follows it.
  const last = useRef({ decide: picks.decide, reopen: picks.reopen });
  useEffect(() => {
    const before = last.current;
    last.current = { decide: picks.decide, reopen: picks.reopen };
    const next = picks.decide !== before.decide ? picks.decide : picks.reopen !== before.reopen ? picks.reopen : null;
    const echo = next !== null && next === issued.current;
    issued.current = null;
    if (next !== null && !echo && next !== selected) setChosen({ sheetDefId, periodKey: next });
  }, [picks.decide, picks.reopen]);

  // A click on the mark of a column, also when that month is the target already.
  const marked = useMarkedMonth(documentId, sheetDefId);
  const lastMarked = useRef(marked?.seq ?? 0);
  useEffect(() => {
    if (marked === null || marked.seq === lastMarked.current) return;
    lastMarked.current = marked.seq;
    if (marked.periodKey !== selected) setChosen({ sheetDefId, periodKey: marked.periodKey });
  }, [marked]);

  return { active, selected, choose: (periodKey) => setChosen({ sheetDefId, periodKey }) };
}
