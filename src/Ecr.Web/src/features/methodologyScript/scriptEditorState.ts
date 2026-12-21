import { EcrApiError } from '@/api/client';
import type { ScriptDiagnosticDto } from './types';

/**
 * Script editor text state: what is in the field, what is on the server, which hash
 * to send as `expectedHash`. A pure reducer without React and network.
 */

export interface ScriptEditorState {
  /** Text in the editor. */
  readonly text: string;
  /** Text known to be on the server. */
  readonly savedText: string;
  /** Hash of the server text: `expectedHash` of the next save. */
  readonly hash: string;
  /** The server refused to save: the text was changed elsewhere (`scriptChanged`). */
  readonly conflict: boolean;
}

export type ScriptEditorAction =
  /** Loaded from the server (first read or "Reload"). */
  | { readonly type: 'loaded'; readonly text: string; readonly hash: string }
  /** The person changed the text. */
  | { readonly type: 'edited'; readonly text: string }
  /** Text `submitted` was saved; the field may have moved on while the request was in flight. */
  | { readonly type: 'saved'; readonly submitted: string; readonly hash: string }
  /** `409 scriptChanged`. */
  | { readonly type: 'conflict' };

export const EmptyScriptEditorState: ScriptEditorState = {
  text: '',
  savedText: '',
  hash: '',
  conflict: false,
};

export function scriptEditorReducer(
  state: ScriptEditorState,
  action: ScriptEditorAction,
): ScriptEditorState {
  switch (action.type) {
    case 'loaded':
      return { text: action.text, savedText: action.text, hash: action.hash, conflict: false };
    case 'edited':
      return action.text === state.text ? state : { ...state, text: action.text };
    case 'saved':
      return { ...state, savedText: action.submitted, hash: action.hash, conflict: false };
    case 'conflict':
      return { ...state, conflict: true };
  }
}

/** Whether there are unsaved edits. */
export function isScriptDirty(state: ScriptEditorState): boolean {
  return state.text !== state.savedText;
}

/**
 * Whether "Save" is available: there is something to save, the version can be edited and the body is not
 * empty (the server rejects empty text with `422 scriptEmpty`).
 */
export function canSaveScript(state: ScriptEditorState, readOnly: boolean): boolean {
  return !readOnly && !state.conflict && isScriptDirty(state) && state.text.trim() !== '';
}

/** Body of `PUT …/script`: an empty hash (no text yet) is not sent. */
export function saveScriptBody(state: ScriptEditorState): {
  readonly text: string;
  readonly expectedHash?: string;
} {
  return state.hash === ''
    ? { text: state.text }
    : { text: state.text, expectedHash: state.hash };
}

export const ScriptChangedMessageKey = 'err.ECR-CALC-0409.scriptChanged';

/** Whether this is `409 ECR-CALC-0409.scriptChanged` (hash mismatch). */
export function isScriptChangedError(error: unknown): boolean {
  if (!(error instanceof EcrApiError)) return false;
  if (error.problem.errorCode !== 'ECR-CALC-0409') return false;

  return error.problem.extensions2?.['messageKey'] === ScriptChangedMessageKey;
}

const NoDiagnostics: readonly ScriptDiagnosticDto[] = [];

/**
 * Diagnostics for underlining and the problem list. ⛔ Diagnostics of the saved text (lines and columns) are shown
 * only while the editor text is that text: otherwise underlining would land on foreign lines (validation has not answered yet, failed
 * or the text is empty: `validate` is not called for empty text, and the previous answer must not "stick").
 */
export function liveDiagnostics(args: {
  readonly text: string;
  readonly savedText: string;
  readonly validated: readonly ScriptDiagnosticDto[] | undefined;
  readonly saved: readonly ScriptDiagnosticDto[] | undefined;
}): readonly ScriptDiagnosticDto[] {
  if (args.text.trim() === '') return NoDiagnostics;
  if (args.validated !== undefined) return args.validated;
  return args.text === args.savedText ? (args.saved ?? NoDiagnostics) : NoDiagnostics;
}

/** Replaces `[start, end)` of the text: applying "Edit as table". */
export function replaceTextRange(text: string, start: number, end: number, replacement: string): string {
  return text.slice(0, start) + replacement + text.slice(end);
}
