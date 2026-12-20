/**
 * PI event sync frequency (Event Frames): Q-2, person's decision 06.11: "this must be a setting parameter in the UI".
 *
 * ⚠ The frequency is the same collection schedule of the entity (`ext.CollectionSchedule`, Quartz cron) as on the "Schedule" tab;
 * here only a set of bounds 5 min … 24 h instead of a free cron: a full reconciliation over a period is heavier than a pick of new ones, so more often than
 * 5 min is not needed, and less often than a day means data lags by a day. A cron outside the set is shown as "Other" and is not
 * overwritten until the person chooses a frequency.
 */
export interface EventFrequency {
  /** Option key (and `Select` value); the label is `frequencyLabel` in `SourceEventFrequency.tsx` (key literals). */
  readonly value: string;
  /** Quartz cron expression (6 fields). */
  readonly cron: string;
}

/** Default frequency of a new event template: hourly (mirror of `CreateSourceEventMapHandler.DefaultEventSyncCron`). */
export const DefaultEventFrequency = 'PT1H';

export const EventFrequencies: readonly EventFrequency[] = [
  { value: 'PT5M', cron: '0 0/5 * * * ?' },
  { value: 'PT15M', cron: '0 0/15 * * * ?' },
  { value: 'PT30M', cron: '0 0/30 * * * ?' },
  { value: 'PT1H', cron: '0 0 * * * ?' },
  { value: 'PT2H', cron: '0 0 0/2 * * ?' },
  { value: 'PT6H', cron: '0 0 0/6 * * ?' },
  { value: 'PT12H', cron: '0 0 0/12 * * ?' },
  { value: 'P1D', cron: '0 0 0 * * ?' },
];

/** Option value for a schedule cron; `null` means a cron outside the set (set on the "Schedule" tab). */
export function frequencyOfCron(cron: string): string | null {
  const normalized = cron.trim().replace(/\s+/g, ' ');
  return EventFrequencies.find((item) => item.cron === normalized)?.value ?? null;
}

/** Option cron; an unknown value is `undefined`. */
export function cronOfFrequency(value: string): string | undefined {
  return EventFrequencies.find((item) => item.value === value)?.cron;
}
