import { createContext, useContext, useMemo } from 'react';
import { useSearchParams } from 'react-router-dom';

/*
 * Connection point of the type builder dialogs (Permits, PM-08b → PM-08c).
 *
 * Editor buttons (PM-08b) do NOT open dialogs themselves: they call `EditorActions`. PM-08c
 * implements the dialogs and reads `?dialog=<id>` (`readDialog`); the default implementation below only sets the
 * address parameter, so without PM-08c the buttons honestly show nothing, and the dialog is opened
 * by a link and works with the "Back" button. Identifiers are the same as in the mockup
 * (`ctx.openDialog('…')` in `screens-permits.js`, section 4).
 */

/** Editor page address parameters. */
export const EditorParams = {
  /** Tab: `structure` (default) | `rules` | `versions`. */
  tab: 'tab',
  /** Selected tree table; none — the first, `__head` — "Permit details". */
  table: 't',
  /** Code of the column opened in the inspector. */
  panel: 'panel',
  /** Open dialog (see `EditorDialogId`). */
  dialog: 'dialog',
  /** Table the `delete-table` dialog refers to. */
  target: 'table',
} as const;

/** "Permit details" node in the tree (the `?t=` value). */
export const HeadNode = '__head';

/** Dialog identifiers. */
export const EditorDialogIds = [
  'add-table',
  'add-column',
  'add-series',
  'delete-table',
  'add-rule',
  'publish-type',
  'new-version',
  'delete-type',
] as const;
export type EditorDialogId = (typeof EditorDialogIds)[number];

/** Editor actions that open dialogs. */
export interface EditorActions {
  openAddTable(): void;
  openAddColumn(): void;
  openAddSeries(): void;
  openDeleteTable(tableCode: string): void;
  openAddRule(): void;
  openPublish(): void;
  openNewVersion(): void;
  openDeleteType(): void;
}

/** Open dialog from the address: an unknown identifier — `null`. */
export function readDialog(params: URLSearchParams): { id: EditorDialogId; tableCode: string | null } | null {
  const id = params.get(EditorParams.dialog);
  if (id === null || !(EditorDialogIds as readonly string[]).includes(id)) return null;
  return { id: id as EditorDialogId, tableCode: params.get(EditorParams.target) };
}

/** New address after opening a dialog: the other parameters (tab, table, inspector) stay. */
export function withDialog(params: URLSearchParams, id: EditorDialogId, tableCode?: string): URLSearchParams {
  const next = new URLSearchParams(params);
  next.set(EditorParams.dialog, id);
  if (tableCode === undefined) next.delete(EditorParams.target);
  else next.set(EditorParams.target, tableCode);
  return next;
}

/** New address after closing a dialog. */
export function withoutDialog(params: URLSearchParams): URLSearchParams {
  const next = new URLSearchParams(params);
  next.delete(EditorParams.dialog);
  next.delete(EditorParams.target);
  return next;
}

/** The PM-08c provider (or a test) replaces the default implementation. */
export const TypeEditorActionsContext = createContext<EditorActions | null>(null);

/** Default implementation: puts `?dialog=<id>` in the address (a history entry — "Back" closes the dialog). */
export function useUrlEditorActions(): EditorActions {
  const [params, setParams] = useSearchParams();

  return useMemo(() => {
    const open = (id: EditorDialogId, tableCode?: string): void => setParams(withDialog(params, id, tableCode));
    return {
      openAddTable: () => open('add-table'),
      openAddColumn: () => open('add-column'),
      openAddSeries: () => open('add-series'),
      openDeleteTable: (tableCode) => open('delete-table', tableCode),
      openAddRule: () => open('add-rule'),
      openPublish: () => open('publish-type'),
      openNewVersion: () => open('new-version'),
      openDeleteType: () => open('delete-type'),
    };
  }, [params, setParams]);
}

/** Actions for buttons: from the context if PM-08c provided it, otherwise the default ones. */
export function useEditorActions(): EditorActions {
  const provided = useContext(TypeEditorActionsContext);
  const fallback = useUrlEditorActions();
  return provided ?? fallback;
}
