import type { IssueSummary } from './issues/documentIssuesModel';

/**
 * ✎ fx-issues-counters-1215 (людина, live b74): тост «Validate» рахується з ТОГО САМОГО підсумку, що кнопка Issues, вкладки
 * і «!» шапки (`issueSummary`), і називає обидві області — увесь документ і цей аркуш.
 *
 * ⛔ Доти (b26) тост зводив помилки правил із відповіді перевірки (один період) з пунктами Issues поза правилами (увесь
 * документ, знімок ДО перевірки) і казав «Data rules: no errors. Issues still lists 24 error(s)» поруч із «0 on this sheet ·
 * 49 in document»: три числа, три області, жодна не названа. Тепер «немає помилок» тост каже лише коли в документі їх
 * справді 0.
 */
export interface ValidationToast {
  readonly color: 'green' | 'statusWarning' | 'statusError';
  readonly key: 'document.validation.summaryErrors' | 'document.validation.summaryWarnings' | 'document.validation.clean';
  readonly params: Readonly<Record<string, string | number>>;
  /** Чи пропонувати «Show issues». */
  readonly offerIssues: boolean;
}

/**
 * Що сказати після ручної перевірки:
 * - у документі є помилки — червоний: документ (помилки, попередження) і цей аркуш (помилки, попередження);
 * - лише попередження — жовтий, ті самі області;
 * - нічого — зелений.
 */
export function validationToastFor(summary: IssueSummary, sheetName: string): ValidationToast {
  const params = {
    errors: summary.document.errors,
    warnings: summary.document.warnings,
    sheet: sheetName,
    sheetErrors: summary.sheet.errors,
    sheetWarnings: summary.sheet.warnings,
  };
  if (summary.document.errors > 0) return { color: 'statusError', key: 'document.validation.summaryErrors', params, offerIssues: true };
  if (summary.document.warnings > 0) return { color: 'statusWarning', key: 'document.validation.summaryWarnings', params, offerIssues: true };

  return { color: 'green', key: 'document.validation.clean', params, offerIssues: false };
}
