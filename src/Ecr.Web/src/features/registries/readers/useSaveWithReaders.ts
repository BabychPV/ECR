import { useEffect, useRef } from 'react';
import { useMutation } from '@tanstack/react-query';
import { registryValueReaders, type RegistryValueReaders } from './api';

/** What the person is asked before the save. */
export interface ReadersQuestion {
  /** Who reads the changed values; `null` - it could not be checked. */
  readonly readers: RegistryValueReaders | null;
  readonly onSave: () => void;
  readonly onKeepEditing: () => void;
  /** Where the focus was when the person asked to save. */
  readonly focusFrom: Element | null;
}

/**
 * F158: a save that first asks which formulas and scripts read the changed values of existing records. Nobody reads them - it saves at
 * once; somebody does, or it could not be checked - the person decides. Nothing is asked for new records: no formula knows them yet.
 *
 * @param changedFields Fields with a changed value in existing records, as they are now.
 * @param canSave Whether what is there now may be saved: it can be edited on while the question is open.
 */
export function useSaveWithReaders(
  code: string,
  changedFields: readonly string[],
  canSave: boolean,
  save: () => void,
): { readonly request: () => void; readonly asking: boolean; readonly question: ReadersQuestion | null } {
  const latest = useRef({ changedFields, canSave, save });
  latest.current = { changedFields, canSave, save };
  const focusFrom = useRef<Element | null>(null);

  const ask = useMutation({
    // The failure is said in the question.
    meta: { handled: true },
    mutationFn: (fields: readonly string[]) => registryValueReaders(code, fields),
  });

  const start = (fields: readonly string[]): void => {
    ask.mutate(fields, {
      // Of this call, not of the mutation: it does not run after the dialog is closed, and a save must not either.
      onSuccess: (readers) => {
        if (readers.total === 0) proceed(fields);
      },
    });
  };

  /** The values may have been edited on while the question was open: a field nobody asked about is asked first. */
  const proceed = (asked: readonly string[]): void => {
    if (!latest.current.canSave) {
      // What is wrong stands in the page already.
      ask.reset();
      return;
    }
    const rest = latest.current.changedFields.filter((field) => !asked.includes(field));
    if (rest.length > 0) {
      start([...asked, ...rest]);
      return;
    }
    ask.reset();
    latest.current.save();
  };

  const request = (): void => {
    if (ask.isPending || !latest.current.canSave) return;
    focusFrom.current = document.activeElement;
    if (latest.current.changedFields.length === 0) latest.current.save();
    else start(latest.current.changedFields);
  };

  const open = ask.error !== null || (ask.data !== undefined && ask.data.total > 0);

  // The changes it was about are undone: there is nothing to ask any more.
  const gone = open && !changedFields.some((field) => (ask.variables ?? []).includes(field));
  const { reset } = ask;
  useEffect(() => {
    if (gone) reset();
  }, [gone, reset]);

  return {
    request,
    asking: ask.isPending,
    question: open && !gone
      ? { readers: ask.data ?? null, onSave: () => proceed(ask.variables ?? []), onKeepEditing: () => ask.reset(), focusFrom: focusFrom.current }
      : null,
  };
}
