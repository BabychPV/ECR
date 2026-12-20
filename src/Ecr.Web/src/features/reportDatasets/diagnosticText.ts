import { hasText, t } from '@/shared/i18n';
import type { DatasetDiagnostic } from './api';

/**
 * The check remark text in the interface language: the server gives a catalog key (`rds.check.*`, `rds.coverage.*`) and
 * substitutions, the client reads the string with the same `t()`. If the key is not in the catalog (an old catalog in the cache) — the server's
 * fallback English text, not `⟦…⟧`.
 */
export function diagnosticText(diagnostic: DatasetDiagnostic): string {
  return hasText(diagnostic.messageKey) ? t(diagnostic.messageKey, diagnostic.messageParams ?? undefined) : diagnostic.message;
}

/** Where the remark is: «Source 2 · Volume», «Source 2», «Volume» or empty for remarks about the dataset as a whole. */
export function diagnosticPlace(diagnostic: DatasetDiagnostic): string {
  const parts: string[] = [];
  if (diagnostic.sourceOrdinal !== null && diagnostic.sourceOrdinal !== undefined) {
    parts.push(t('reportDatasets.editor.sourceN', { n: diagnostic.sourceOrdinal }));
  }

  if (diagnostic.columnCode !== null && diagnostic.columnCode !== undefined && diagnostic.columnCode.length > 0) {
    parts.push(diagnostic.columnCode);
  }

  return parts.join(' · ');
}
