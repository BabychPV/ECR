import { t } from '@/shared/i18n';

/**
 * Rules of the nightly consistency check in display order — the same list as `ConsistencyCheckJob.KnownRules`
 * on the server (the `ConsistencyRuleCatalogTests` guard checks both and the catalog keys `consistency.rule.<CODE>`).
 *
 * ⚠ Audit 24.11: the "Rule" filter was free text, and with zero findings a person could not learn which rules exist at
 * all. Now — a list of known codes with human names.
 */
export const ConsistencyRuleCodes = [
  'ORPHANED_CELL',
  'BROKEN_FK',
  'ARCHIVE_CHECKSUM',
  'ARCHIVE_PART_OF_YEAR',
  'UNBOUND_CALCULATED_COLUMN',
  'UNSOURCED_FORMULA_COLUMN',
  'NON_CURRENT_RUN_ROWS',
  'STALE_APPROVED_DEPENDENT',
  'RECALCULATION_UNREADABLE',
  'SOURCE_UNIT_NOT_OF_CELL',
  'CALC_RESULT_VERSION_NOT_EFFECTIVE',
  'EFFECTIVE_VERSION_FORMULAS',
  'ROW_INPUTS_COMPLETE_NO_RESULT',
  'CURRENT_RUN_NO_RESULTS_WITH_BINDINGS',
  'CALC_ISSUE_WITHOUT_RUN',
  'OUTPUT_WITHOUT_BINDING',
  'BINDING_DEAD_COLUMN',
  'RESULT_COLUMN_OTHER_UNIT',
  'BINDING_YEAR_COLUMN',
  'CALC_DUPLICATE_CURRENT_RESULT',
  'CALC_CURRENT_RUN_NOT_SUCCEEDED',
  'CALC_UNMARKED_INPUT_CHANGE',
  'CALC_PERIOD_MIXED_RUNS',
  'CALC_ORPHAN_CURRENT_RESULT',
  'CALC_DUPLICATE_SOURCE_ROW',
  'CALC_SUBJECT_FAILED_AFTER_CURRENT',
  'APPROVED_MONTH_CHANGED',
  'FIELD_ROLE_MISSING',
  'MONTHS_IN_ROWS',
] as const;

/** A rule code known to the client. */
export type ConsistencyRuleCode = (typeof ConsistencyRuleCodes)[number];

/**
 * A human rule name in the interface language; an unknown code — as is.
 *
 * ⚠ Keys are LITERALS: the catalog guards look exactly for a `t('…')` call, and would not see a composed key.
 */
export function ruleLabel(code: string): string {
  switch (code) {
    case 'ORPHANED_CELL':
      return t('consistency.rule.ORPHANED_CELL');
    case 'BROKEN_FK':
      return t('consistency.rule.BROKEN_FK');
    case 'ARCHIVE_CHECKSUM':
      return t('consistency.rule.ARCHIVE_CHECKSUM');
    case 'UNBOUND_CALCULATED_COLUMN':
      return t('consistency.rule.UNBOUND_CALCULATED_COLUMN');
    case 'UNSOURCED_FORMULA_COLUMN':
      return t('consistency.rule.UNSOURCED_FORMULA_COLUMN');
    case 'NON_CURRENT_RUN_ROWS':
      return t('consistency.rule.NON_CURRENT_RUN_ROWS');
    case 'STALE_APPROVED_DEPENDENT':
      return t('consistency.rule.STALE_APPROVED_DEPENDENT');
    case 'ARCHIVE_PART_OF_YEAR': // hardcode-ok: server rule code
      return t('consistency.rule.ARCHIVE_PART_OF_YEAR');
    case 'RECALCULATION_UNREADABLE':
      return t('consistency.rule.RECALCULATION_UNREADABLE');
    case 'SOURCE_UNIT_NOT_OF_CELL': // hardcode-ok: server rule code
      return t('consistency.rule.SOURCE_UNIT_NOT_OF_CELL');
    case 'CALC_RESULT_VERSION_NOT_EFFECTIVE':
      return t('consistency.rule.CALC_RESULT_VERSION_NOT_EFFECTIVE');
    case 'EFFECTIVE_VERSION_FORMULAS':
      return t('consistency.rule.EFFECTIVE_VERSION_FORMULAS');
    case 'ROW_INPUTS_COMPLETE_NO_RESULT':
      return t('consistency.rule.ROW_INPUTS_COMPLETE_NO_RESULT');
    case 'CURRENT_RUN_NO_RESULTS_WITH_BINDINGS':
      return t('consistency.rule.CURRENT_RUN_NO_RESULTS_WITH_BINDINGS');
    case 'CALC_ISSUE_WITHOUT_RUN':
      return t('consistency.rule.CALC_ISSUE_WITHOUT_RUN');
    case 'OUTPUT_WITHOUT_BINDING':
      return t('consistency.rule.OUTPUT_WITHOUT_BINDING');
    case 'BINDING_DEAD_COLUMN':
      return t('consistency.rule.BINDING_DEAD_COLUMN');
    case 'RESULT_COLUMN_OTHER_UNIT':
      return t('consistency.rule.RESULT_COLUMN_OTHER_UNIT');
    case 'BINDING_YEAR_COLUMN': // hardcode-ok: server rule code
      return t('consistency.rule.BINDING_YEAR_COLUMN');
    case 'CALC_DUPLICATE_CURRENT_RESULT': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_DUPLICATE_CURRENT_RESULT');
    case 'CALC_CURRENT_RUN_NOT_SUCCEEDED': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_CURRENT_RUN_NOT_SUCCEEDED');
    case 'CALC_UNMARKED_INPUT_CHANGE': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_UNMARKED_INPUT_CHANGE');
    case 'CALC_PERIOD_MIXED_RUNS': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_PERIOD_MIXED_RUNS');
    case 'CALC_ORPHAN_CURRENT_RESULT': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_ORPHAN_CURRENT_RESULT');
    case 'CALC_DUPLICATE_SOURCE_ROW': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_DUPLICATE_SOURCE_ROW');
    case 'CALC_SUBJECT_FAILED_AFTER_CURRENT': // hardcode-ok: server rule code
      return t('consistency.rule.CALC_SUBJECT_FAILED_AFTER_CURRENT');
    case 'APPROVED_MONTH_CHANGED': // hardcode-ok: server rule code
      return t('consistency.rule.APPROVED_MONTH_CHANGED');
    case 'FIELD_ROLE_MISSING': // hardcode-ok: server rule code
      return t('consistency.rule.FIELD_ROLE_MISSING');
    case 'MONTHS_IN_ROWS': // hardcode-ok: server rule code
      return t('consistency.rule.MONTHS_IN_ROWS');
    default:
      return code;
  }
}
