import { displayPaddingOf, formatDate, formatDecimal } from '@/shared/format';
import { localized, type LocalizedText } from '@/shared/i18n/localized';
import { t } from '@/shared/i18n';
import { isOpaqueRowKey } from '@/features/grid/rowKeyText';

/** Column types whose value is a number (`U-05`: one rule for presenting a number). */
export const NumericTypes: readonly string[] = ['Decimal', 'Int', 'Formula', 'Calculated'];

/**
 * Journal values — by the display rule, not in the storage format (`X-35`).
 *
 * ⛔ The journal showed «Was 53.1771000000000000»: `aud.CellChange` stores
 * the number with the full storage column scale (`decimal(34,16)`, `D-148`).
 * The person typed `53.1771` and looks for exactly that in the journal. Trailing zeros are
 * removed by the same `formatDecimal` as the grid (`U-05`/`U-24`), digit grouping — in the
 * interface language.
 *
 * ⚠ An unparsed value is shown AS IS: the journal is evidence, and hiding an odd
 * value behind «—» would hide the discrepancy itself.
 *
 * ⛔ `scale` — the column scale (`columnScale` of the response): AT LEAST that many digits
 * after the point — the same rule and the same call `formatDecimal(…, scale)` as the grid's
 * `cellDisplay` (`U-05`). Without it the cell showed `12.50`, and the journal `12.5`.
 * A longer fraction is not truncated (a lower bound, as in the grid).
 */
export function auditValueText(
  value: string | null | undefined,
  dataType: string | null | undefined,
  scale?: number | null,
  /**
   * ✎ DOCUX (UI review 27.11): a reference column — the record name from the server (`oldValueLabelL10n`/`newValueLabelL10n`), as in
   * the cell itself; the record id stays in the caller's tooltip. No name (record deleted) — as before, the raw id.
   */
  label?: LocalizedText | null,
): string {
  if (value === null || value === undefined) return '—';
  const named = label === undefined || label === null ? '' : localized(label);
  if (named.length > 0) return named;
  if (dataType === null || dataType === undefined) return value;

  if (NumericTypes.includes(dataType)) {
    return formatDecimal(value, undefined, undefined, displayPaddingOf(scale)) ?? value;
  }

  if (dataType === 'Date') {
    const day = /^\d{4}-\d{2}-\d{2}/.exec(value)?.[0];
    const shown = day === undefined ? '' : formatDate(day);

    return shown.length > 0 ? shown : value;
  }

  return value;
}

/**
 * ✎ audit-filters-followup AC-12: the cell row for a person. The label source is `cfg.RowDef.LabelL10n` of a fixed template
 * row (`rowLabelL10n` of the journal row); a dynamic row (added by a person) has no label anywhere, and its key is
 * a GUID. Then «Row» + the start of the key (full one in the tooltip), not 32 characters. Short codes («LTD-A02») — as they were.
 * ✎ AC-13: for such a row — its on-screen number «Row N» (`rowOrdinal`, `doc.TableRow.Ordinal`); no number (the row
 * was deleted, the period is in the archive) — as before, «Row» + the start of the key.
 */
export function rowText(change: {
  readonly rowKey: string;
  readonly rowLabelL10n?: LocalizedText | null;
  readonly rowOrdinal?: number | null;
  readonly rowAddedByUser?: boolean | null;
}): string {
  const label = localized(change.rowLabelL10n);
  if (label.length > 0) return label;
  const ordinal = change.rowOrdinal;
  // ✎ DOCUX (UI review 27.11): a row without a label — «Row N», AS IN THE FORMULA ROW and the inspector, for any key: a generated
  // key of a dynamic row («p1-T3_00-0020») is not a human-facing code either. The key stays in the row tooltip.
  // ⛔ b19: the number is the on-screen position from 1 (server, slice order); 0 or less is not a number (the former `TableRow.Ordinal`
  // of an added row), «Row 0» is never shown.
  if (typeof ordinal === 'number' && ordinal > 0) return `${t('grid.rowLabelHeader')} ${String(ordinal)}`;
  // ✎ Debts 27.11 (item 5): no number (row deleted, period in archive), and the server says the row was added by a person (key outside the
  // template rows) — «Row (added by a user)», not a technical key (GUID or «p1-T3_00-0020»). A template row — its code.
  if (change.rowAddedByUser === true) return `${t('grid.rowLabelHeader')} ${t('row.addedByUser')}`;
  if (isOpaqueRowKey(change.rowKey)) return `${t('grid.rowLabelHeader')} ${change.rowKey.slice(0, 8)}…`;

  return change.rowKey;
}
