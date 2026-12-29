import { humanRowKeyParams } from '@/features/grid/rowKeyText';
import { formatPeriodKey } from '@/shared/format';
import { t } from '@/shared/i18n';

/** Finding text for display and a flag whether it was translated by the catalog. */
export interface FindingText {
  /** What to show. */
  readonly text: string;

  /**
   * `true` — text from the catalog in the interface language; `false` — raw text as the job recorded it (findings before
   * translation, an unknown key): only under those does the screen keep the note "text is not translated".
   */
  readonly translated: boolean;
}

/**
 * Text of a consistency check finding (`aud.ConsistencyIssue.Message`) in the interface language.
 *
 * ⛔ Live audit 12.11: the English interface showed the job's Ukrainian service sentences ("Human decision 28.10…").
 * Now `ConsistencyCheckJob` writes an ENVELOPE `{"k":"consistency.finding.<RULE>","p":{…}}` (the same as in
 * `itg.JobProgress.Message`), and the translation is here.
 *
 * ⚠ A string that is NOT an envelope (findings recorded before this, and those written by the archiving procedure) is returned as is —
 * there is no other text in the database. Likewise an envelope with a key this file does not know: a raw string is more honest than a guessed
 * translation.
 *
 * ⚠ Keys are LITERALS, not `t(envelope.k)`: this way the `EndpointCoverageTests` guard sees each one and checks it against the seed.
 */
export function consistencyFindingText(raw: string): FindingText {
  const envelope = decode(raw);
  const text = envelope === null ? null : render(envelope.k, humanRowKeyParams({ ...envelope.p }));

  return text === null ? { text: raw, translated: false } : { text, translated: true };
}

interface Envelope {
  readonly k: string;
  readonly p?: Record<string, string>;
}

function decode(raw: string): Envelope | null {
  if (!raw.startsWith('{')) return null;

  try {
    const parsed: unknown = JSON.parse(raw);
    if (typeof parsed !== 'object' || parsed === null) return null;

    const candidate = parsed as { k?: unknown; p?: unknown };
    if (typeof candidate.k !== 'string' || candidate.k.length === 0) return null;
    if (candidate.p !== undefined && (typeof candidate.p !== 'object' || candidate.p === null)) return null;

    return candidate as Envelope;
  } catch {
    return null;
  }
}

/** J17: the key of a period by its name; a finding written before the kinds were in it keeps the keys. */
function withPeriodNames(params: Record<string, string>): Record<string, string> {
  const name = (key: string | undefined, kind: string | undefined): string | undefined =>
    key && kind ? formatPeriodKey(Number(key), kind) || key : key;

  return {
    ...params,
    periodKey: name(params.periodKey, params.periodKind) ?? '',
    sourcePeriodKey: name(params.sourcePeriodKey, params.sourcePeriodKind) ?? '',
  };
}

