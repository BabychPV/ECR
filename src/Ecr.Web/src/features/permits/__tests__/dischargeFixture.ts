import type { PermitColumn, PermitRow } from '../lib/columns';

/**
 * Fixture: the "Discharge volumes" table of the "Water discharge permit" type from the mockup
 * (`docs/design/permits/screens-permits.js`, `TYPES[2]`) — 31 columns in five groups.
 * Labels are English, as in the mockup. For tests only.
 */
const Volume = '10³ m³';
const Months = [
  'January',
  'February',
  'March',
  'April',
  'May',
  'June',
  'July',
  'August',
  'September',
  'October',
  'November',
  'December',
] as const;

const location = 'Location of the point';
const clean = 'Contaminated and clean water';
const monthly = 'Estimated volume by month';

function text(code: string, label: string, group: string, unit?: string): PermitColumn {
  return { code, label, type: 'text', group, unit };
}

export const dischargeColumns: readonly PermitColumn[] = [
  { code: 'WaterBody', label: 'Water body', type: 'link', required: true, key: true, ref: 'WaterBodies' },
  text('Source_code', 'Source code', location),
  text('Sea_river_code', 'Sea/river code', location),
  text('Quality_code', 'Quality code', location),
  text('Distance_mouth_km', 'Distance from mouth', location, 'km'),
  text('Transmitting_org', 'Transmitting organisation', location),
  text('Water_mgmt_site', 'Water management site', location),
  ...[1, 2, 3, 4, 5].map((i) => text(`Tributary_${i}`, `Tributary ${i}`, 'Tributaries')),
  { code: 'Sub_Start', label: 'Row valid from', type: 'date', key: true, group: 'Dates' },
  { code: 'Sub_End', label: 'Row valid to', type: 'date', group: 'Dates' },
  ...(
    [
      ['Norm_clean', 'Normatively clean'],
      ['Norm_treated', 'Normatively treated'],
      ['Insuff_treated', 'Insufficiently treated'],
      ['No_treatment', 'Without treatment'],
    ] as const
  ).map(
    ([code, label]): PermitColumn => ({ code, label, type: 'number', unit: Volume, group: clean }),
  ),
  ...Months.map(
    (month): PermitColumn => ({
      code: month.slice(0, 3),
      label: month,
      type: 'number',
      unit: Volume,
      group: monthly,
    }),
  ),
  { code: 'Annual', label: 'Annual stated', type: 'number', unit: Volume, required: true },
];

function monthValues(values: readonly number[]): Record<string, number> {
  const out: Record<string, number> = {};
  Months.forEach((month, i) => {
    out[month.slice(0, 3)] = values[i] ?? 0;
  });
  return out;
}

const monthSample = [12.5, 12.5, 12.5, 12.5, 12.5, 12.5, 12.5, 12.5, 12.5, 12.5, 12.5, 12.625];

export const dischargeRows: readonly PermitRow[] = [
  {
    id: 'd1',
    WaterBody: 'Sample sea',
    Source_code: 'src-1',
    Sea_river_code: '–',
    Quality_code: 'МР',
    Sub_Start: '2026-01-01',
    Sub_End: '2026-06-30',
    Norm_clean: 150.125,
    Norm_treated: 151.125,
    Insuff_treated: 0,
    No_treatment: 0,
    ...monthValues(monthSample),
    Annual: 150.125,
  },
  {
    id: 'd2',
    WaterBody: 'Sample sea',
    Source_code: 'src-1',
    Quality_code: 'МР',
    Sub_Start: '2026-07-01',
    Sub_End: '2026-12-31',
    Norm_clean: 75.063,
    Norm_treated: 0,
    ...monthValues(monthSample.map((v) => Number((v * 0.5).toFixed(3)))),
    // The required "Annual" is intentionally empty: the cell must be marked "Required".
    Annual: null,
  },
];
