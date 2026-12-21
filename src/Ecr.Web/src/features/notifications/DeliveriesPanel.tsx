import type { JSX, ReactNode } from 'react';
import {
  Button,
  Code,
  Group,
  ScrollArea,
  Skeleton,
  Stack,
  Table,
  Text,
  VisuallyHidden,
} from '@mantine/core';
import { useInfiniteQuery } from '@tanstack/react-query';
import { listNotificationDeliveries } from '@/features/notifications/api';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { Hint } from '@/shared/ui/Hint';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';

/**
 * Notification delivery log (`BE-33b`) — block of the `/admin/notifications` screen.
 *
 * ⛔ **The log is a statement about the PAST, and that is why the order of states here is not
 * cosmetic** (rule `L10`, directive No. 15 §0). An empty table under the
 * heading "deliveries" reads unambiguously: "there were no notifications". If
 * the request actually FAILED, the app has just lied about the past — and
 * lied convincingly, because it looks exactly the same as the truth. Therefore
 * the checks go strictly `error` → `isPending` → data, and in the failure state
 * there is NO table AT ALL: a banner instead of it, not next to it.
 *
 * ⛔ `AsyncBoundary` is NOT used here, although this order is exactly what it implements.
 * Its empty state and "no permission" state render their own `<Title order={4}>`,
 * while the block sits inside a page that already has its own headings: level 4
 * after level 2 fails `heading-order` in the `a11y (dark)` and
 * `a11y (light)` gates. So the states here are custom, while `ErrorAlert` is the same as
 * everywhere: a second presentation of failure would mean the error code is
 * visible on one screen and not on another.
 *
 * ⚠ There is deliberately NO filter by channel and status. The server does not yet
 * support filtering, and selecting within an already loaded page would lie in the same
 * way as an empty table: "no deliveries through this channel" while
 * they lie on the next page. A promise of a filter is costlier than its
 * absence.
 */

/**
 * Rows per page.
 *
 * ⚠ The default of `listNotificationDeliveries` itself is also 50; the number is named here
 * explicitly because the visibility of the "show more" button depends on it, and a silent
 * change of the API default would change the screen behaviour.
 */
const PageSize = 50;

/** Rows in the skeleton: roughly this many are visible without scrolling. */
const SkeletonRows = 8;

