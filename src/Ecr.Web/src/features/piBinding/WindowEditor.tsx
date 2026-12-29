import { useState, type JSX } from 'react';
import { Alert, Group, NumberInput, Radio, Skeleton, Stack, Table, Text } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { AlignedFields } from '@/shared/ui/FieldRow';
import { problemText } from '@/shared/ui/problemText';
import { previewCellWindow, type CellWindow } from './bindingApi';
import { cellBindingKeys } from './bindingQueries';
import {
  MaxDaysBeforeEnd,
  presetOf,
  sameWindow,
  windowOfPreset,
  WindowPresets,
  type DaysBeforeEnd,
  type WindowPreset,
} from './windowPresets';

/** Pause after the last change before asking the server for bounds (one response — all 12 months). */
export const PreviewDebounceMs = 400;

export interface WindowEditorProps {
  readonly value: CellWindow;
  readonly onChange: (window: CellWindow) => void;
  /** Table — the server takes the time zone from its project; `null` — the site time zone. */
  readonly tableDefId: number | null;
  readonly disabled?: boolean | undefined;
  /** ✎ integ-pi-binding-next AC-2: only these months in the boundaries table (editing one cell); without it, all 12. */
  readonly months?: readonly number[] | undefined;
}

function presetLabel(preset: WindowPreset): string {
  switch (preset) {
    case 'calendar':
      return t('piBinding.window.calendar');
    case 'shift':
      return t('piBinding.window.shiftOption');
    case 'monthEnd':
      return t('piBinding.window.monthEndOption');
    case 'custom':
      return t('piBinding.window.custom');
  }
}

type Part = 'startMonthOffset' | 'startDay' | 'startHour' | 'endMonthOffset' | 'endDay' | 'endHour';

const Parts: readonly { readonly part: Part; readonly min: number; readonly max: number }[] = [
  { part: 'startMonthOffset', min: -12, max: 12 },
  { part: 'startDay', min: 1 - MaxDaysBeforeEnd, max: 31 },
  { part: 'startHour', min: 0, max: 23 },
  { part: 'endMonthOffset', min: -12, max: 12 },
  { part: 'endDay', min: 1 - MaxDaysBeforeEnd, max: 31 },
  { part: 'endHour', min: 0, max: 23 },
];

function partLabel(part: Part): string {
  switch (part) {
    case 'startMonthOffset':
      return t('piBinding.window.startMonthOffset');
    case 'startDay':
      return t('piBinding.window.startDay');
    case 'startHour':
      return t('piBinding.window.startHour');
    case 'endMonthOffset':
      return t('piBinding.window.endMonthOffset');
    case 'endDay':
      return t('piBinding.window.endDay');
    case 'endHour':
      return t('piBinding.window.endHour');
  }
}

/** N "days before month end" — an integer 1…MaxDaysBeforeEnd. */
export function validDaysBeforeEnd(raw: string | number): boolean {
  return typeof raw === 'number' && Number.isInteger(raw) && raw >= 1 && raw <= MaxDaysBeforeEnd;
}

function localText(value: string): string {
  return value.replace('T', ' ');
}

/**
 * ✎ D-603 step 8: cell window — presets (calendar month, shifted month, «N days to month end» with N
 * separately for start and end, custom) and bounds for the 12 months of the year from the server.
 *
 * ⚠ Preview is ONE request per change (after the `PreviewDebounceMs` pause), not a request per month: the server returns the whole year.
 */