function render(key: string, params: Record<string, string>): string | null {
  switch (key) {
    case 'consistency.finding.ORPHANED_CELL':
      return t('consistency.finding.ORPHANED_CELL', params);
    case 'consistency.finding.BROKEN_FK':
      return t('consistency.finding.BROKEN_FK', params);
    case 'consistency.finding.BROKEN_FK_KEY_DISABLED':
      return t('consistency.finding.BROKEN_FK_KEY_DISABLED', params);
    case 'consistency.finding.BROKEN_FK_KEY_UNTRUSTED':
      return t('consistency.finding.BROKEN_FK_KEY_UNTRUSTED', params);
    case 'consistency.finding.BROKEN_FK_KEY_MISSING':
      return t('consistency.finding.BROKEN_FK_KEY_MISSING', params);
    case 'consistency.finding.ARCHIVE_CHECKSUM':
      return t('consistency.finding.ARCHIVE_CHECKSUM', params);
    case 'consistency.finding.ARCHIVE_TAMPER':
      return t('consistency.finding.ARCHIVE_TAMPER', params);
    case 'consistency.finding.UNBOUND_CALCULATED_COLUMN':
      return t('consistency.finding.UNBOUND_CALCULATED_COLUMN', params);
    case 'consistency.finding.UNSOURCED_FORMULA_COLUMN':
      return t('consistency.finding.UNSOURCED_FORMULA_COLUMN', params);
    case 'consistency.finding.NON_CURRENT_RUN_ROWS':
      return t('consistency.finding.NON_CURRENT_RUN_ROWS', params);
    // ✎ B80 N4: an approved month of a consumer whose source changed. The seed has ONE text for both reasons
    // (`reason`: `notApproved` | `reapproved`) — "no longer approved or approved again later".
    case 'consistency.finding.STALE_APPROVED_DEPENDENT':
      return t('consistency.finding.STALE_APPROVED_DEPENDENT', withPeriodNames(params));
    case 'consistency.finding.ARCHIVE_PART_OF_YEAR':
      return t('consistency.finding.ARCHIVE_PART_OF_YEAR', params);
    case 'consistency.finding.RECALCULATION_UNREADABLE':
      return t('consistency.finding.RECALCULATION_UNREADABLE', params);
    case 'consistency.finding.SOURCE_UNIT_NOT_OF_CELL':
      return t('consistency.finding.SOURCE_UNIT_NOT_OF_CELL', params);
    // ✎ 24.11 (audit "Consistency issues"): rules of calculation results and methodologies.
    case 'consistency.finding.CALC_RESULT_VERSION_NOT_EFFECTIVE':
      return t('consistency.finding.CALC_RESULT_VERSION_NOT_EFFECTIVE', params);
    case 'consistency.finding.CALC_RESULT_VERSION_NOT_EFFECTIVE_APPROVED':
      return t('consistency.finding.CALC_RESULT_VERSION_NOT_EFFECTIVE_APPROVED', params);
    case 'consistency.finding.EFFECTIVE_VERSION_FORMULAS':
      return t('consistency.finding.EFFECTIVE_VERSION_FORMULAS', params);
    case 'consistency.finding.ROW_INPUTS_COMPLETE_NO_RESULT':
      return t('consistency.finding.ROW_INPUTS_COMPLETE_NO_RESULT', params);
    case 'consistency.finding.ROW_INPUTS_COMPLETE_NO_RESULT_MORE':
      return t('consistency.finding.ROW_INPUTS_COMPLETE_NO_RESULT_MORE', params);
    case 'consistency.finding.CURRENT_RUN_NO_RESULTS_WITH_BINDINGS':
      return t('consistency.finding.CURRENT_RUN_NO_RESULTS_WITH_BINDINGS', params);
    case 'consistency.finding.CALC_ISSUE_WITHOUT_RUN':
      return t('consistency.finding.CALC_ISSUE_WITHOUT_RUN', params);
    case 'consistency.finding.OUTPUT_WITHOUT_BINDING':
      return t('consistency.finding.OUTPUT_WITHOUT_BINDING', params);
    case 'consistency.finding.BINDING_DEAD_COLUMN':
      return t('consistency.finding.BINDING_DEAD_COLUMN', params);
    case 'consistency.finding.RESULT_COLUMN_OTHER_UNIT':
      return t('consistency.finding.RESULT_COLUMN_OTHER_UNIT', params);
    case 'consistency.finding.BINDING_YEAR_COLUMN':
      return t('consistency.finding.BINDING_YEAR_COLUMN', params);
    case 'consistency.finding.CALC_DUPLICATE_CURRENT_RESULT':
      return t('consistency.finding.CALC_DUPLICATE_CURRENT_RESULT', params);
    case 'consistency.finding.CALC_CURRENT_RUN_NOT_SUCCEEDED':
      return t('consistency.finding.CALC_CURRENT_RUN_NOT_SUCCEEDED', params);
    case 'consistency.finding.CALC_UNMARKED_INPUT_CHANGE':
      return t('consistency.finding.CALC_UNMARKED_INPUT_CHANGE', params);
    case 'consistency.finding.CALC_PERIOD_MIXED_RUNS':
      return t('consistency.finding.CALC_PERIOD_MIXED_RUNS', params);
    case 'consistency.finding.CALC_ORPHAN_CURRENT_RESULT':
      return t('consistency.finding.CALC_ORPHAN_CURRENT_RESULT', params);
    case 'consistency.finding.CALC_DUPLICATE_SOURCE_ROW':
      return t('consistency.finding.CALC_DUPLICATE_SOURCE_ROW', params);
    case 'consistency.finding.CALC_SUBJECT_FAILED_AFTER_CURRENT':
      return t('consistency.finding.CALC_SUBJECT_FAILED_AFTER_CURRENT', params);
    case 'consistency.finding.APPROVED_MONTH_CHANGED':
      return t('consistency.finding.APPROVED_MONTH_CHANGED', params);
    case 'consistency.finding.FIELD_ROLE_MISSING':
      return t('consistency.finding.FIELD_ROLE_MISSING', params);
    case 'consistency.finding.MONTHS_IN_ROWS_NOT_RECORDED':
      return t('consistency.finding.MONTHS_IN_ROWS_NOT_RECORDED', params);
    case 'consistency.finding.MONTHS_IN_ROWS_TYPED':
      return t('consistency.finding.MONTHS_IN_ROWS_TYPED', params);
    case 'consistency.finding.MONTHS_IN_ROWS_PERIOD_FORMULA':
      return t('consistency.finding.MONTHS_IN_ROWS_PERIOD_FORMULA', params);
    case 'consistency.finding.MONTHS_IN_ROWS_METHODOLOGY':
      return t('consistency.finding.MONTHS_IN_ROWS_METHODOLOGY', params);
    case 'consistency.finding.MONTHS_IN_ROWS_MANUAL':
      return t('consistency.finding.MONTHS_IN_ROWS_MANUAL', params);
    case 'consistency.finding.MONTHS_IN_ROWS_ARCHIVED':
      return t('consistency.finding.MONTHS_IN_ROWS_ARCHIVED', params);
    case 'consistency.finding.MONTHS_IN_ROWS_DIFFERS':
      return t('consistency.finding.MONTHS_IN_ROWS_DIFFERS', params);
    case 'consistency.finding.MONTHS_IN_ROWS_NOT_COMPARED':
      return t('consistency.finding.MONTHS_IN_ROWS_NOT_COMPARED', params);
    case 'consistency.finding.MONTHS_IN_ROWS_NOT_PROVEN':
      return t('consistency.finding.MONTHS_IN_ROWS_NOT_PROVEN', params);
    case 'consistency.finding.MONTHS_IN_ROWS_NOT_SHOWN':
      return t('consistency.finding.MONTHS_IN_ROWS_NOT_SHOWN', params);
    default:
      return null;
  }
}

/**
 * Substitutions of the finding envelope (`documentId`, `period`, `methodologyId`…) — for links from the journal to the finding's place;
 * `null` — not an envelope (old text).
 */
export function consistencyFindingParams(raw: string): Readonly<Record<string, string>> | null {
  const envelope = decode(raw);
  return envelope === null ? null : { ...envelope.p };
}