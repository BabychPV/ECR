import { formatDate } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import type { ApprovedCause } from './calcStatusModel';

export interface ApprovedMonthNote {
  readonly months: readonly number[];
  readonly text: string;
  /** What has changed in detail and what to do about it. */
  readonly hint: string;
}

/**
 * F12: approved months by what has changed since, for the header and the Issues panel; months with the same cause are one note. Without a cause
 * (the reader may not see methodologies) — the general words.
 */
export function approvedMonthNotes(
  approved: readonly { readonly periodKey: number; readonly cause?: ApprovedCause | null }[],
  nameOf: (periodKey: number) => string,
): readonly ApprovedMonthNote[] {
  const byCause = new Map<string, { readonly cause: ApprovedCause | null; readonly months: number[] }>();
  for (const { periodKey, cause = null } of approved) {
    const key = JSON.stringify(cause && [cause.dataChanged, cause.versionCount, cause.versions.map((v) => [v.methodologyId, v.approvedVersion, v.version])]);
    const known = byCause.get(key) ?? { cause, months: [] };
    known.months.push(periodKey);
    byCause.set(key, known);
  }
  return [...byCause.values()].map(({ cause, months: keys }) => {
    const months = keys.map((key) => nameOf(key)).join(', ');
    if (cause === null) return { months: keys, text: t('calcStatus.approvedMonths', { months }), hint: t('calcStatus.approvedMonthsHint') };
    const more = cause.versionCount - cause.versions.length;
    const lines = [
      ...cause.versions.map((v) => {
        const [name, to, date] = [localized(v.nameL10n) || v.code, v.version, formatDate(v.publishedAt)];
        return v.approvedVersion === null
          ? t('calcStatus.approvedVersionFirst', { name, to, date })
          : t('calcStatus.approvedVersion', { name, from: v.approvedVersion, to, date });
      }),
      ...(more > 0 ? [t('calcStatus.approvedVersionsMore', { count: more })] : []),
      t('calcStatus.approvedMonthsNext'),
    ];
    const text =
      cause.versionCount === 0
        ? t('calcStatus.approvedMonthsData', { months })
        : cause.dataChanged
          ? t('calcStatus.approvedMonthsBoth', { months })
          : t('calcStatus.approvedMonthsVersions', { months });
    return { months: keys, text, hint: lines.join('\n') };
  });
}
