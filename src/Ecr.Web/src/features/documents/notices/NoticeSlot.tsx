import type { JSX, ReactNode } from 'react';
import { t } from '@/shared/i18n';
import { NoticeRow, type NoticeAction } from './NoticeRow';
import { useNoticeHost } from './noticeStore';
import { useOpenStatus } from './useOpenStatus';

interface NoticeSlotProps {
  readonly id: string;
  readonly priority: number;
  /** Stops the person's next action — always visible in the notice row. */
  readonly blocking?: boolean;
  /** Not in the row above the grid: the component shows the summary in a place of its own. */
  readonly quiet?: boolean;
  readonly tone: 'error' | 'warning' | 'info';
  /** The summary in ONE line (the row above the grid). */
  readonly text: string;
  /** Main actions of the summary; "Details" (full content in Status) is added automatically. */
  readonly actions?: readonly NoticeAction[];
  readonly onDismiss?: () => void;
  readonly testId?: string;
  /** Extra `data-*` of the summary row. */
  readonly data?: Readonly<Record<`data-${string}`, string>>;
  /** Full content — as before (banner, list, buttons): in the Status tab or in place when there is no row. */
  readonly children: ReactNode;
}

/**
 * ✎ DOCUX L7: wrapper of a notice block. On the document page (there is a `NoticeLine`) the block takes no space above the grid: in
 * the row — a summary with the main action and "Details", the full content in the Status tab. Elsewhere (another screen, a single test) —
 * content in place, as before.
 */
export function NoticeSlot({ id, priority, blocking, quiet, tone, text, actions = [], onDismiss, testId, data, children }: NoticeSlotProps): JSX.Element | null {
  const openStatus = useOpenStatus();
  const hosted = useNoticeHost(id, {
    priority,
    ...(blocking === true ? { blocking: true } : {}),
    ...(quiet === true ? { quiet: true } : {}),
    render: () => (
      <NoticeRow
        tone={tone}
        text={text}
        actions={[...actions, { label: t('document.notices.details'), run: openStatus }]}
        {...(onDismiss === undefined ? {} : { onDismiss })}
        {...(testId === undefined ? {} : { testId })}
        {...(data === undefined ? {} : { data })}
      />
    ),
    renderFull: () => <>{children}</>,
  });

  return hosted ? null : <>{children}</>;
}
