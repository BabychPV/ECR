import type { JSX } from 'react';
import { Alert, Group, List, Stack, Text, Title } from '@mantine/core';
import { useVersionMoves, type VersionMove } from '@/features/workflow/api';
import { usePeriodName } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Timestamp } from '@/shared/ui/Timestamp';

/** One move, and what has to be done about the numbers people typed. */
function MoveRow({ move }: { readonly move: VersionMove }): JSX.Element {
  const periodName = usePeriodName();

  return (
    <Stack gap="xs" role="listitem" data-testid="document-version-move">
      <Group gap="xs">
        <Text size="sm" c="dimmed">
          <Timestamp value={move.at} />
        </Text>
        <Text size="sm">{t('workflow.versionMove', { from: move.fromVersion, to: move.toVersion })}</Text>
        {(move.wholeProject || move.fromPeriodKey !== null) && (
          <Text size="sm" c="dimmed">
            {move.fromPeriodKey === null
              ? t('workflow.versionMoveWhole')
              : t('workflow.versionMoveFrom', { period: periodName(move.fromPeriodKey) })}
          </Text>
        )}
        <Text size="sm">{move.byDisplayName}</Text>
      </Group>
      {(move.typedColumns.length > 0 || move.typedColumnsOmitted) && (
        <Alert color="statusWarning" variant="light" data-testid="document-version-move-typed">
          <Text size="sm">{t('workflow.versionMoveTyped')}</Text>
          {move.typedColumns.length > 0 && (
            <List size="sm" my="xs">
              {move.typedColumns.map((column) => (
                <List.Item key={column} style={{ overflowWrap: 'anywhere' }}>
                  {column}
                </List.Item>
              ))}
            </List>
          )}
          {move.typedColumnsOmitted && <Text size="sm">{t('workflow.versionMoveTypedOmitted')}</Text>}
        </Alert>
      )}
    </Stack>
  );
}

/**
 * F191: the moves of the project of this document to other versions of the template, under the approval events of "More → History". A document
 * that was never moved shows no block. The request goes only when the dialog is open.
 */
export function VersionMoves({
  documentId,
  periodKey,
  year = false,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  /** A document of the year layout: the moves that touched any month of its year. */
  readonly year?: boolean;
}): JSX.Element | null {
  const moves = useVersionMoves(documentId, periodKey, year);

  if (moves.error !== null) return <ErrorAlert error={moves.error} onRetry={() => void moves.refetch()} />;
  if (moves.data === undefined || (moves.data.moves.length === 0 && !moves.data.olderOmitted)) return null;

  return (
    <Stack component="section" gap="xs" mt="md" aria-label={t('workflow.versionMoves')} data-testid="document-version-moves">
      <Title order={3} size="sm">
        {t('workflow.versionMoves')}
      </Title>
      <Stack gap="sm" role="list">
        {moves.data.moves.map((move) => (
          <MoveRow key={move.at} move={move} />
        ))}
      </Stack>
      {moves.data.olderOmitted && (
        <Text size="xs" c="dimmed">
          {t('workflow.versionMovesOlder')}
        </Text>
      )}
    </Stack>
  );
}
