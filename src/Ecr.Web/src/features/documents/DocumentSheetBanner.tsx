import { type JSX } from 'react';
import { Badge, Button, VisuallyHidden } from '@mantine/core';
import { requestChatFocus, requestChatOpen } from '@/features/tableChat/chatStore';
import { badgeLook } from '@/shared/ui/StatusBadge';
import { periodLabel } from '@/features/workflow/SheetActions';
import { isEventOfSheet, useWorkflowHistory, type WorkflowEvent } from '@/features/workflow/api';
import { formatDate } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { DocumentLockBanner } from './DocumentLockBanner';
import type { DocumentLock } from './documentLock';

interface DocumentSheetBannerProps {
  readonly documentId: number;
  readonly periodKey: number;
  /** Код активного (видимого цій ролі) аркуша. */
  readonly sheetCode: string;
  /** ✎ RS: Id копії активного аркуша; `null`/не задано — оригінал. */
  readonly sheetCopyId?: number | null;
  /** Стан активного аркуша за період. */
  readonly state: string;
  readonly lock: DocumentLock | null;
  /** Ця людина може затвердити чи відхилити поданий аркуш. */
  readonly canDecide: boolean;
  /**
   * ✎ UAT-recalc-ux: поданий аркуш перераховано ПІСЛЯ подання. ✎ doc-head-a2: позначку малює шапка рядком «CHECK ·
   * Recalculated after submit · Compare with submitted» (`DocumentActionBar`); тут проп лише приймається.
   */
  readonly recalculatedAfterSubmission?: boolean;
  /**
   * ✎ recalc-window (рішення людини 12.12): чернетку перераховано в місяці, ЗАКРИТОМУ для вводу (GET /documents/{id} →
   * sheets[].recalculatedAfterInputClosed): числа закритого місяця зрушили — позначка є слідом. Зникає з поданням аркуша.
   */
  readonly recalculatedAfterInputClosed?: boolean;
  /** Приймальна 08.11 (i1): дія закритого періоду для `DocumentLockBanner`. */
  readonly periodAction?: JSX.Element | null;
  /** ✎ LAND-YEAR L7a: документ «рік» — ширші причини банера називають «Year YYYY» (`DocumentLockBanner`). */
  readonly yearLayout?: boolean;
  /**
   * ✎ D-6: документ «рік» — поданий чи затверджений МІСЯЦЬ, про який банер (ціль рішення людини, інакше найраніший
   * поданий / затверджений); `canDecide` — ця людина його вирішує. `null` — такого місяця немає (чи ще невідомо).
   * `undefined` — не річна розкладка: банер про аркуш за період сторінки, як було.
   */
  readonly monthTarget?:
    | { readonly periodKey: number; readonly state: 'Submitted' | 'Approved'; readonly canDecide: boolean }
    | null
    | undefined;
  /**
   * ✎ DOCUX L8 (рішення людини Q7): постійні стани «Submitted / Approved … by …» — ЧИП у рядку стану (`chips`), а не банер;
   * банери, що потребують дії (ширші блокування, «Rejected» з причиною), — під рядком дій (`alerts`). `all` — обидва.
   */
  readonly part?: 'all' | 'chips' | 'alerts';
}

/**
 * Банер стану аркуша з контекстом «хто, коли, що далі» (UI-26; макет
 * `docs/design/hybrid/screen-document.js`, `renderBanner`): «Submitted
 * 17 Sep 2026 by D. Akhmetova» і наступний крок для цієї ролі.
 *
 * ⚠ Ширші причини (`F-18`: архівний проєкт, закритий чи не відкритий період)
 * і аркуші без контексту — як і раніше `DocumentLockBanner`: вони важливіші
 * за стан аркуша. Текст поданого й затвердженого аркуша лишається тим самим
 * реченням із посібника (розділ 5.3), до нього лише додано заголовок і крок.
 *
 * ⛔ Хто й коли — лише з журналу переходів (`BE-11`) ЦЬОГО аркуша: найновіша
 * подія з `toState === state`. Журналу немає (вантажиться, відмова, порожній)
 * — заголовок без «хто/коли», а не вигадане ім'я. Код — лише активного
 * видимого аркуша, тож аркуш, прихований від ролі, сюди не потрапляє.
 */
