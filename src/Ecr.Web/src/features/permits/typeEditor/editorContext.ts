import { createContext, useContext } from 'react';
import type { PermitType } from '../api/types';
import type { DraftProblem, TypeDraft } from './draftModel';

/*
 * Editor state for the PM-08c dialogs (Permits, PM-08b). The dialog takes a working copy, changes it
 * with pure `draftModel` functions via `apply` and, if the action goes to the server (publication, new version,
 * deletion), first `flush()` — saves the draft, and after the response passes it to `acceptServer`.
 */

/** Draft save state. */
export type SaveState =
  | { readonly kind: 'idle' }
  | { readonly kind: 'dirty'; readonly count: number }
  | { readonly kind: 'saving' }
  | { readonly kind: 'saved'; readonly at: Date }
  | { readonly kind: 'failed'; readonly count: number }
  | { readonly kind: 'conflict' };

export interface TypeEditorApi {
  /** Type code from the address. */
  readonly code: string;
  /** The latest thing known about the type on the server. */
  readonly type: PermitType;
  /** Working copy (what the screen shows). */
  readonly draft: TypeDraft;
  /** Whether it can be edited: only a draft (`hasUnpublishedChanges`). */
  readonly editable: boolean;
  readonly save: SaveState;
  /** What the copy lacks for the server to accept it (client checks with the same messageKey). */
  readonly problems: readonly DraftProblem[];
  /** The last save error (a conflict or another); none — `null`. */
  readonly saveError: unknown;
  /** Applies a change to the working copy and schedules a save. For a non-editable type — does nothing. */
  apply(change: (draft: TypeDraft) => TypeDraft): void;
  /** Saves now and waits. `true` — the server has everything that is on screen. */
  flush(): Promise<boolean>;
  /** Passes the server response (after publication or a new version) as the new saved base. */
  acceptServer(type: PermitType): void;
  /** Retries the save after an error. */
  retry(): void;
  /** Rereads the type from the server, discarding the unsaved (after a conflict). */
  reload(): Promise<void>;
}

export const TypeEditorContext = createContext<TypeEditorApi | null>(null);

/** Editor state; outside the editor page — a programmer error. */
export function useTypeEditorApi(): TypeEditorApi {
  const api = useContext(TypeEditorContext);
  if (api === null) throw new Error('useTypeEditorApi: потрібен TypeEditorContext.Provider (сторінка редактора типу).');
  return api;
}
