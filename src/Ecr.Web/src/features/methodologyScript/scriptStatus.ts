import { t } from '@/shared/i18n';
import { localizedScriptMessage } from './scriptMarkers';
import type { ScriptDiagnosticDto } from './types';

/**
 * Status line under the script editor.
 *
 * ✎ 24.11 (UI pass, person's screenshot): a new draft from the template shows one problem: "no `rows from` at all"
 * (the template is deliberately commented out: it computes nothing). A bare "1 problem" with a red counter read as
 * a broken template; now the ONE problem is named right in the status line, which is also a hint about where to start.
 */
export function scriptStatusText(args: {
  readonly pausedSeconds: number | null;
  readonly checking: boolean;
  readonly diagnostics: readonly ScriptDiagnosticDto[];
}): string {
  if (args.pausedSeconds !== null) return t('methodologyScript.checksPaused', { seconds: args.pausedSeconds });
  if (args.checking) return t('methodologyScript.checking');

  const [first] = args.diagnostics;
  if (first === undefined) return t('methodologyScript.problems.none');
  if (args.diagnostics.length === 1) {
    return t('methodologyScript.problemSingle', { message: localizedScriptMessage(first) });
  }

  return t('methodologyScript.problemCount', { count: args.diagnostics.length });
}