export function DocumentSheetBanner(props: DocumentSheetBannerProps): JSX.Element | null {
  const banner = <SheetBannerBody {...props} />;
  // Позначка чернетки — у частині «чипи» (рядок стану), поруч із будь-яким банером чи без нього.
  if (props.recalculatedAfterInputClosed !== true || props.part === 'alerts') return banner;

  const warn = badgeLook('warning');
  return (
    <>
      {banner}
      <Badge
        size="sm"
        variant="transparent"
        radius="xs"
        c={warn.text}
        bg={warn.bg}
        styles={{ root: { textTransform: 'none', letterSpacing: 'normal', fontWeight: 700 } }}
        title={t('sheet.recalculatedAfterInputClosedHint')}
        data-recalculated-after-input-closed=""
      >
        {t('sheet.recalculatedAfterInputClosed')}
        <VisuallyHidden>{`: ${t('sheet.recalculatedAfterInputClosedHint')}`}</VisuallyHidden>
      </Badge>
    </>
  );
}

function SheetBannerBody({
  documentId,
  periodKey,
  sheetCode,
  sheetCopyId = null,
  state,
  lock,
  canDecide,
  periodAction = null,
  yearLayout = false,
  monthTarget,
  part = 'all',
}: DocumentSheetBannerProps): JSX.Element | null {
  const chips = part !== 'alerts';
  const alerts = part !== 'chips';
  // ✎ fx-doc-workflow-ux AC-0 (A-06): чернетка, повернена в роботу («Return for edits»), — банер із причиною, як при Reject.
  const returned =
    alerts && state === 'Draft' && !widerLock(lock) ? (
      <ReturnedBanner documentId={documentId} periodKey={periodKey} sheetCode={sheetCode} sheetCopyId={sheetCopyId} />
    ) : null;
  // ✎ D-6: річна розкладка — стан свій у кожного місяця: банер каже про МІСЯЦЬ, а не «аркуш поданий, правка закрита».
  if (monthTarget !== undefined && !widerLock(lock)) {
    const rejected = state === 'Rejected';
    if (!rejected && monthTarget === null) return returned;

    return (
      <>
        {returned}
        {/* Відхилений якір лишається видимим разом із причиною — навіть коли інший місяць поданий. */}
        {rejected && alerts && (
          <SheetStateBanner
            documentId={documentId}
            periodKey={periodKey}
            sheetCode={sheetCode}
            sheetCopyId={sheetCopyId}
            state="Rejected"
            canDecide={false}
            month
          />
        )}
        {monthTarget !== null && chips && (
          <SheetStateBanner
            documentId={documentId}
            periodKey={monthTarget.periodKey}
            sheetCode={sheetCode}
            sheetCopyId={sheetCopyId}
            state={monthTarget.state}
            canDecide={monthTarget.canDecide}
            month
          />
        )}
      </>
    );
  }

  const contextual =
    !widerLock(lock) && (lock === 'sheetSubmitted' || lock === 'sheetApproved' || state === 'Rejected');

  if (!contextual) {
    if (!alerts) return null;
    return (
      <>
        {returned}
        <DocumentLockBanner lock={lock} periodKey={periodKey} periodAction={periodAction} yearLayout={yearLayout} />
      </>
    );
  }

  const contextualState = lock === 'sheetSubmitted' ? 'Submitted' : lock === 'sheetApproved' ? 'Approved' : 'Rejected';
  if (contextualState === 'Rejected' ? !alerts : !chips) return null;

  return (
    <SheetStateBanner
      documentId={documentId}
      periodKey={periodKey}
      sheetCode={sheetCode}
      sheetCopyId={sheetCopyId}
      state={lock === 'sheetSubmitted' ? 'Submitted' : lock === 'sheetApproved' ? 'Approved' : 'Rejected'}
      canDecide={canDecide}
      month={false}
    />
  );
}

/**
 * Банер одного стану аркуша за період: хто й коли (журнал переходів цього періоду), що далі цій ролі.
 * ✎ D-6: `month` — річна розкладка: заголовок називає місяць, а текст каже про колонку місяця, а не про весь аркуш.
 */
