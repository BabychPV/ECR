import type { JSX } from 'react';
import { NoticeSlot } from '@/features/documents/notices/NoticeSlot';
import { formatTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import type { ForeignChange } from './useSheetChanges';
import './liveBanner.css';

/** ✎ LIVE-STATUS: what the "Status changed" banner says. */
export interface StatusNotice {
  readonly state: string;
  /** Author of the transition from the transition log; `null` — unknown (never a made-up name). */
  readonly by: string | null;
}

interface SheetLiveBannersProps {
  readonly sheetDefId: number | null;
  readonly notice: StatusNotice | null;
  readonly onDismiss: () => void;
  readonly change: ForeignChange | null;
  readonly busy: boolean;
  /** Re-reads the tables named by `change`. */
  readonly onRefresh: () => void;
}

/** Banners about other users' changes, inside the live region of `useSheetLiveRefresh`. A lazy module (grid chunk budget). */
export default function SheetLiveBanners({ sheetDefId, notice, onDismiss, change, busy, onRefresh }: SheetLiveBannersProps): JSX.Element {
  const label = t('liveRefresh.refresh');

  return (
    <>
      {/* ✎ DOCUX L7: a foreign state transition and a foreign change go in the page message line, not as banners. Priority 5 (above
          calculation problems): the data on screen is stale, and the person must see this before the next edit (RC b18).
          ✎ e2e-stand RC b18 (liveStatus): a foreign STATE TRANSITION has priority 4, above "Updated by …" (5). Edit A, noticed by
          the previous poll, was published earlier with the same priority 5, and "Status changed by A: Submitted" hid behind
          "+1 more": B did not see that the sheet was now read-only and waiting for their decision. */}
      {notice !== null && (
        <NoticeSlot
          id={`live-status:${String(sheetDefId)}`}
          priority={4}
          tone="info"
          text={statusBannerText(notice)}
          onDismiss={onDismiss}
          testId="notice-live-status"
          data={{ 'data-live-status': notice.state }}
        >
        <div className="ecr-live-banner" data-testid="sheet-status-banner" data-live-status={notice.state}>
          <span className="ecr-live-banner-text">{statusBannerText(notice)}</span>
          <button
            type="button"
            className="ecr-full-btn ecr-live-refresh-btn"
            onClick={onDismiss}
            data-testid="sheet-status-dismiss"
          >
            {t('common.close')}
          </button>
        </div>
        </NoticeSlot>
      )}
      {change !== null && (
        <NoticeSlot
          id={`live-change:${String(sheetDefId)}`}
          priority={5}
          data={{ 'data-live-tables': [...change.tables.keys()].join(',') }}
          tone="info"
          text={bannerText(change)}
          actions={[{ label, run: onRefresh, keys: 'Shift+F5', testId: 'notice-live-refresh' }]}
          testId="notice-live-change"
        >
        <div className="ecr-live-banner" data-testid="sheet-live-banner" data-live-tables={[...change.tables.keys()].join(',')}>
          <span className="ecr-live-banner-text">{bannerText(change)}</span>
          <button
            type="button"
            className="ecr-full-btn ecr-live-refresh-btn"
            aria-busy={busy}
            onClick={onRefresh}
            data-testid="sheet-live-refresh"
          >
            {label}
          </button>
        </div>
        </NoticeSlot>
      )}
    </>
  );
}

/** "Updated by <user> at HH:MM"; unknown author or time — the generic text (never a made-up name). */
export function bannerText(change: ForeignChange): string {
  const time = change.at === null ? '' : formatTime(change.at);

  if (time === '') return t('liveRefresh.updatedNoTime');
  if (change.by === null || change.by.trim() === '') return t('liveRefresh.updatedByOther', { time });

  return t('liveRefresh.updatedBy', { user: change.by, time });
}

/** "Status changed by <user>: Submitted"; unknown author — "by another user". */
export function statusBannerText(notice: StatusNotice): string {
  const status = sheetStateLabel(notice.state);
  if (notice.by === null || notice.by.trim() === '') return t('liveStatus.changedByOther', { status });

  return t('liveStatus.changedBy', { user: notice.by, status });
}

/** Label of a sheet state (`status.sheet.*`, literal keys for the catalog guard); an unknown state — as is. */
function sheetStateLabel(state: string): string {
  switch (state) {
    case 'Draft':
      return t('status.sheet.Draft');
    case 'Submitted':
      return t('status.sheet.Submitted');
    case 'Approved':
      return t('status.sheet.Approved');
    case 'Rejected':
      return t('status.sheet.Rejected');
    default:
      return state;
  }
}
