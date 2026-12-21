/** Only what is needed from a project calendar row (`PeriodCalendarDto.periods`). */
interface PeriodLike {
  periodKey: number;
  state: string;
}

/** Open project periods in ascending key order. */
export function openPeriodKeys(periods: readonly PeriodLike[] | undefined): number[] {
  return (periods ?? [])
    .filter((period) => period.state === 'Open')
    .map((period) => period.periodKey)
    .sort((a, b) => a - b);
}
