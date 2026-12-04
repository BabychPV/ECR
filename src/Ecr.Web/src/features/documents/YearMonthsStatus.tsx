import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { formatMonthName } from '@/shared/format/period';
import { t } from '@/shared/i18n';

/** Стан одного місяця річного аркуша (`submission-target.monthColumns`, злитий по місяцях). */
export interface MonthStatus {
  readonly periodKey: number;
  readonly status: string;
}

/** Група місяців одного стану: стан і назви («January–June, September»). */
export interface MonthsOfState {
  readonly state: string;
  readonly months: readonly number[];
  readonly text: string;
}

/** Порядок груп у рядку: подано, затверджено, відхилено, чернетка; невідомі стани — після них, за назвою. */
const StateOrder = ['Submitted', 'Approved', 'Rejected', 'Draft'];

/** Слово стану (`status.sheet.*`, літеральні ключі для сторожа каталогу); невідомий стан — як є. */
export function stateWord(state: string): string {
  switch (state) {
    case 'Draft':
      return t('status.sheet.Draft');
    case 'Submitted':
      return t('status.sheet.Submitted');
    case 'Approved':
      return t('status.sheet.Approved');
    case 'Rejected':
      return t('status.sheet.Rejected');
    default:
      return state;
  }
}

/** «January–June, September»: сусідні місяці зливаються в діапазон від двох; номер місяця — `periodKey % 100`. */
export function monthsText(months: readonly number[]): string {
  const parts: string[] = [];
  for (let from = 0; from < months.length; ) {
    let to = from;
    while (to + 1 < months.length && months[to + 1] === months[to]! + 1) to += 1;
    const first = formatMonthName(months[from]! % 100);
    parts.push(to === from ? first : `${first}–${formatMonthName(months[to]! % 100)}`);
    from = to + 1;
  }

  return parts.join(', ');
}

/**
 * ✎ submitted-months AC-2: місяці річного аркуша за станами — «Submitted: January–June · Rejected: September ·
 * Draft: October–December». Чисте зведення (тест), порожній вхід — порожній перелік.
 */
export function monthsByState(months: readonly MonthStatus[]): readonly MonthsOfState[] {
  const byState = new Map<string, number[]>();
  for (const month of [...months].sort((a, b) => a.periodKey - b.periodKey)) {
    const list = byState.get(month.status);
    if (list === undefined) byState.set(month.status, [month.periodKey]);
    else list.push(month.periodKey);
  }

  const rank = (state: string): number => {
    const index = StateOrder.indexOf(state);
    return index < 0 ? StateOrder.length : index;
  };

  return [...byState.entries()]
    .sort(([a], [b]) => rank(a) - rank(b) || a.localeCompare(b))
    .map(([state, keys]) => ({ state, months: keys, text: `${stateWord(state)}: ${monthsText(keys)}` }));
}

/** Рядок стану річного аркуша: місяці за станами. Місяців ще немає (вантажиться, збій) — нічого, а не вигаданий стан. */
export function YearMonthsStatus({ months }: { readonly months: readonly MonthStatus[] }): JSX.Element | null {
  const groups = monthsByState(months);
  if (groups.length === 0) return null;

  return (
    <Text size="xs" data-testid="year-months-status" data-year-months-states={groups.map((group) => group.state).join(',')}>
      {groups.map((group) => group.text).join(' · ')}
    </Text>
  );
}