export function DeliveriesPanel(): JSX.Element {
  /*
   * ⚠ `useInfiniteQuery`, not `useQuery` with its own cursor state:
   * "show more" in the log READS ON, it does not page. Replacing the page would mean
   * the row the person has just been reading disappears from under their eyes — while the cursor marks
   * a position in exactly this result set, and there is no way back.
   */
  const pages = useInfiniteQuery({
    queryKey: ['notification-deliveries', PageSize],
    queryFn: ({ pageParam }) => listNotificationDeliveries(PageSize, pageParam),
    initialPageParam: null as string | null,

    // ⚠ `null` from the server means "end"; react-query treats `null`
    // and `undefined` the same — there is no more page, and no button either.
    getNextPageParam: (last) => last.nextCursor,
  });

  let body: ReactNode;

  // ⛔ 1. FAILURE. First and unconditional: a failed request also leaves the list
  // empty, and any emptiness check before this one would turn
  // "could not read" into "there were no notifications".
  if (pages.isError) {
    body = <ErrorAlert error={pages.error} onRetry={() => void pages.refetch()} />;
  } else if (pages.isPending) {
    // ⚠ 2. IN FLIGHT. A skeleton, not an empty table: the shape of the upcoming markup
    // is visible at once, and nothing jumps under the cursor (`FR-14.25`).
    body = (
      <Stack gap="xs" role="status" aria-busy="true">
        {/* ⚠ The skeleton is not audible to a screen reader — these are empty rectangles. The hidden
            label is the only thing that distinguishes "loading" from "nothing there"
            for someone who cannot see the screen. */}
        <VisuallyHidden>{t('common.loading')}</VisuallyHidden>
        <Skeleton height={28} radius="sm" />
        {Array.from({ length: SkeletonRows }, (_, index) => (
          <Skeleton key={index} height={24} radius="sm" />
        ))}
      </Stack>
    );
  } else {
    // 3. DATA. We get here only after a successful response, so the emptiness
    // below is already a genuine statement about the past, not ignorance.
    const rows = (pages.data?.pages ?? []).flatMap((page) => page.items);

    body =
      rows.length === 0 ? (
        /*
         * ⚠ An explanation, not a "table without rows" and not just "No
         * data": an empty block without words looks like a malfunction
         * (`ФВ-14.23`).
         *
         * ⛔ No `<Title>`: heading levels here would be introduced by the markup, not by the
         * content, and the heading order of the page would shift in exactly the state
         * that is opened least often — i.e. the defect would be noticed last.
         */
        <Stack gap="xs" align="center" py="xl">
          <Text fw={600}>{t('notifications.noDeliveries')}</Text>
          <Text size="sm" c="dimmed" ta="center" maw={420}>
            {t('notifications.noDeliveriesHint')}
          </Text>
        </Stack>
      ) : (
        <>
          {/* ⛔ `X-19`: the "Error" column carries the raw server text with no length
              limit — with a long message the row grew wider than the page, and it
              scrolled HORIZONTALLY AS A WHOLE, together with the block heading.
              `KIT.md` §6.5: the page does not scroll horizontally, wide content goes in its
              own `overflow:auto` (the same technique as `ChannelsPanel`
              next to it and `SecurityPage`/`PeriodsPage`). */}
          <ScrollArea type="auto" offsetScrollbars>
            <Table striped className="ecr-sticky-head">
              <Table.Thead>
                <Table.Tr>
                  <Table.Th>{t('notifications.at')}</Table.Th>
                  <Table.Th>{t('notifications.event')}</Table.Th>
                  <Table.Th>{t('notifications.channel')}</Table.Th>
                  <Table.Th>{t('notifications.status')}</Table.Th>
                  <Table.Th>{t('notifications.error')}</Table.Th>
                </Table.Tr>
              </Table.Thead>
              <Table.Tbody>
                {rows.map((row) => (
                  <Table.Tr key={row.id}>
                    {/* ⛔ `<Timestamp>` only: raw ISO in a cell is
                        `2026-09-20T08:15:42.1234567Z` where a person needs
                        two numbers out of nine. Precision is not lost — it
                        stays in `dateTime`/`title` (`D15-09`). */}
                    <Table.Td>
                      <Timestamp value={row.at} />
                    </Table.Td>

                    {/* ⚠ Event kind — from the catalogue, not the server code:
                        `JobFailed` is an `enum` member, it is not translated. */}
                    <Table.Td>{t(`notifications.event.${row.eventKind}`)}</Table.Td>

                    <Table.Td>{channelCell(row.channelName, row.channelId)}</Table.Td>

                    {/* ⛔ The only place where state becomes visible is the set. A custom
                        trio of colours here would be the seventeenth by count and
                        would silently diverge from the rest (directive No. 15 §2). */}
                    <Table.Td>
                      <StatusBadge kind="notificationDelivery" state={row.status} />
                    </Table.Td>

                    {/* ⚠ A dash, not emptiness: an empty cell reads
                        two ways — "no reason" or "did not load". */}
                    <Table.Td>{row.error ?? '—'}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          </ScrollArea>

          {/* ⚠ The button lives exactly as long as the server returns a cursor. A "show more"
              button that reads nothing on promises data that does not exist. */}
          {pages.hasNextPage && (
            <Group justify="center" mt="md">
              <Button
                variant="default"
                loading={pages.isFetchingNextPage}
                onClick={() => void pages.fetchNextPage()}
              >
                {t('notifications.showMore')}
              </Button>
            </Group>
          )}
        </>
      );
  }

  return (
    <Stack gap="sm" data-deliveries-panel="">
      {/* ⚠ The block label is NOT a heading (`<Title>`/`<h*>`): the level here would be set
          by the block markup, not by the page structure, and any recomposition of it
          would break `heading-order`. Bold text carries the same thing without
          promising heading navigation. */}
      <Text fw={600}>{t('notifications.deliveries')}</Text>
      {body}
    </Stack>
  );
}

/**
 * Channel in the cell.
 *
 * ⛔ `channelName === null` is a FACT, not a failure: the channel was deleted while the log
 * remained (`deleteNotificationChannel`: "deletes the channel together with its
 * rules; the delivery log remains"). So a dash cannot be here —
 * the delivery did happen, and into exactly this channel.
 *
 * ⛔ The identifier is shown as `<code>`, not as text, and this is not about the font.
 * A bare `17` in the "Channel" column reads as a name — next to "Accounting
 * mail" it looks like the same kind of value.
 * A monospace frame says it is a machine key, and the hint says why there is no name.
 *
 * ⚠ The hint is `Hint focusable`, not `title`: `title` is not visible from the keyboard,
 * while the explanation "channel deleted" is the only thing that distinguishes this row from a broken one.
 */
function channelCell(channelName: string | null, channelId: number): ReactNode {
  if (channelName !== null) return channelName;

  return (
    <Hint label={t('notifications.channelGone')} focusable>
      <Code>{channelId}</Code>
    </Hint>
  );
}
