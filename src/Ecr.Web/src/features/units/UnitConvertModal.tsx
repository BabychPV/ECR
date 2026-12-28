import { useState, type JSX } from 'react';
import { Button, Group, Modal, Select, Stack, Text, TextInput } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { ConvertUnitRequest, ConvertUnitResponse, UnitRef } from '@/api/types';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { findUnit, unitNames, type UnitChoice } from './unitChoice';
import { formatDecimal, normalizeDecimal } from '@/shared/format';
import { t } from '@/shared/i18n';
import { showApiError } from '@/shared/ui/notify';

/**
 * "Check a conversion" (`FR-16.2`, mockup `screens-data.js` `/admin/units`,
 * dialog `convert`): the second action of the units screen, not a row of fields in the header.
 *
 * ⚠ LAZY chunk: the dialog is rarely needed, while the header of the list page has one
 * primary action (`KIT.md` §1, item 2) — before UI-21 there stood four fields and two
 * buttons in one row with the title.
 *
 * ⛔ The value field is a `TextInput`, not a `NumberInput`, and a decimal never
 * passes through `Number` (see the history in `UnitsPage.tsx`, `e470777a`).
 *
 * ⛔ The target unit is only of the same dimension: the server rejects the rest with
 * `ECR-UOM-0422`, and offering such a choice would lead into a refusal.
 */
export default function UnitConvertModal({
  units,
  initialFrom,
  onClose,
}: {
  readonly units: readonly UnitRef[];
  readonly initialFrom: string | null;
  readonly onClose: () => void;
}): JSX.Element {
  const [value, setValue] = useState('1');
  const [fromUnit, setFromUnit] = useState<string | null>(initialFrom);
  const [toUnit, setToUnit] = useState<string | null>(null);
  // N4-05: the result carries the key of the requested data; it is shown only when it matches the fields right now.
  const [answer, setAnswer] = useState<{ readonly key: string; readonly response: ConvertUnitResponse } | null>(null);
  const inputKey = `${value.trim()}|${fromUnit ?? ''}|${toUnit ?? ''}`;
  const result = answer !== null && answer.key === inputKey ? answer.response : null;

  const nameOf = unitNames(units);
  const symbolOf = (code: string): string => {
    const unit = units.find((known) => known.code === code);
    return unit === undefined ? code : nameOf(unit);
  };
  const source = units.find((unit) => unit.code === fromUnit);
  const targets = source === undefined ? [] : units.filter((u) => u.dimensionId === source.dimensionId);

  const convert = useMutation({
    mutationFn: (key: string) =>
      apiFetch<ConvertUnitResponse>('/api/v1/units/convert', {
        method: 'POST',
        body: JSON.stringify({
          value: value.trim(),
          fromUnit: fromUnit ?? '',
          toUnit: toUnit ?? '',
        } satisfies ConvertUnitRequest),
      }).then((response) => ({ key, response })),
    // ⚠ A response to STALE fields (the person managed to change the value/unit while the request was in flight) is not shown:
    // `result` compares the response key with the key of the fields right now.
    onSuccess: setAnswer,
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const convertLoading = usePendingLoading(convert.isPending);

  const choice = (unit: UnitRef): UnitChoice => ({ value: unit.code, code: unit.code, label: nameOf(unit) });

  return (
    <Modal opened onClose={onClose} title={t('units.checkConversion')}>
      <Stack gap="sm">
        <TextInput
          inputMode="decimal"
          label={t('units.value')}
          value={value}
          onChange={(event) => {
            setValue(event.currentTarget.value);
            setAnswer(null);
          }}
          data-autofocus
        />

        <Select
          label={t('units.from')}
          data={units.map(choice)}
          filter={findUnit}
          value={fromUnit}
          onChange={(next) => {
            setFromUnit(next);

            // The target unit belonged to another dimension — the choice no longer
            // makes sense, and leaving it would mean sending a known-rejected
            // request.
            setToUnit(null);
            setAnswer(null);
          }}
          searchable
        />

        <Select
          label={t('units.to')}
          description={source === undefined ? t('units.pickFrom') : undefined}
          data={targets.map(choice)}
          filter={findUnit}
          value={toUnit}
          onChange={(next) => {
            setToUnit(next);
            setAnswer(null);
          }}
          searchable
        />

        {result !== null && (
          // ⛔ `X-36`: the result goes through the canonical `formatDecimal`, not as a raw
          // `decimal(28,16)` string. `?? result.value` — degradation toward display.
          <Text size="sm" fw={600} role="status" data-testid="unit-convert-result">
            {formatDecimal(result.value) ?? result.value} {symbolOf(result.unit)}
          </Text>
        )}

        <Group justify="space-between" mt="sm">
          <Button
            variant="subtle"
            disabled={fromUnit === null || toUnit === null}
            onClick={() => {
              setFromUnit(toUnit);
              setToUnit(fromUnit);
              setAnswer(null);
            }}
          >
            {t('units.swap')}
          </Button>

          <Group gap="xs">
            <Button variant="default" onClick={onClose}>
              {t('common.close')}
            </Button>
            <Button
              // ⚠ The field is text, so "not a number" is a possible state: a button that
              // leads to a known server refusal is worse than a disabled one.
              disabled={fromUnit === null || toUnit === null || normalizeDecimal(value) === null}
              loading={convertLoading}
              onClick={() => {
                if (convert.isPending) return;
                convert.mutate(inputKey);
              }}
            >
              {t('units.convert')}
            </Button>
          </Group>
        </Group>
      </Stack>
    </Modal>
  );
}
