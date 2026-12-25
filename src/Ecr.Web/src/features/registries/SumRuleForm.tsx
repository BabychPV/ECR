import { useState, type JSX } from 'react';
import { useQuery, useQueryClient } from '@tanstack/react-query';
import { Button, Group, Paper, Select, Text } from '@mantine/core';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { RegistryDefDto, RegistryDefinitionDto } from '@/api/types';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { DecimalInput } from '@/shared/ui/DecimalInput';
import { isTolerance, isTarget, serverText, sumRuleParameters, withSumParameters, type RuleDraft } from './definition';
import { compositionOf } from './rc816/composition';

/** The registries that are a part of this one: only their fields can be added up (`RegistryRuleCompiler.ChildSumExpression`). */
function useParts(registryId: number) {
  const client = useQueryClient();
  return useQuery({
    queryKey: ['registries', 'parts', registryId] as const,
    queryFn: async () => {
      const all = await client.fetchQuery({
        queryKey: queryKeys.registries.list(),
        queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
      });
      const linked = all.filter((registry) =>
        registry.fields.some((field) => field.dataType === 'Lookup' && field.lookupRegistryDefId === registryId),
      );
      // The list does not tell a part from a mere reference; the definition does.
      const definitions = await Promise.all(
        linked.map(({ code }) =>
          client.fetchQuery({
            queryKey: queryKeys.registries.definition(code),
            queryFn: () => apiFetch<RegistryDefinitionDto>(`/api/v1/registries/${encodeURIComponent(code)}/definition`),
          }),
        ),
      );
      return definitions.filter((definition) => compositionOf(definition)?.parentRegistryDefId === registryId);
    },
  });
}

const named = (item: { readonly code: string; readonly nameL10n: RegistryDefDto['nameL10n'] }) => ({
  value: item.code,
  label: `${localized(item.nameL10n) || item.code} (${item.code})`,
});

/**
 * What a "sum of children" rule adds up: chosen from the definitions, never read out of the condition. The server writes the condition
 * from it at the save.
 */
export function SumRuleForm({
  rule,
  registryId,
  onApply,
  onCancel,
}: {
  readonly rule: RuleDraft;
  readonly registryId: number;
  readonly onApply: (rule: RuleDraft) => void;
  readonly onCancel: () => void;
}): JSX.Element {
  const now = sumRuleParameters(rule);
  const [child, setChild] = useState<string | null>(now?.child ?? null);
  const [field, setField] = useState<string | null>(now?.field ?? null);
  const [target, setTarget] = useState(now?.target ?? '');
  const [tolerance, setTolerance] = useState(now?.tolerance ?? '');
  const parts = useParts(registryId);

  return (
    <Paper withBorder p="xs">
      <AsyncBoundary
        isPending={parts.isPending}
        error={parts.error}
        data={parts.data}
        isEmpty={(all) => all.length === 0}
        emptyTitle={t('registries.rules.noParts')}
        emptyHint={t('registries.rules.noPartsHint')}
        onRetry={() => void parts.refetch()}
      >
        {(all) => {
          const fields = (all.find((part) => part.code === child)?.fields ?? []).filter(
            (item) => (item.dataType === 'Decimal' || item.dataType === 'Int') && item.isRetired !== true,
          );
          const chosen = fields.some((item) => item.code === field) ? field : null;
          return (
            <Group gap="xs" align="end">
              <Select
                size="xs"
                label={t('registries.rules.child')}
                value={all.some((part) => part.code === child) ? child : null}
                data={all.map(named)}
                allowDeselect={false}
                onChange={(next) => {
                  setChild(next);
                  setField(null);
                }}
              />
              <Select
                size="xs"
                label={t('registries.rules.childField')}
                value={chosen}
                data={fields.map(named)}
                disabled={child === null}
                allowDeselect={false}
                onChange={setField}
              />
              <DecimalInput
                size="xs"
                w={110}
                label={t('registries.rules.target')}
                value={target}
                error={target !== '' && !isTarget(target)}
                onValueChange={(next) => setTarget(serverText(next))}
              />
              <DecimalInput
                size="xs"
                w={150}
                label={t('registries.rules.tolerance')}
                value={tolerance}
                error={tolerance !== '' && !isTolerance(tolerance)}
                onValueChange={(next) => setTolerance(serverText(next))}
              />
              <Button
                size="xs"
                disabled={child === null || chosen === null || !isTarget(target) || !isTolerance(tolerance)}
                onClick={() => {
                  if (child !== null && chosen !== null) onApply(withSumParameters(rule, { child, field: chosen, target, tolerance }));
                }}
              >
                {t('registries.rules.setSum')}
              </Button>
            </Group>
          );
        }}
      </AsyncBoundary>
      <Group justify="space-between" mt="xs">
        <Text size="xs" c="dimmed">
          {t('registries.rules.sumHint')}
        </Text>
        <Button size="xs" variant="subtle" onClick={onCancel}>
          {t('common.cancel')}
        </Button>
      </Group>
    </Paper>
  );
}