export function WindowEditor({ value, onChange, tableDefId, disabled = false, months }: WindowEditorProps): JSX.Element {
  const initial = presetOf(value);
  const [preset, setPreset] = useState<WindowPreset>(initial.preset);
  const [shiftDay, setShiftDay] = useState<number>(initial.shiftDay);
  const [monthEnd, setMonthEnd] = useState<DaysBeforeEnd>(initial.monthEnd);
  // ✎ integ-pi-binding-next AC-4 (tester b89): input outside 1..28 does not vanish silently — it stays in the field with an explanation.
  const [monthEndRaw, setMonthEndRaw] = useState<Readonly<Record<'start' | 'end', string | number>>>(initial.monthEnd);
  const [year, setYear] = useState<number>(() => new Date().getFullYear());

  // ✎ integ-pi-binding-next AC-4 (LOW, tester b89): `leading` — the first change (a preset choice) goes to the preview at once; only
  // a series of changes (typing digits) waits for a pause. Otherwise for 400 ms the table showed the PREVIOUS preset's boundaries.
  const [debounced] = useDebouncedValue(value, PreviewDebounceMs, { leading: true });
  const [debouncedYear] = useDebouncedValue(year, PreviewDebounceMs, { leading: true });
  // Until the preview catches up with the form, do not show another window's boundaries.
  const settled = sameWindow(debounced, value) && debouncedYear === year;

  const preview = useQuery({
    queryKey: cellBindingKeys.preview(tableDefId, debouncedYear, debounced),
    queryFn: () => previewCellWindow({ tableDefId, year: debouncedYear, window: debounced }),
    retry: false,
    staleTime: 5 * 60_000,
  });

  const choose = (next: WindowPreset): void => {
    setPreset(next);
    onChange(windowOfPreset(next, value, shiftDay, monthEnd));
  };

  const setPart = (part: Part, raw: string | number): void => {
    if (typeof raw !== 'number' || !Number.isInteger(raw)) return;
    onChange({ ...value, kind: 'Custom', [part]: raw });
  };

  return (
    <Stack gap="xs" data-testid="window-editor">
      <Radio.Group
        label={t('piBinding.window.title')}
        value={preset}
        onChange={(next) => choose(next as WindowPreset)}
      >
        <Stack gap="xs" mt="xs">
          {WindowPresets.map((p) => (
            <Radio key={p} value={p} label={presetLabel(p)} disabled={disabled} data-testid={`window-preset-${p}`} />
          ))}
        </Stack>
      </Radio.Group>

      {preset === 'shift' && (
        <NumberInput
          label={t('piBinding.window.shiftDay')}
          description={t('piBinding.window.shiftDayHint')}
          min={1}
          max={28}
          allowDecimal={false}
          value={shiftDay}
          disabled={disabled}
          onChange={(raw) => {
            if (typeof raw !== 'number' || !Number.isInteger(raw) || raw < 1 || raw > 28) return;
            setShiftDay(raw);
            onChange(windowOfPreset('shift', value, raw));
          }}
          maw={220}
        />
      )}

      {preset === 'monthEnd' && (
        <Stack gap="xs">
          <AlignedFields columns={2} maw={530}>
            {(['start', 'end'] as const).map((side) => (
              <NumberInput
                key={side}
                label={t(side === 'start' ? 'piBinding.window.startDaysBeforeEnd' : 'piBinding.window.endDaysBeforeEnd')}
                min={1}
                max={MaxDaysBeforeEnd}
                allowDecimal={false}
                value={monthEndRaw[side]}
                disabled={disabled}
                clampBehavior="none"
                description={t('piBinding.window.daysBeforeEndHint', { max: MaxDaysBeforeEnd })}
                error={
                  validDaysBeforeEnd(monthEndRaw[side])
                    ? undefined
                    : t('piBinding.window.daysBeforeEndRange', { max: MaxDaysBeforeEnd })
                }
                data-testid={`window-month-end-${side}`}
                onChange={(raw) => {
                  setMonthEndRaw((prev) => ({ ...prev, [side]: raw }));
                  if (typeof raw !== 'number' || !validDaysBeforeEnd(raw)) return;
                  const next = { ...monthEnd, [side]: raw };
                  setMonthEnd(next);
                  onChange(windowOfPreset('monthEnd', value, shiftDay, next));
                }}
                maw={260}
              />
            ))}
          </AlignedFields>
          <Text size="xs" c="dimmed">
            {t('piBinding.window.monthEnd')}
          </Text>
        </Stack>
      )}

      {preset === 'custom' && (
        <AlignedFields columns={3}>
          {Parts.map(({ part, min, max }) => (
            <NumberInput
              key={part}
              label={partLabel(part)}
              min={min}
              max={max}
              allowDecimal={false}
              value={value[part]}
              disabled={disabled}
              onChange={(raw) => setPart(part, raw)}
            />
          ))}
        </AlignedFields>
      )}

      <Group justify="space-between" align="flex-end" mt="xs">
        <Text size="sm" fw={600}>
          {t('piBinding.window.previewTitle', {
            year: debouncedYear,
            zone: preview.data?.timeZoneId ?? '…',
          })}
        </Text>
        <NumberInput
          label={t('piBinding.window.year')}
          min={2000}
          max={2100}
          allowDecimal={false}
          value={year}
          onChange={(raw) => {
            if (typeof raw === 'number' && Number.isInteger(raw) && raw >= 2000 && raw <= 2100) setYear(raw);
          }}
          miw={110}
          size="xs"
        />
      </Group>

      {!settled ? (
        <Skeleton height={120} radius="sm" data-testid="window-preview-pending" />
      ) : preview.isError ? (
        <Alert color="statusError" role="alert" data-testid="window-preview-error">
          {problemText(preview.error).detail ?? problemText(preview.error).title}
        </Alert>
      ) : preview.data === undefined ? (
        <Skeleton height={120} radius="sm" />
      ) : (
        <Table withTableBorder striped data-testid="window-preview">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('piBinding.col.month')}</Table.Th>
              <Table.Th>{t('piBinding.window.from')}</Table.Th>
              <Table.Th>{t('piBinding.window.to')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {preview.data.months
              .filter((m) => months === undefined || months.includes(m.month))
              .map((m) => (
              <Table.Tr key={m.month}>
                <Table.Td>M{m.month}</Table.Td>
                <Table.Td ff="monospace">{localText(m.localFrom)}</Table.Td>
                <Table.Td ff="monospace">{localText(m.localTo)}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  );
}
