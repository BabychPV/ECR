import { useState, type JSX } from 'react';
import { Anchor, Button, Group, List, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { queryKeys } from '@/api/queryKeys';
import {
  closeDocumentPeriodReopen,
  periodReopenKey,
  projectDocumentReopensKey,
  type ProjectDocumentReopenItem,
} from '@/features/documents/periodReopen/api';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { siteUntilText } from '@/shared/siteMoment';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { showApiError, showDone } from '@/shared/ui/notify';
import { monthQuery } from '@/shared/documentMonth';

interface PeriodReopenedDocumentsProps {
  readonly projectId: number;
  readonly periodKey: number;
  /** Month label ("January 2026") — for the confirmation heading and message. */
  readonly periodCaption: string;
  /** Site time zone (IANA): the deadline is shown in it, like the other calendar moments. */
  readonly timeZoneId: string;
  /** Active exceptions of THIS month (only visible documents — filtered by the server). */
  readonly items: readonly ProjectDocumentReopenItem[];
  /** Whether the user can close an exception (`Period.Reopen` in the project, the server's decision). */
  readonly canClose: boolean;
}

/** A moment in the site time zone with the hour; unparsed — as is. */
function siteTime(value: string, zone: string): string {
  return siteUntilText(value, zone) ?? value;
}

/**
 * "Locked · N document(s) reopened until …" for the exceptions of ONE month (the deadline is the latest, in the site time zone);
 * `null` — no exceptions. The same line is in the calendar (below) and on the year tile (`PeriodYearTiles`, debt-1109 i4-P3).
 */
export function reopenedSummaryText(
  items: readonly Pick<ProjectDocumentReopenItem, 'openUntil'>[],
  timeZoneId: string,
): string | null {
  if (items.length === 0) return null;

  const latest = items.reduce((max, item) => (Date.parse(item.openUntil) > Date.parse(max) ? item.openUntil : max), items[0]?.openUntil ?? '');

  return formatCount(items.length, 'periods.reopenedDocs.summary', { until: siteTime(latest, timeZoneId) });
}

/**
 * Acceptance i4: a closed month, open for individual documents, — "Locked · 1 document reopened until …" with
 * document numbers and the "Close now" action on the Periods tab.
 *
 * ⚠ Plurals use catalog categories (`formatCount`), never "1 documents". The deadline is the latest among the month's documents
 * (until then the month is not yet closed for all), in the SITE time zone (`siteMoment`), like "Locks on".
 *
 * ⛔ The right and visibility are decided by the server: a hidden document does not get into the list; without `Period.Reopen` the button
 * is unavailable, and the reason is in words next to it, like in the document banner (#782, i6).
 */
export function PeriodReopenedDocuments({
  projectId,
  periodKey,
  periodCaption,
  timeZoneId,
  items,
  canClose,
}: PeriodReopenedDocumentsProps): JSX.Element | null {
  const queryClient = useQueryClient();
  const [closing, setClosing] = useState<ProjectDocumentReopenItem | null>(null);

  const close = useMutation({
    mutationFn: (item: ProjectDocumentReopenItem) => closeDocumentPeriodReopen(item.documentId, item.periodKey),
    onSuccess: async (_, item) => {
      // The exception list (under the calendar prefix) and the calendar, the exception state and the document (#782) — the row is "Locked" again.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: projectDocumentReopensKey(projectId) }),
        queryClient.invalidateQueries({ queryKey: ['periods', projectId] }),
        queryClient.invalidateQueries({ queryKey: periodReopenKey(item.documentId, item.periodKey) }),
        queryClient.invalidateQueries({ queryKey: queryKeys.document.ofDocument(item.documentId) }),
        queryClient.invalidateQueries({ queryKey: queryKeys.slices.all() }),
      ]);
      setClosing(null);
      showDone(t('periods.reopenedDocs.closed', { period: periodCaption, document: item.documentName }));
    },
    onError: showApiError,
  });

  const summary = reopenedSummaryText(items, timeZoneId);
  if (summary === null) return null;

  return (
    // ✎ debt-1109 i4-P3: no top margin — the page no longer draws the "Locked" badge above the row (the row itself says "Locked").
    <Stack gap="xs" data-period-reopened-docs={periodKey}>
      <Text size="sm" fw={600} data-testid="period-reopened-summary">
        {summary}
      </Text>
      <List size="sm" spacing="xs" listStyleType="none" aria-label={t('periods.reopenedDocs.listLabel', { period: periodCaption })}>
        {items.map((item) => (
          <List.Item key={item.id} data-period-reopened-doc={item.documentId}>
            <Group gap="xs" wrap="wrap">
              <Anchor component={Link} to={`/documents/${String(item.documentId)}?${monthQuery(item.periodKey)}`} size="sm">
                {item.documentName}
              </Anchor>
              {items.length > 1 && (
                <Text span size="xs" c="dimmed">
                  {t('periods.reopenedDocs.itemUntil', { until: siteTime(item.openUntil, timeZoneId) })}
                </Text>
              )}
              <Button
                size="xs"
                variant="light"
                disabled={!canClose}
                onClick={() => setClosing(item)}
                data-testid="period-reopened-close"
              >
                {t('periods.reopenedDocs.closeNow')}
              </Button>
            </Group>
          </List.Item>
        ))}
      </List>
      {!canClose && (
        <Text size="xs" c="dimmed" data-testid="period-reopened-denied">
          {t('periods.reopenedDocs.noPermission')}
        </Text>
      )}

      <ConfirmModal
        opened={closing !== null}
        title={t('periods.reopenedDocs.confirmTitle', { period: periodCaption, document: closing?.documentName ?? '' })}
        text={t('periods.reopenedDocs.confirmText', {
          until: closing === null ? '' : siteTime(closing.openUntil, timeZoneId),
        })}
        verb={t('periods.reopenedDocs.closeNow')}
        isPending={close.isPending}
        onConfirm={() => {
          if (closing !== null) close.mutate(closing);
        }}
        onClose={() => setClosing(null)}
      />
    </Stack>
  );
}
