import type { JSX } from 'react';
import { Button, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { queryKeys } from '@/api/queryKeys';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { showApiError, showDone } from '@/shared/ui/notify';
import { seedNaeRoots } from './naeManualApi';

export interface NaeEmptyStateProps {
  /** Nodes can be created without AF (`Registry.EditData`, and for a not-yet-created registry also `EditDefinition`). */
  readonly canManual: boolean;
}

/**
 * "Create regions from registries" - a page toolbar button; the page shows it only while the tree is empty,
 * because the server allows `seed-roots` only for an empty tree (otherwise `422`).
 */
export function NaeSeedRootsButton(): JSX.Element {
  const queryClient = useQueryClient();
  const seed = useMutation({
    mutationFn: seedNaeRoots,
    onSuccess: async (result) => {
      // Both outcomes are said: how many regions appeared, or that every region of the registry is already there.
      showDone(result.created.length > 0 ? t('permits.nae.manual.seeded', { count: result.created.length }) : t('permits.nae.manual.seededNone'));
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() });
    },
    onError: async (error: unknown) => {
      // `422 naeTreeNotEmpty`: the tree was filled in the meantime - show the server's reason and re-read the tree.
      showApiError(error);
      await queryClient.invalidateQueries({ queryKey: queryKeys.registries.all() });
    },
  });
  const busy = usePendingLoading(seed.isPending);

  return (
    <Button
      size="xs"
      variant="default"
      loading={busy}
      disabled={seed.isPending}
      onClick={() => seed.mutate()}
      title={t('permits.nae.manual.seedHint')}
      data-nae-seed-roots=""
    >
      {t('permits.nae.manual.seed')}
    </Button>
  );
}

/**
 * Empty NAE tree: only an explanation of the three ways to fill it (loading from PI AF, import from Excel, manually). There are no buttons
 * here - they are the only ones, on the page toolbar (person 04.11: "why are the buttons repeated").
 */
export function NaeEmptyState({ canManual }: NaeEmptyStateProps): JSX.Element {
  return (
    <Stack gap="xs" role="status" data-nae-empty="">
      <Text fw={600}>{t('permits.nae.manual.emptyTitle')}</Text>
      <Text size="sm">{t('permits.nae.manual.emptyIntro')}</Text>
      <ol>
        <li>
          <Text size="sm">{t('permits.nae.manual.wayAf')}</Text>
        </li>
        <li>
          <Text size="sm">{t('permits.nae.manual.wayExcel')}</Text>
        </li>
        <li>
          <Text size="sm">{t('permits.nae.manual.wayManual')}</Text>
        </li>
      </ol>
      {!canManual && (
        <Text size="sm" c="dimmed">
          {t('permits.nae.import.hintAskAdmin')}
        </Text>
      )}
    </Stack>
  );
}