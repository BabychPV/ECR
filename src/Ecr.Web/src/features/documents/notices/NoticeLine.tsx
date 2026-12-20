import type { JSX } from 'react';
import { Button, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { useUrlState } from '@/shared/ui/useUrlState';
import { useNotices, useRegisterNoticeLine } from './noticeStore';
import './notices.css';

/** Inspector address parameter (`DocumentInspector`: `?panel=issues|history|info|status`). */
const PanelParam = 'panel';

/**
 * ✎ DOCUX L7 (§3.3 of the plan): above the grid — AT MOST one line: the most important message and "+N more", which opens
 * the inspector Status tab with the full list (each item — with its own action). No messages — no line.
 */
export function NoticeLine(): JSX.Element | null {
  useRegisterNoticeLine();
  const notices = useNotices();
  const [, setPanel] = useUrlState(PanelParam);
  const top = notices[0];
  if (top === undefined) return null;
  // ⛔ What stops the next action (save failure, conflict) is always its own line, not behind "+N more".
  const blocking = notices.filter((notice) => notice.blocking === true);
  const shown = blocking.length > 0 ? blocking : [top];
  const more = notices.length - shown.length;

  return (
    <section className="ecr-notice-line" aria-label={t('document.notices.lineLabel')} data-testid="document-notice-line" data-notice-top={top.id} data-floating={blocking.length > 0 ? 'true' : undefined}>
      <div className="ecr-notice-top ecr-notice-list">
        {shown.map((notice) => (
          <div key={notice.id} data-notice-shown={notice.id}>
            {notice.render()}
          </div>
        ))}
      </div>
      {more > 0 && (
        <Button size="xs" variant="default" onClick={() => setPanel('status')} data-testid="document-notice-more">
          {t('document.notices.more', { count: more })}
        </Button>
      )}
    </section>
  );
}

/** ✎ DOCUX L7: the inspector Status tab — all messages by priority; empty — an explanation. */
export function NoticeList(): JSX.Element {
  const notices = useNotices();
  if (notices.length === 0) {
    return (
      <Text size="sm" c="dimmed" p="sm" data-testid="document-notice-list-empty">
        {t('document.notices.none')}
      </Text>
    );
  }

  return (
    <div className="ecr-notice-list ecr-notice-list--full" data-testid="document-notice-list">
      {notices.map((notice) => (
        <div key={notice.id} data-notice-id={notice.id}>
          {(notice.renderFull ?? notice.render)()}
        </div>
      ))}
    </div>
  );
}

/** How many messages (the counter on the Status tab). */
export function useNoticeCount(): number {
  return useNotices().length;
}
