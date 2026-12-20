import { scriptKeys } from './scriptQueryKeys';
import { Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { useMemo, type JSX } from 'react';
import { methodologyCoverage } from '@/features/methodologies/api';
import { useInputColumnNames } from '@/features/methodologies/InputColumnLabel';
import { t } from '@/shared/i18n';
import { outputsWithoutColumn } from './scriptCoverage';
import { ScriptOutlineView } from './ScriptOutlineView';
import type { ScriptOutlineDto } from './types';

export interface ScriptOutlinePanelProps {
  readonly methodologyId: number;
  readonly versionId: number;
  readonly outline: ScriptOutlineDto | null;
}

/** "What it reads / what it writes": inputs, outputs (marked "no column"), tables, imports. */
export function ScriptOutlinePanel({
  methodologyId,
  versionId,
  outline,
}: ScriptOutlinePanelProps): JSX.Element {
  // ⚠ Version coverage key "outputs → columns" (`scriptKeys.coverage`): saving the script invalidates it.
  const coverage = useQuery({
    queryKey: scriptKeys.coverage(methodologyId, versionId),
    queryFn: () => methodologyCoverage(methodologyId, versionId),
  });

  // Input names come from the "Read by the script" list (the code stays small); columns without a name show only the code.
  const inputNames = useInputColumnNames(methodologyId, versionId);

  const missing = useMemo(
    () => outputsWithoutColumn(outline, coverage.data),
    [outline, coverage.data],
  );

  if (outline === null) return <Text c="dimmed">{t('common.loading')}</Text>;

  return (
    <Stack gap="sm">
      <ScriptOutlineView outline={outline} outputsWithoutColumn={missing} inputNames={inputNames} />
      {missing.size > 0 && (
        <Text size="xs" c="dimmed">
          {t('methodologyScript.outline.noColumnHint')}
        </Text>
      )}
    </Stack>
  );
}
