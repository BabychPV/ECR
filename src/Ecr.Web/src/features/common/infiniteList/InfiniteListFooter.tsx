import { useEffect, useRef, useState, type JSX } from 'react';
import { Box, Button, Group, Text } from '@mantine/core';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { useInfiniteScroll, type InfinitePager } from './useInfiniteScroll';

export interface InfiniteListFooterProps {
  readonly pager: InfinitePager;
  /** How many rows are already shown (after merging pages). */
  readonly shown: number;
  /** How many in total, if the server knows (`totalCount` of the first page); otherwise `null`. */
  readonly total?: number | null | undefined;
  /** Rows of a search, not of the whole list: says so instead of «all shown» (how many match, of how many). */
  readonly found?: string | undefined;
}

/**
 * W-3 (PO decision 11.11): footer of a list with infinite scroll — a sentinel, a status row (live region), a pause,
 * a failure with "Retry" and a "Load more" button (keyboard, environments without `IntersectionObserver`; `KIT.md` §6.5).
 *
 * ⚠ The caller sets `key` = the result key: a new filter — a new footer (the chain counter from zero).
 */
export function InfiniteListFooter({ pager, shown, total, found }: InfiniteListFooterProps): JSX.Element {
  const { sentinelRef, pause, loadMore } = useInfiniteScroll(pager, shown);
  // FR-14.26: the spinner only after the threshold (not from the first frame) — `usePendingLoading`.
  const loading = usePendingLoading(pager.isFetchingNextPage);
  const status = useRef<HTMLParagraphElement | null>(null);
  const [buttonFocused, setButtonFocused] = useState(false);
  const { hasNextPage } = pager;

  // ⚠ The last page removes the button from under keyboard focus: focus goes to the status row, not to `body`.
  useEffect(() => {
    if (!hasNextPage && buttonFocused) {
      status.current?.focus();
      setButtonFocused(false);
    }
  }, [hasNextPage, buttonFocused]);

  const progress = typeof total === 'number' ? t('common.shownOf', { shown, total }) : t('common.shownSoFar', { shown });
  const text =
    shown === 0
      ? ''
      : hasNextPage
        ? found === undefined
          ? progress
          : `${progress}. ${found}`
        : (found ?? t('list.allShown', { shown }));

  return (
    <Box mt="md" data-infinite-footer="" data-auto-pause={pause ?? 'none'}>
      <div ref={sentinelRef} aria-hidden="true" data-infinite-sentinel="" style={{ height: 1 }} />
      {pager.isFetchNextPageError && <ErrorAlert error={pager.error} onRetry={loadMore} />}
      <Group gap="sm">
        <Text ref={status} tabIndex={-1} size="sm" c="dimmed" role="status" data-infinite-status="">
          {text}
        </Text>
        {hasNextPage && (pause === 'chain' || pause === 'rows') && (
          <Text size="sm" c="dimmed" data-infinite-paused="">
            {t('list.autoPaused')}
          </Text>
        )}
        {hasNextPage && !pager.isFetchNextPageError && (
          <Button
            variant="default"
            loading={loading}
            onClick={loadMore}
            onFocus={() => setButtonFocused(true)}
            onBlur={() => setButtonFocused(false)}
            data-load-more=""
          >
            {t('documents.more')}
          </Button>
        )}
      </Group>
    </Box>
  );
}