function SheetStateBanner({
  documentId,
  periodKey,
  sheetCode,
  sheetCopyId,
  state,
  canDecide,
  month,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetCode: string;
  readonly sheetCopyId: number | null;
  readonly state: 'Submitted' | 'Approved' | 'Rejected';
  readonly canDecide: boolean;
  readonly month: boolean;
}): JSX.Element {
  const history = useWorkflowHistory(documentId, periodKey, true, sheetCopyId);
  const period = periodLabel(periodKey);
  // ✎ D-6: «Submitted 17 Sep by D. Akhmetova · April 2026» — місяць у заголовку, щоб не читалося як про якір.
  const monthSuffix = month ? ` · ${period}` : '';

  const event = latestInto(history.data, sheetCode, sheetCopyId, state);
  const who = event === null ? null : { name: event.byDisplayName, date: formatDate(event.at) };
  const lock = state === 'Submitted' ? 'sheetSubmitted' : state === 'Approved' ? 'sheetApproved' : undefined;

  // ✎ doc-head-a2 (макет A″): стан місяця вже каже чип шапки (`MonthHead`), тож тут — лише «хто · коли» («D. Akhmetova ·
  // 15 Dec»), без пояснення-речення (воно повторювало кнопки). Журналу немає — нічого не вигадуємо (лише прихований стан).
  if (state === 'Submitted' || state === 'Approved') {
    const title =
      state === 'Submitted'
        ? (who === null ? t('document.banner.submitted') : t('document.banner.submittedBy', who)) + monthSuffix
        : (who === null ? t('document.banner.approved') : t('document.banner.approvedBy', who)) + monthSuffix;

    return (
      <span
        className="ecr-head-sig"
        data-testid="document-sheet-banner"
        data-document-lock={lock}
        data-banner-period={month ? periodKey : undefined}
        data-sheet-state-chip={state}
        data-can-decide={canDecide || undefined}
        title={title}
      >
        {who === null ? <VisuallyHidden>{title}</VisuallyHidden> : t('document.head.whoWhen', who)}
      </span>
    );
  }

  // Rejected: аркуш знову редагується — банер каже причину й що робити далі.
  const reason = event?.reason ?? '';

  return (
    <ReturnCallout
      title={(who === null ? t('document.banner.rejected') : t('document.banner.rejectedBy', who)) + monthSuffix}
      reason={reason}
      next={t('document.banner.rejectedNext')}
      data={{ 'data-banner-period': month ? String(periodKey) : undefined }}
    />
  );
}

/**
 * ✎ doc-head-a2 (макет A″, вада 5): повернення — ОДИН рядок «<хто/коли>: «причина»» + «Reply», що відкриває Discussion
 * (там і відповідь, і історія). Причини немає — наступний крок словами. Довгий текст — з трикрапкою, повний — у `title`.
 */
function ReturnCallout({
  title,
  reason,
  next,
  data,
}: {
  readonly title: string;
  readonly reason: string;
  readonly next: string;
  readonly data: Record<string, string | undefined>;
}): JSX.Element {
  const text = reason.length > 0 ? `«${reason}»` : next;
  return (
    <div className="ecr-head-callout" role="status" data-testid="document-sheet-banner" {...data}>
      <span className="ecr-head-callout-text" title={`${title}: ${text}`}>
        <b>{`${title}:`}</b>{' '}
        <span data-testid={reason.length > 0 ? 'document-banner-reason' : undefined}>{text}</span>
      </span>
      <Button
        size="compact-xs"
        variant="default"
        data-testid="document-head-reply"
        onClick={() => {
          requestChatFocus();
          requestChatOpen();
        }}
      >
        {t('document.head.reply')}
      </Button>
    </div>
  );
}

/**
 * ✎ fx-doc-workflow-ux AC-0 (A-06): «Return for edits» лишав автору звичайну чернетку без причини (вона була лише в History).
 * Банер — коли НАЙНОВІША подія цього аркуша — `Reopen` у `Draft` (будь-яка пізніша подія, зокрема нове подання, його знімає).
 */
function ReturnedBanner({
  documentId,
  periodKey,
  sheetCode,
  sheetCopyId,
}: {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetCode: string;
  readonly sheetCopyId: number | null;
}): JSX.Element | null {
  const history = useWorkflowHistory(documentId, periodKey, true, sheetCopyId);
  const latest = Array.isArray(history.data)
    ? (history.data.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId)) ?? null)
    : null;
  if (latest === null || latest.action !== 'Reopen' || latest.toState !== 'Draft') return null;

  return (
    <ReturnCallout
      title={t('document.banner.returnedBy', { date: formatDate(latest.at), name: latest.byDisplayName })}
      reason={latest.reason ?? ''}
      next={t('document.banner.returnedNext')}
      data={{ 'data-banner-kind': 'returned' }}
    />
  );
}

/** Причина ширша за стан аркуша (`F-18`). */
function widerLock(lock: DocumentLock | null): boolean {
  return lock === 'projectArchived' || lock === 'periodClosed' || lock === 'periodNotOpen';
}

/** Найновіша подія переходу аркуша в цей стан (журнал — найновіші перші). */
function latestInto(
  events: readonly WorkflowEvent[] | undefined,
  sheetCode: string,
  sheetCopyId: number | null,
  state: string,
): WorkflowEvent | null {
  // ⚠ Відповідь не масив (старіший сервер, заглушка) — журналу немає.
  if (!Array.isArray(events)) return null;

  return events.find((event) => isEventOfSheet(event, sheetCode, sheetCopyId) && event.toState === state) ?? null;
}
