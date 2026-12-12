/** Лише потрібне з рядка календаря проєкту (`PeriodCalendarDto.periods`). */
interface PeriodLike {
  periodKey: number;
  state: string;
}

/** Відкриті періоди проєкту за зростанням ключа. */
export function openPeriodKeys(periods: readonly PeriodLike[] | undefined): number[] {
  return (periods ?? [])
    .filter((period) => period.state === 'Open')
    .map((period) => period.periodKey)
    .sort((a, b) => a - b);
}
