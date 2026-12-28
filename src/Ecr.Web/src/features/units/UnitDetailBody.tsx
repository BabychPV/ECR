import type { JSX } from 'react';
import { Anchor, Badge, Group, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import type { UnitRef } from '@/api/types';
import { UsageKindLabel } from '@/features/usage/UsageKindLabel';
import { decimalEquals, formatDecimal } from '@/shared/format';
import { dimensionLabel } from './dimensionLabel';
import { unitLimitsText } from './unitLimits';
import { t } from '@/shared/i18n';
import { unitName, unitSymbol } from './unitFormat';
import { KeyValue, type KeyValueItem } from '@/shared/ui/KeyValue';
import { problemText } from '@/shared/ui/problemText';
import { getUnit, unitUsage } from './api';

/**
 * Contents of the unit drawer (UI-21; mockup `screens-data.js` `/admin/units`,
 * `drawer`: Dimension · Base unit · Conversion · Offset · Where used).
 *
 * ⚠ LAZY chunk: the drawer is closed by default (`L2`), and its content must not
 * weigh on the list route.
 *
 * ⛔ Symbol, name and "Where used" — only with the right `Uom.EditCatalog`:
 * `GET /units/{id}` and `GET /units/{id}/usage` require exactly it
 * (`UnitUsageHandler`, `GetUnitHandler`). Without the right these parts are NOT drawn
 * (`D15-06`), rather than showing a refusal: a person without the right broke nothing.
 * The `GET /units` list does not return symbol and name — a TODO contract in the
 * readiness letter (UnitRef.symbol/name, usage counter).
 */
export default function UnitDetailBody({
  unit,
  baseCode,
  baseSymbol,
  canEdit,
}: {
  readonly unit: UnitRef;
  readonly baseCode: string | null;
  readonly baseSymbol: string | null;
  readonly canEdit: boolean;
}): JSX.Element {
  const detail = useQuery({
    queryKey: queryKeys.units.detail(unit.id),
    queryFn: () => getUnit(unit.id),
    enabled: canEdit,
  });

  const usage = useQuery({
    queryKey: queryKeys.units.usage(unit.id),
    queryFn: () => unitUsage(unit.id),
    enabled: canEdit,
    staleTime: 0,
  });

  const isBase = baseCode === unit.code;
  const factor = formatDecimal(unit.factorToBase) ?? unit.factorToBase;
  const offset = formatDecimal(unit.offsetToBase) ?? unit.offsetToBase;
  const hasOffset = !decimalEquals(unit.offsetToBase, '0');

  const symbol = unitSymbol(detail.data === undefined ? unit : { ...unit, symbolL10n: detail.data.symbolL10n });
  const items: KeyValueItem[] = [];

  if (detail.data !== undefined) {
    items.push(
      { label: t('units.symbol'), value: symbol },
      { label: t('units.name'), value: unitName({ ...unit, ...detail.data }) },
    );
  }

  // The code is what formulas and files are written with; the pages name the unit by its symbol.
  if (symbol !== unit.code) items.push({ label: t('units.codeInFormulas'), value: unit.code, mono: true });

  items.push(
    { label: t('units.dimension'), value: dimensionLabel(unit.dimensionCode) },
    { label: t('units.baseUnit'), value: isBase ? `${symbol} (${t('units.base')})` : (baseSymbol ?? '') },
  );

  // ⚠ "1 t = 1 000 kg" — a formula from server strings, without arithmetic on the client:
  // the multiplier is the answer, and the offset is appended separately (temperature only).
  if (!isBase && baseCode !== null) {
    items.push({
      label: t('units.conversion'),
      value: `1 ${symbol} = ${factor} ${baseSymbol ?? baseCode}${hasOffset ? ` + ${offset}` : ''}`,
      mono: true,
    });
  }

  if (hasOffset) {
    items.push({ label: t('units.offset'), value: offset, mono: true, hint: t('units.offsetHint') });
  }

  items.push({
    label: t('units.limits'),
    value: unitLimitsText(unit.minValue ?? null, unit.maxValue ?? null) ?? t('units.limitsNone'),
    hint: t('units.limitsHint'),
  });

  return (
    <Stack gap="md">
      <KeyValue items={items} />

      {canEdit && (
        <Stack gap="xs" data-testid="unit-where-used">
          <Title order={3} size="h5">
            {t('units.whereUsed')}
          </Title>

          {usage.isPending && (
            <Text size="sm" c="dimmed">
              {t('units.deleteChecking')}
            </Text>
          )}

          {usage.error !== null && (
            <Text size="sm" c="statusError">
              {problemText(usage.error).detail ?? problemText(usage.error).title}
            </Text>
          )}

          {usage.data !== undefined &&
            (usage.data.total === 0 ? (
              <Text size="sm" c="dimmed">
                {t('units.deleteUnused')}
              </Text>
            ) : (
              usage.data.items.map((item) => (
                <Group gap="xs" wrap="nowrap" key={`${item.kind}:${item.id}`}>
                  <Badge size="xs" variant="light">
                    <UsageKindLabel kind={item.kind} />
                  </Badge>
                  {item.route !== null ? (
                    <Anchor component={Link} to={item.route} size="sm">
                      {item.label}
                    </Anchor>
                  ) : (
                    <Text size="sm">{item.label}</Text>
                  )}
                </Group>
              ))
            ))}
        </Stack>
      )}
    </Stack>
  );
}
