import type { JSX } from 'react';
import { Skeleton, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { RegistryUsageList } from '@/features/registries/RegistryUsage';
import { t } from '@/shared/i18n';
import { keptRead } from '@/shared/ui/keptRead';
import { columnUsage } from './columnApi';

/**
 * Ключ запиту «де використовується» для колонки шаблону (ФВ-8.14).
 *
 * ⚠ Local, not in the shared factory `queryKeys.ts` — the same choice as
 * for `registryUsageKey`: the only consumer is here, in this panel.
 */
export function columnUsageKey(columnDefId: number): readonly ['templates', 'columnUsage', number] {
  return ['templates', 'columnUsage', columnDefId] as const;
}

/**
 * "Where used" of a template column — lists formulas and bindings
 * методологій, що на неї посилаються (ФВ-8.14).
 *
 * ⚠ Reuses `RegistryUsageList` (`features/registries/RegistryUsage.tsx`)
 * — the same response shape (`UsageResponse`), the same list render, the same
 * fallback "not used anywhere" at `total: 0`. A new list
 * component is deliberately not written here.
 */
export function TemplateColumnUsage({
  columnDefId,
  isDraft = false,
}: {
  readonly columnDefId: number;

  /**
   * ⛔ R-12: the version is a draft. Formula dependencies (`cfg.FormulaDependency`)
   * are written only by PUBLICATION, so in a draft the template formulas that read
   * the column never appear here — and "Not used anywhere" read as
   * "can be deleted". An honest explanation instead of a silent zero.
   */
  readonly isDraft?: boolean;
}): JSX.Element {
  const usage = useQuery({
    queryKey: columnUsageKey(columnDefId),
    queryFn: () => columnUsage(columnDefId),
  });

  const { lost, notice } = keptRead(usage);
  if (lost !== null) return lost;

  if (usage.data === undefined) {
    return <Skeleton height={120} radius="sm" data-column-usage="pending" />;
  }

  // ФВ-8.14: вид `data` тут — значення КОЛОНКИ в документах, а не довідника.
  const dataText = t('columns.usageDataInDocuments');

  if (!isDraft) {
    return (
      <>
        {notice}
        <RegistryUsageList usage={usage.data} dataText={dataText} />
      </>
    );
  }

  return (
    <Stack gap="xs">
      {notice}
      <Text size="sm" c="dimmed" data-column-usage="draft-note">
        {t('columns.usageDraftNote')}
      </Text>
      <RegistryUsageList usage={usage.data} dataText={dataText} />
    </Stack>
  );
}
