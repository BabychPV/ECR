import type { DiagnosticInfo } from '@/api/types';
import { t } from '@/shared/i18n';

/**
 * Converting server remarks into underlines in the editor.
 *
 * ⛔ The server returns the position as an OFFSET in characters from the start of the expression
 * (`ExpressionDiagnostic.Position`), while Monaco addresses text by line and column,
 * and both start from ONE. Three different coordinate systems in one conversion: if
 * you are off by one, the underline moves to a neighbouring character, and the user
 * will look for the error not where it is.
 *
 * ⚠ A pure function, separate from Monaco: rendering the editor in jsdom is impossible in
 * acceptable time, and it is exactly this arithmetic that breaks.
 */

/** Underline in the editor - Monaco coordinates, all starting from one. */
export interface EditorMarker {
  readonly startLineNumber: number;
  readonly startColumn: number;
  readonly endLineNumber: number;
  readonly endColumn: number;
  readonly message: string;
    /** Error code - shown alongside and searched for in the documentation. */
  readonly code: string;
}

/** Position in the text: line and column, both starting from one. */
interface Position {
  readonly lineNumber: number;
  readonly column: number;
}

/**
 * Builds underlines for all remarks.
 *
 * @param text Expression text - lines and columns are counted from it.
 * @param diagnostics Server remarks with offsets in characters.
 * @returns Underlines in Monaco coordinates.
 */
export function markersFor(
  text: string,
  diagnostics: readonly DiagnosticInfo[],
): readonly EditorMarker[] {
  return diagnostics.map((diagnostic) => {
    const start = positionAt(text, diagnostic.position);

        // ⚠ Length is at least one character. The server reports `Length = 1` for
        // all binding-level remarks (`ReferenceResolver`, `TypeChecker`,
        // `UnitChecker` - all three hard-coded), while a zero length would give an underline
        // zero pixels wide: the remark exists, but nothing is on the screen.
    const end = positionAt(text, diagnostic.position + Math.max(1, diagnostic.length));

    return {
      startLineNumber: start.lineNumber,
      startColumn: start.column,
      endLineNumber: end.lineNumber,
      endColumn: end.column,
      message: localizedMessage(diagnostic),
      code: diagnostic.code,
    };
  });
}

/**
 * Remark text in the interface language (`Q-303`).
 *
 * ⛔ `diagnostic.message` is the server's English fallback, not
 * the finished text to display: `Ecr.Expressions` is a separate library without
 * access to the string catalog (`IUiStringCatalog`), so localization is done not by the server
 * but by the client by key, with the same `t()` that reads the rest of the interface.
 *
 * ⚠ `messageKey` is not present on every diagnostic: binding-level remarks
 * (`ReferenceResolver`, `TypeChecker`, `UnitChecker`) were deliberately not touched
 * by this card (`docs/build/questions/Q-303.md`) - they have no key, and
 * `diagnostic.message` remains the only text there is.
 */
export function localizedMessage(diagnostic: DiagnosticInfo): string {
  if (diagnostic.messageKey === null || diagnostic.messageKey === undefined) {
    return diagnostic.message;
  }

  return t(diagnostic.messageKey, diagnostic.messageParams ?? undefined);
}

/**
 * Offset in characters → Monaco line and column.
 *
 * ⚠ An offset beyond the text is not an error and is not clamped to the last
 * character: "unexpected end of expression" comes with a position equal to the
 * LENGTH of the text (the synthetic `EndOfInput` token). Clamping it would mean
 * underlining the last typed character instead of the empty place after it -
 * i.e. pointing at correct text as an error.
 */
export function positionAt(text: string, offset: number): Position {
  const safe = Math.max(0, Math.min(offset, text.length));

  let lineNumber = 1;
  let lineStart = 0;

  for (let i = 0; i < safe; i++) {
    if (text[i] === '\n') {
      lineNumber++;
      lineStart = i + 1;
    }
  }

  return { lineNumber, column: safe - lineStart + 1 };
}
