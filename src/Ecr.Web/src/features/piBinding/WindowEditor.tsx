import { useState, type JSX } from 'react';
import { Alert, Group, NumberInput, Radio, SimpleGrid, Skeleton, Stack, Table, Text } from '@mantine/core';
import { useDebouncedValue } from '@mantine/hooks';
import { useQuery } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { problemText } from '@/shared/ui/problemText';
import { previewCellWindow, type CellWindow } from './bindingApi';
import { cellBindingKeys } from './bindingQueries';
import { presetOf, windowOfPreset, WindowPresets, type WindowPreset } from './windowPresets';

/** Пауза після останньої зміни, перш ніж питати сервер про межі (одна відповідь — усі 12 місяців). */
export const PreviewDebounceMs = 400;

export interface WindowEditorProps {
  readonly value: CellWindow;
  readonly onChange: (window: CellWindow) => void;
  /** Таблиця — за її проєктом сервер бере пояс; `null` — пояс майданчика. */
  readonly tableDefId: number | null;
  readonly disabled?: boolean | undefined;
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
  { part: 'startDay', min: 0, max: 31 },
  { part: 'startHour', min: 0, max: 23 },
  { part: 'endMonthOffset', min: -12, max: 12 },
  { part: 'endDay', min: 0, max: 31 },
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

function localText(value: string): string {
  return value.replace('T', ' ');
}

/**
 * ✎ D-603 крок 8: вікно комірки — пресети (календарний місяць, зсунутий місяць, закриття за день до кінця місяця,
 * власне) і межі на 12 місяців року від сервера.
 *
 * ⚠ Прев'ю — ОДИН запит на зміну (після паузи `PreviewDebounceMs`), а не по запиту на місяць: сервер віддає рік цілком.
 */
export function WindowEditor({ value, onChange, tableDefId, disabled = false }: WindowEditorProps): JSX.Element {
  const initial = presetOf(value);
  const [preset, setPreset] = useState<WindowPreset>(initial.preset);
  const [shiftDay, setShiftDay] = useState<number>(initial.shiftDay);
  const [year, setYear] = useState<number>(() => new Date().getFullYear());

  const [debounced] = useDebouncedValue(value, PreviewDebounceMs);
  const [debouncedYear] = useDebouncedValue(year, PreviewDebounceMs);

  const preview = useQuery({
    queryKey: cellBindingKeys.preview(tableDefId, debouncedYear, debounced),
    queryFn: () => previewCellWindow({ tableDefId, year: debouncedYear, window: debounced }),
    retry: false,
    staleTime: 5 * 60_000,
  });

  const choose = (next: WindowPreset): void => {
    setPreset(next);
    onChange(windowOfPreset(next, value, shiftDay));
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
        <Text size="xs" c="dimmed">
          {t('piBinding.window.monthEnd')}
        </Text>
      )}

      {preset === 'custom' && (
        <SimpleGrid cols={3} spacing="xs">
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
        </SimpleGrid>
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

      {preview.isError ? (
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
            {preview.data.months.map((m) => (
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
