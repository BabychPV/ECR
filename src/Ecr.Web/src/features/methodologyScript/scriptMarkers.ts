import { hasText, t } from '@/shared/i18n';
import type { ScriptDiagnosticDto } from './types';

/**
 * Script diagnostics → Monaco underlining. A pure function (without Monaco).
 *
 * ⚠ Line and column from the server are already 1-based, as in Monaco, so there is no recalculation
 * of offsets here (unlike `expressions/markers.ts`).
 */

export interface ScriptMarker {
  readonly startLineNumber: number;
  readonly startColumn: number;
  readonly endLineNumber: number;
  readonly endColumn: number;
  readonly message: string;
  readonly code: string;
}

/** A diagnostic with the names close to the mistaken one. */
export interface HintedDiagnosticDto extends ScriptDiagnosticDto {
  readonly nearest?: readonly string[];
}

/** Text in the interface language by `messageKey`; without a key in the catalog, the fallback `message`. */
export function localizedScriptMessage(diagnostic: HintedDiagnosticDto): string {
  const nearest = diagnostic.nearest ?? [];
  const message = plainMessage(diagnostic);
  return nearest.length === 0 ? message : `${message} ${t('methodologyScript.didYouMean', { names: nearest.join(', ') })}`;
}

function plainMessage(diagnostic: ScriptDiagnosticDto): string {
  if (
    diagnostic.messageKey === null ||
    diagnostic.messageKey === '' ||
    !hasText(diagnostic.messageKey)
  ) {
    return diagnostic.message;
  }
  return t(diagnostic.messageKey, diagnostic.params ?? undefined);
}

/** Underlining for all diagnostics; length is at least one character. */
export function scriptMarkers(diagnostics: readonly HintedDiagnosticDto[]): ScriptMarker[] {
  return diagnostics.map((diagnostic) => {
    const line = Math.max(1, diagnostic.line);
    const column = Math.max(1, diagnostic.column);
    return {
      startLineNumber: line,
      startColumn: column,
      endLineNumber: line,
      endColumn: column + Math.max(1, diagnostic.length),
      message: localizedScriptMessage(diagnostic),
      code: diagnostic.code,
    };
  });
}
