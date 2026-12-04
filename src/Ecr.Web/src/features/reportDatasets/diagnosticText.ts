import { hasText, t } from '@/shared/i18n';
import type { DatasetDiagnostic } from './api';

/**
 * Текст зауваження перевірки мовою інтерфейсу: сервер дає ключ каталогу (`rds.check.*`, `rds.coverage.*`) і
 * підстановки, клієнт читає рядок тим самим `t()`. Ключа в каталозі немає (старий каталог у кеші) — запасний
 * англійський текст сервера, а не `⟦…⟧`.
 */
export function diagnosticText(diagnostic: DatasetDiagnostic): string {
  return hasText(diagnostic.messageKey) ? t(diagnostic.messageKey, diagnostic.messageParams ?? undefined) : diagnostic.message;
}

/** Де зауваження: «Джерело 2 · Volume», «Джерело 2», «Volume» або порожньо для зауважень про набір загалом. */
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
