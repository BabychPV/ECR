import type { JSX } from 'react';
import { Badge, Group, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { formatDecimal as formatLocalized } from '@/shared/format/number';
import { formatDecimal, sumDecimals, withinTolerance, type ChildSumRule } from './composition';
import type { PendingRow } from './pendingRows';

/** The state of the live Σ indicator for one rule. */
export interface SumState {
  /** Σ in invariant notation. */
  readonly sum: string;
  /** Rows that take part (not deleted). */
  readonly rows: number;
  /** Values that could not be read as a number — they are not in Σ. */
  readonly skipped: number;
  /** `true` — within tolerance; `false` — not; `null` — there is no composition yet (the rule does not apply) or the target is unreadable. */
  readonly ok: boolean | null;
}

/**
 * Σ of the child rows field — from the current panel values, together with unsaved ones.
 *
 * ⚠ For display only (§8.4): the authoritative result is the server rule. An empty composition —
 * `ok: null`, not a violation: the generated expression has the tail `OR REGCOUNT(…) = 0` (RT-17a).
 */
export function sumState(rule: ChildSumRule, rows: readonly PendingRow[]): SumState {
  const live = rows.filter((row) => !row.deleted);
  const { sum, skipped } = sumDecimals(live.map((row) => row.values[rule.field]));

  return {
    sum: formatDecimal(sum),
    rows: live.length,
    skipped,
    ok: live.length === 0 ? null : withinTolerance(sum, rule.target, rule.tolerance),
  };
}

/**
 * A number for DISPLAY in the interface language (AN-40b): `sumState` computes and returns the invariant notation (`99.8`), while
 * the sentence "Σ … = …" in ru/kz must have a comma, like the grid and the other screens (`shared/format/number`). Not a number —
 * as is: the target from the rule could have been written arbitrarily.
 */
function shown(invariant: string): string {
  return formatLocalized(invariant) ?? invariant;
}

/** The row "Σ field = … · target … ± …" under the parts panel. */
export function SumIndicator({
  rule,
  rows,
}: {
  readonly rule: ChildSumRule;
  readonly rows: readonly PendingRow[];
}): JSX.Element {
  const state = sumState(rule, rows);

  return (
    <Group gap="xs" data-rc816-sum={rule.code} role="status">
      <Text size="sm" fw={600}>
        {t('registries.rc816.sum', { field: rule.field, sum: shown(state.sum) })}
      </Text>
      <Text size="sm" c="dimmed">
        {t('registries.rc816.sumTarget', { target: shown(rule.target), tolerance: shown(rule.tolerance) })}
      </Text>
      {state.ok === true && (
        <Badge color="statusSuccess" variant="light">
          {t('registries.rc816.sumOk')}
        </Badge>
      )}
      {state.ok === false && (
        <Badge color={rule.severity === 'Error' ? 'statusError' : 'statusWarning'} variant="light">
          {t('registries.rc816.sumOff')}
        </Badge>
      )}
      {state.ok === null && state.rows === 0 && (
        <Text size="xs" c="dimmed">
          {t('registries.rc816.sumEmpty')}
        </Text>
      )}
      {state.skipped > 0 && (
        <Text size="xs" c="dimmed">
          {t('registries.rc816.sumSkipped', { count: state.skipped })}
        </Text>
      )}
    </Group>
  );
}
