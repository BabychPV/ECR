import type { JSX } from 'react';
import { Anchor, Badge, Group, List, Skeleton, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { registryUsage, type UsageResponse } from '@/features/registries/api';
import { UsageKindLabel } from '@/features/usage/UsageKindLabel';
import { t } from '@/shared/i18n';
import { keptRead } from '@/shared/ui/keptRead';

/**
 * The "where used" cache key of a registry.
 *
 * ⚠ Here, not in `api/queryKeys.ts`: that file is shared (foundation), and this
 * tab is the only consumer. The shape is the same as in the factory (`['registries', …]`),
 * so `queryKeys.registries.all()` invalidates this entry too.
 */
function registryUsageKey(code: string): readonly ['registries', 'usage', string] {
  return ['registries', 'usage', code] as const;
}

/**
 * The "Where used" tab of the registry constructor (`BE-24`, directive №15).
 *
 * ⛔ The branch order is the same as in `AsyncBoundary`: `error` → `isPending` →
 * data. A refusal is NOT "used nowhere" (`L10`): on that statement the person
 * decides the description can be changed freely, and saying it on a request refusal is
 * the most expensive of possible errors.
 *
 * ⚠ `AsyncBoundary` is not used: it draws its own `<Title order={4}>`, and
 * the tab stands under the page heading — the heading order
 * (`heading-order`, the `a11y` gates) would break. The same choice as in the
 * history tab.
 */
export function RegistryUsagePanel({ code }: { code: string }): JSX.Element {
  const usage = useQuery({
    queryKey: registryUsageKey(code),
    queryFn: () => registryUsage(code),
  });

  const { lost, notice } = keptRead(usage);
  if (lost !== null) return lost;

  if (usage.data === undefined) {
    return <Skeleton height={120} radius="sm" data-registry-usage="pending" />;
  }

  return (
    <>
      {notice}
      <RegistryUsageList usage={usage.data} />
    </>
  );
}

/**
 * The list of dependants with an honest count.
 *
 * ⚠ `items` — at most the first twenty, `total` — all (`UsageResponse.PageSize`
 * on the server). "Showing N of M" is drawn only when `total > items.length`, and
 * only with these two numbers (`D15-06`): otherwise the list would read as "that's all".
 *
 * ⚠ `route === null` — the object has no screen of its own, and the address is not
 * invented: the item stays text.
 */
export function RegistryUsageList({
  usage,
  dataText,
}: {
  usage: UsageResponse;
  /** The sentence for the `data` kind; without it — about the registry (FR-8.14: the column passes its own). */
  dataText?: string;
}): JSX.Element {
  if (usage.total === 0 && usage.items.length === 0) {
    return (
      <Text size="sm" data-registry-usage="none">
        {t('registries.usageNone')}
      </Text>
    );
  }

  return (
    <Stack gap="xs" data-registry-usage="list">
      <Text size="sm" fw={600}>
        {t('registries.usageTotal', { total: usage.total })}
      </Text>

      {usage.total > usage.items.length && (
        <Text size="sm" c="dimmed" data-registry-usage="truncated">
          {t('registries.usageShown', { shown: usage.items.length, total: usage.total })}
        </Text>
      )}

      <List listStyleType="none" spacing="xs">
        {usage.items.map((item) => (
          <List.Item key={`${item.kind}:${item.id}`}>
            {/* Wraps: in a narrow panel a long name goes under the kind; squeezed into one line the kind was cut to a few letters. */}
            <Group gap="xs" wrap="wrap">
              <Badge size="xs" variant="light">
                <UsageKindLabel kind={item.kind} />
              </Badge>

              {/* ⛔ X-11: the "data" kind is not an object with a name and an identifier, but the fact
                  "the values of this registry already lie in documents". The server
                  returned the storage table name (`doc.CellValue`) here both as the
                  label and as the identifier — a person read "STORED DATA ·
                  doc.CellValue". Now — a sentence, without a technical id. */}
              {item.kind === 'data' ? (
                <Text size="sm" data-registry-usage="data">
                  {dataText ?? t('registries.usageDataInDocuments')}
                </Text>
              ) : item.route === null ? (
                <Text size="sm" style={{ overflowWrap: 'anywhere' }}>
                  {item.name ?? item.label}
                </Text>
              ) : (
                <Anchor component={Link} to={item.route} size="sm" style={{ overflowWrap: 'anywhere' }}>
                  {item.name ?? item.label}
                </Anchor>
              )}

              {/* ФВ-8.14: the name is the main label, the code is secondary, so that the object
                  stays recognisable by its code (it is what formulas and mapping refer to). */}
              {item.kind !== 'data' && item.name != null && item.name !== item.label && (
                <Text size="xs" c="dimmed" data-registry-usage="code">
                  {item.label}
                </Text>
              )}

              {/* ⚠ The identifier is the server string as is: without digit group separators. */}
              {item.kind !== 'data' && (
                <Text size="xs" c="dimmed">
                  {item.id}
                </Text>
              )}
            </Group>
          </List.Item>
        ))}
      </List>
    </Stack>
  );
}
