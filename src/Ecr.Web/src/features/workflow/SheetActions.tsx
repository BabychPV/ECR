import { lazy, Suspense, useEffect, useRef, useState, type ComponentProps, type JSX } from 'react';
import { Anchor, Button, Divider, Modal, Stack, Text } from '@mantine/core';
import { notifications } from '@mantine/notifications';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { apiFetch, EcrApiError } from '@/api/client';
import type {
  ApproveSheetRequest,
  DocumentSummary,
  JobStatus,
  RecalculateDocumentRequest,
  ReopenDocumentRequest,
  SheetWorkflowRequest,
} from '@/api/types';
import { locksDataActions, type DocumentLock } from '@/features/documents/documentLock';
import { recalcBlockOf, serverEligibility } from './recalcAvailability';
import { calcStatusKey, getCalcStatus } from '@/features/documents/calcStatus/useDocumentCalcStatus';
import { calculationIssuesKey, calculationIssuesYearKey, getCalculationIssues } from '@/features/calculationIssues/api';
import { issueWarningCount } from './issueWarning';
import { invalidateSlices } from '@/features/grid/sliceCache';
import { refreshSheetWorkflow } from './refreshSheetWorkflow';
import { useStatusStale } from './statusStale';
import { acknowledgeApprovalRevision, forgetApprovalRevision, seenApprovalRevision } from './approvalRevision';
import { can, useSession, type MeDto } from '@/shared/session/useSession';
import { LazyConfirmModal, LazyReasonModal, LazySourceImpactModal } from './lazyDialogs';
import { pendingSlices, usePendingCount } from '@/features/grid/pendingStore';
import {
  editedMonths,
  editedPeriods,
  fetchSourceImpact,
  impactRefusal,
  isEditNoticeSuppressed,
  recalculateApprovedDependents,
  suppressEditNotice,
  type ConfirmedImpact,
  type SourceImpact,
  type SourceImpactAction,
} from './sourceImpact';
import { Hint } from '@/shared/ui/Hint';
import { notificationCloseButtonProps, showApiError, showDone, showWarning } from '@/shared/ui/notify';
import {
  submissionTargetKey,
  useApproverEditAvailability,
  useRecallAvailability,
  useSubmissionTarget,
  type RecallSheetRequest,
  type SubmissionTarget,
} from './api';
import { jobRefetchInterval, outcomeOf } from './jobFollow';
import { queueText } from '@/features/jobs/queueEta';
import { useSettledAction } from '@/features/grid/settleEdits';
import { isRecalculateKey, isTypingOrDialogTarget } from '@/features/grid/shortcutKey';
import { useNarrowScreen } from '@/shared/narrowScreen';
import { RecalcSkippedList, type RecalcRequestOutcome } from './RecalcSkippedList';
import { isAllowed, type WorkflowAction } from './transitions';
import { clearDecisionTarget, pickDecisionMonth, publishDecisionView, useDecisionPicks, type DecisionKind } from './decisionTarget';
import { editsDeferToServer, isEditable } from './sheetEditability';
import { GrantOrder, meetsGrant, type GrantLevelName } from './grantLevels';
import { roleGrantsApply } from '@/features/documents/projectGrant';
import { t } from '@/shared/i18n';
import { formatPeriodKey } from '@/shared/format';
import { DisabledReason } from '@/features/common/DisabledReason';
import {
  guardSubmitNeedsInput,
  isOwnRecalculationPending,
  isSubmitWrongState,
  showSubmitWaitsRecalc,
  SubmitWaitsRecalcNoticeId,
} from './submitGuide';
import { withdrawNotice } from '@/features/documents/notices/noticeStore';
import { isRequiredInputsRefusal, refreshAllRequiredInputs } from '@/features/grid/requiredInputsServer';

/**
 * Причина невдалого перерахунку в тості — окремим чанком (`D-132`): з'являється лише на відмові
 * фонової задачі, а `SheetActions` сидить у бюджеті `DocumentPage`/`PeriodsPage`.
 */
const LazyJobFailureView = lazy(async () => ({ default: (await import('@/features/jobs/JobFacts')).JobFailure }));

/** Ті самі пропи, що `JobFailure`: тост несе код і кореляцію (`X-04`), а код компонента — лише на відмові. */
function JobFailure(props: ComponentProps<typeof LazyJobFailureView>): JSX.Element {
  return (
    <Suspense fallback={null}>
      <LazyJobFailureView {...props} />
    </Suspense>
  );
}

/**
 * Відмова дії над аркушем — з назвою аркуша (A2-08), окремим чанком.
 *
 * ⚠ Lazy: модуль потрібен лише на відмові, а `SheetActions` сидить у бюджеті
 * `DocumentPage`/`PeriodsPage` (ліміт 250 КБ). Не довантажився — текст сервера.
 */
function showSheetError(error: unknown, sheetName: string | null): void {
  import('./sheetDenial').then(
    (module) => module.showSheetError(error, sheetName),
    () => showApiError(error),
  );
}

/**
 * B46(2), живий прохід W15s: тост F9 / «Recalculate» показував сирий ідентифікатор задачі
 * («… as job Recalculation-doc96-p202610-s218-…» — `humanizeJobId` такого вигляду не впізнає).
 * Тепер — лише «перерахунок аркуша в черзі»; хід задачі й так видно на кнопці аркуша (опитування
 * `GET /jobs/{id}` нижче) і в шухляді «My tasks» (усі ролі, `mine=true`).
 *
 * Шлях до самої задачі — посилання на `/admin/jobs?id=<сирий jobId>` (той самий, що в тості збору
 * `SourcesPage`), і ЛИШЕ з `System.ViewHealth`: маршрут `/admin/jobs` закритий цим правом
 * (`routes.ts`), без нього посилання вело б у 403.
 *
 * ⚠ Тости живуть поза `RouterProvider` (`App.tsx`), тож `Link` у тості без контексту. B98(2): перехід —
 * звичайне посилання за `href` (B107: у НОВІЙ вкладці), без `UNSAFE_NavigationContext` (не
 * стабільний API). `router.navigate` застосунку тут недоступний: `features` не імпортують `app` навіть
 * динамічно (сторож `ClientLayerRulesTests`), а мосту навігації в `shared` поки немає.
 */
function showSheetRecalcQueued(jobId: string, mayOpenJob: boolean): void {
  const message = t('workflow.sheetRecalcQueued');

  if (!mayOpenJob) {
    showDone(message);
    return;
  }

  const to = `/admin/jobs?id=${encodeURIComponent(jobId)}`;
  const id = notifications.show({
    color: 'statusSuccess',
    closeButtonProps: notificationCloseButtonProps,
    message: (
      <Stack gap="xs">
        <Text size="sm">{message}</Text>
        <Anchor
          href={to}
          // B107(a): нова вкладка — аркуш, на якому натиснули F9, лишається відкритим (повне завантаження
          // сторінки задач у поточній вкладці скидало б його стан).
          target="_blank"
          rel="noopener noreferrer"
          size="sm"
          onClick={() => notifications.hide(id)}
        >
          {t('registries.impact.openJob')}
        </Anchor>
      </Stack>
    ),
  });
}

/** Аркуш, над яким виконуються дії робочого процесу. */
interface SheetActionsProps {
  /** Документ. */
  documentId: number;
  /** Аркуш; гранулярність робочого процесу — `аркуш × період` (D-38). */
  sheetDefId: number;
  /**
   * RS: копія аркуша (`sheetCopyId` з `GET …/tables`); `null`/не задано — оригінал. Іде в запитах подання,
   * погодження, повернення й відкликання (контракт: необов'язкове `sheetCopyId`).
   */
  sheetCopyId?: number | null | undefined;
  /** Період. */
  periodKey: number;
  /** Поточний стан аркуша за цей період. */
  state: string;

  /**
   * Назва аркуша мовою інтерфейсу — для відмов `ECR-ACCS-0403` (A2-08):
   * «аркуш «Викиди» не можна…», а не «аркуш 2». Не задано — текст сервера.
   */
  sheetName?: string | null | undefined;
  /** ✎ DOCUX Q3: код аркуша — стани оригіналу й копій у картці (`sheetStates[КОД]`, `sheetStates[КОД#копія]`). */
  sheetCode?: string | null | undefined;

  /**
   * Чому документ за цей період не змінити (`F-18`): архівний проєкт, закритий
   * чи ще не відкритий період. `null`/не задано — нічого не заважає.
   */
  lock?: DocumentLock | null | undefined;

  /**
   * ✎ D-6: документ з розкладкою «рік, місяці в колонках» — один аркуш на всі 12 місяців, а стан погодження в кожного
   * місяця свій. Сторінка стоїть на якорі року, тож `state`/`periodKey` — якірні; рішення (затвердити, відхилити,
   * повернути, відкликати) беруть ЦІЛЬОВИЙ місяць зі `submission-target.monthColumns`, як подання свій (D-441).
   */
  yearLayout?: boolean | undefined;

  /**
   * ✎ D-6: місяць, який переглядач хоче вирішувати (`?decide=202604` з «My tasks → Awaiting my approval → Review»):
   * `?periodKey` річної сторінки нормалізується до якоря, тож місяць черги йде окремим параметром. Діє, лише коли
   * місяць справді чекає на затвердження; інакше — найраніший, що чекає.
   */
  decideMonth?: number | null | undefined;

  /**
   * ✎ D-6: `?decide` зроблено ціллю (чи він не підходить) або аркуш змінився — сторінка прибирає параметр з адреси, щоб
   * він не діяв на наступні відкриття й інші аркуші.
   */
  onDecideConsumed?: (() => void) | undefined;
}

// Рівні гранта (`GrantOrder`, `meetsGrant`) — у `grantLevels.ts` (бюджет маршрутів, D-132); реекспорт для наявних імпортів.
export { meetsGrant, type GrantLevelName } from './grantLevels';

/**
 * Ефективний рівень гранта для дій робочого процесу над аркушем.
 *
 * ⛔ Це ТОЧНЕ дзеркало `EditRules.Effective` для трьох рішень — `CanSubmit`,
 * `CanApprove`, `CanReopen`, — і саме тому воно взагалі можливе на клієнті.
 * Усі три приходять із `AccessDecisionService` з `columnDefId: 0`, а
 * `BuildContextAsync` при `columnDefId == 0` НЕ читає метадані шаблону й лишає
 * `tableDefId = 0`. Тобто ланцюг ресурсів для них — рівно
 * `Project:{id} → Sheet:{id} → Table:0 → Column:0`, а перших двох достатньо:
 * грантів на `Table:0`/`Column:0` не буває, бо нуль — не ідентифікатор.
 *
 * ⚠ Для КОМІРОК такого дзеркала немає й бути не може (`features/grid/permissions.ts`:
 * «клієнт не повторює правил доступу») — там у ланцюг входять справжні
 * `Table`/`Column`, обчислюваність колонки, вікна доступу й стан рядка, і
 * сервер тому віддає готові рішення зрізом. Тут же сервер рішення не віддає
 * зовсім, а `/api/v1/me` віддає `grants`/`denies` саме для того, щоб не
 * показувати кнопку, яка дасть 403 (`GetCurrentUserHandler`, `useSession`).
 *
 * ⚠ Невідома назва рівня — це `None`, а не «пропустимо»: розширення
 * серверного переліку не має відкривати кнопку мовчки.
 *
 * @param me Профіль із `/api/v1/me`.
 * @param projectId Проєкт документа; `null` — ще невідомий.
 * @param sheetDefId Аркуш.
 * @param actsAsDeputy Картка: заступник власника (`DocumentSummary.actsAsDeputy`, рішення сервера).
 */
export function effectiveGrant(
  me: MeDto | undefined,
  projectId: number | null,
  sheetDefId: number,
  actsAsDeputy = false,
): GrantLevelName {
  if (me === undefined || projectId === null) return 'None';

  /*
   * ⚠ `denies`/`grants` беруться ЗАХИЩЕНО, хоч у типі вони обов'язкові.
   * Профіль приходить мережею: старіший сервер, обрізаний проксі або заглушка
   * в тесті дають об'єкт без цих полів — і падіння тут знесло б усю шапку
   * документа через межу помилок, замість того щоб просто не показати кнопку.
   * Відсутнє поле = немає гранта = `None`: відмова закрита, а не відкрита.
   */
  const denies: readonly string[] = me.denies ?? [];
  const grants: Readonly<Record<string, string>> = me.grants ?? {};

  // Від найширшого до найдрібнішого — той самий масив, що в `EditRules.Effective`.
  const scopes = [`Project:${projectId}`, `Sheet:${sheetDefId}`, 'Table:0', 'Column:0'];

  // Заборона перемагає на будь-якому рівні (ФВ-6.6).
  if (scopes.some((scope) => denies.includes(scope))) return 'None';

  /*
   * ⛔ S2 — та сама передумова, що в `EditRules.Effective`: грант на аркуш
   * діє лише в проєкті, який користувач бачить (грант на проєкт ≥ `Read`).
   * Id аркуша належить ВЕРСІЇ ШАБЛОНУ, спільній для всіх проєктів шаблону;
   * без цієї умови `Sheet:S = Approve` «з проєкту A» показав би кнопку в B.
   * `None` і невідома назва рівня передумовою не є.
   */
  const projectLevel = grants[`Project:${projectId}`];
  if (projectLevel === undefined || (GrantOrder as readonly string[]).indexOf(projectLevel) < GrantOrder.indexOf('Read')) {
    // ✎ P-1201-DEPUTY: заступник без гранта на проєкт — рівно Submit (гранти на аркуш тут не діють, S2).
    return actsAsDeputy ? 'Submit' : 'None';
  }

  // Дозвіл — з найдрібнішого ОГОЛОШЕНОГО рівня: грант на аркуш перекриває
  // грант на проєкт, і саме так права звужують точково.
  for (let i = scopes.length - 1; i >= 0; i--) {
    const level: string | undefined = grants[scopes[i] ?? ''];
    if (level === undefined) continue;

    const known = (GrantOrder as readonly string[]).includes(level) ? (level as GrantLevelName) : 'None';
    // ✎ P-1201-DEPUTY: на рівні ПРОЄКТУ (i = 0) — щонайменше Submit; дрібніший грант і далі точково звужує.
    return actsAsDeputy && i === 0 && !meetsGrant(known, 'Submit') ? 'Submit' : known;
  }

  return 'None';
}

/**
 * Поріг рівня, з якого СЕРВЕР приймає дію.
 *
 * ⛔ `reject` — теж `Approve`, і це не описка: відхилення йде тим самим
 * `POST /documents/{id}/approve` з `approved: false`, тобто через
 * `ApproveSheetHandler` → `CanApproveAsync` → `EditRules.CanApprove`. Порогів
 * у сервера два, а не три.
 */
const RequiredGrant: Readonly<Record<'submit' | 'approve' | 'reject', GrantLevelName>> = {
  submit: 'Submit',
  approve: 'Approve',
  reject: 'Approve',
};

/**
 * Робочий процес аркуша: подати, затвердити, відхилити, повернути, перерахувати.
 *
 * ⛔ Компонент з'явився після аудиту, і знахідка була найдорожчою за проєкт:
 * **із сорока дій запису дев'ятнадцять не мали в інтерфейсі жодної кнопки**, і
 * серед них `POST /documents/{id}/approve`. Тобто робочий процес обривався на
 * поданні: документ можна було подати і не можна затвердити, а без `Approved`
 * дані не стають дійсними (`ФВ-5.14`) і не потрапляють у звіти для регулятора
 * (`ФВ-10.11`).
 *
 * ⚠ Тести API при цьому були зелені й праві: вони доводять, що ендпоінт
 * працює, а не що до нього веде кнопка. Жоден зі сторожів цього не бачив за
 * побудовою — усі йшли від клієнта до сервера. Тепер є тринадцятий, який іде
 * назустріч.
 *
 * ⛔ Кнопка показується за ДВОМА умовами: стан аркуша (`transitions.ts`) і
 * право. Стан каже, чи є що робити; право — чи цій людині можна. Маршрут
 * погодження рахує сервер (`IAccessDecisionService.CanApproveAsync`), і
 * клієнт його не відтворює: друга реалізація правил доступу розійшлася б із
 * першою і показувала б дозвіл там, де сервер відмовляє.
 *
 * ⚠ «Право» тут — це і функціональне право (`permissions`, напр.
 * `Calculation.Recalculate`), і РІВЕНЬ ГРАНТА на ресурс (`grants`/`denies`):
 * робочий процес сервер закриває саме рівнем, а не іменованим правом — див.
 * `effectiveGrant` нижче. Клієнт відтворює рівно ту частину рішення, яка
 * НЕ залежить від бази (гранти вже в `/api/v1/me`); решта — стан періоду,
 * помилки валідації, черга кроку маршруту — лишається за сервером, і кнопка,
 * яка через них відмовить, показує причину відмовою, а не зникненням.
 */
export function SheetActions(props: SheetActionsProps): JSX.Element {
  const actions = useSheetActions(props);
  const { recalculate, submit, approve, reject, reopen, recall } = actions;
  const hasAnyAction =
    recalculate !== null || submit !== null || approve !== null || reject !== null || reopen !== null || recall.length > 0;
  // ✎ LIVE-STATUS: застарілий стан — кнопки на місці, але недоступні.
  const staleProps = actions.stale ? { 'data-disabled': true, 'aria-disabled': true } : {};

  return (
    <>
      {hasAnyAction && (
        // ⚠ Роздільник — лише коли є ЩО розділяти: порожній `Divider` без
        // жодної кнопки за ним (роль без жодного права робочого процесу,
        // напр. Auditor) виглядав би як зламаний хвіст рядка.
        <Divider orientation="vertical" />
      )}
      {/*
       * ⛔ Прогалина 2 директиви паритету зі старою системою (Q-327 →
       * Q-331): до Q-331 кнопка стояла на екрані ОДНОГО аркуша
       * (`SheetActions` отримує `sheetDefId`), а `POST
       * /documents/{id}/recalculate` перераховувала ВЕСЬ документ — усі
       * аркуші за цей період, не лише активний. Тепер `sheetDefId`
       * справді йде в тілі запиту, і сервер звужує ЗАПИС до таблиць цього
       * аркуша. Підказка лишається (текст оновлено), бо нюанс і досі є:
       * формула цього аркуша має право читати дані сусіднього, тож
       * перерахунок однаково враховує весь документ на ВХОДІ, хоч і пише
       * лише в цей аркуш. Підпис кнопки лишається нейтральним «Recalculate»
       * (той самий, що й на екрані проєкту, `PeriodsPage.tsx`).
       */}
      {recalculate !== null && (
        // ⚠ `Hint`, а не `Tooltip`: кнопка фокусується, але `Tooltip` не
        // давав `aria-describedby`, тож читач не чув нюансу про сусідні аркуші.
        <RecalculateButton recalculate={recalculate} />
      )}

      {recalculate?.runFull != null && (
        <Hint label={t('workflow.recalculateFullHint')}>
          <Button variant="default" loading={recalculate.loading} onClick={recalculate.runFull}>
            {t('workflow.recalculateFull')}
          </Button>
        </Hint>
      )}

      {recalculate?.queueText != null && (
        <Text size="xs" c="dimmed" role="status" data-recalc-queue="">
          {recalculate.queueText}
        </Text>
      )}

      {submit !== null && (
        // ✎ D-441: поки ціль — підставна відповідь попереднього аркуша/періоду, кнопка недоступна з поясненням.
        // ⚠ `Hint` завжди (лише `disabled`): умовна обгортка перемонтовувала б кнопку і губила фокус.
        // ✎ D-6 (п. 11): сервер відхилить подання (місяць джерела не затверджено) — недоступна з причиною.
        <Hint
          label={submit.blockedReason ?? t('common.loading')}
          disabled={!submit.checking && submit.blockedReason === null}
        >
          <Button
            loading={submit.loading}
            onClick={submit.run}
            data-disabled={submit.checking || submit.blockedReason !== null}
            aria-disabled={submit.checking || submit.blockedReason !== null || undefined}
            aria-busy={submit.checking || undefined}
          >
            {submitLabel(submit.periodKey)}
          </Button>
        </Hint>
      )}

      {/* ⛔ Затвердження і відхилення — пара, і показуються разом. Кнопка
          «Затвердити» без «Відхилити» перетворює погодження на формальність:
          єдиний спосіб не затвердити — не натиснути нічого, і аркуш висить
          у `Submitted` без жодного сліду причини. */}
      {/* ⛔ `X-05`: `color="green"` давав білий текст на заливці з
          контрастом 2.4:1 — токен `statusSuccess` підібрано під `primaryShade`
          цієї теми до AA 4.5:1 (`theme.ts`, `contrast.test.ts`).
          ⛔ `X-25`: затвердження йшло одним кліком без підтвердження, хоча
          «Reject» і «Return for edits» питають. Затверджені дані йдуть у
          звітність регулятору — це та сама вага рішення. */}
      {approve !== null && (
        // ✎ D-6: сервер відхилить затвердження (місяць джерела не затверджено) — недоступна з причиною.
        <Hint label={approve.blockedReason ?? ''} disabled={approve.blockedReason === null}>
          <Button
            color="statusSuccess"
            loading={approve.loading}
            onClick={approve.ask}
            {...staleProps}
            {...(approve.blockedReason !== null ? { 'data-disabled': true, 'aria-disabled': true } : {})}
          >
            {t('workflow.approve')}
          </Button>
        </Hint>
      )}

      {/* ✎ 2026-10-06: у панелі дій — лише варіанти з рамкою чи заливкою
          (`docs/design/ui-conventions.md`, «Кнопки»): `light` без рамки
          поруч з обвідними читався як кнопка іншого розміру. */}
      {reject !== null && (
        <Button color="statusError" variant="outline" onClick={reject.ask} {...staleProps}>
          {t('workflow.reject')}
        </Button>
      )}

      {reopen !== null && (
        <Button variant="default" onClick={reopen.ask} {...staleProps}>
          {t('workflow.reopen')}
        </Button>
      )}

      {recall.map((item) => (
        <Button key={String(item.periodKey ?? 'sheet')} variant="default" onClick={item.ask} {...staleProps}>
          {decisionLabel('recall', item.periodKey)}
        </Button>
      ))}

      {actions.dialogs}
    </>
  );
}

/** RC14-B: поданий сусідній аркуш - кнопка лишається, але `aria-disabled` + причина замість підказки. */
function RecalculateButton({
  recalculate,
}: {
  readonly recalculate: NonNullable<SheetActionsModel['recalculate']>;
}): JSX.Element {
  const button = (
    <Button
      variant="default"
      loading={recalculate.loading}
      onClick={recalculate.run}
      // `UI-41`: читалка називає клавішу; на кнопці — видимий `F9`, як `kbd` у макеті.
      aria-keyshortcuts="F9"
      rightSection={<RecalculateKbd />}
    >
      {recalculate.running ? t('workflow.recalcRunning') : t('workflow.recalculate')}
    </Button>
  );

  return recalculate.blockedReason !== null ? (
    <DisabledReason reason={recalculate.blockedReason}>{button}</DisabledReason>
  ) : (
    <Hint label={t('workflow.recalculateHint')}>{button}</Hint>
  );
}

/** `UI-41`: видима клавіша `F9` біля «Recalculate» — як `kbd` у макеті (`screen-document.js`). */
export function RecalculateKbd(): JSX.Element {
  return (
    <Text span size="xs" ff="monospace" c="dimmed" aria-hidden="true" data-recalc-kbd="">
      F9
    </Text>
  );
}

/** Назва періоду для кнопки й попередження; невідомий ключ — сам ключ. */
export function periodLabel(periodKey: number): string {
  return formatPeriodKey(periodKey) || String(periodKey);
}

/** ✎ D-441: «Подати: <період>» — кнопка називає період, який подасть. */
export function submitLabel(periodKey: number): string {
  return t('workflow.submitPeriod', { period: periodLabel(periodKey) });
}

/** ✎ D-6: місяць цілі рішення, перелік місяців для вибору й сам вибір (річна розкладка). */
export interface DecisionPeriod {
  readonly periodKey: number | null;
  readonly options: readonly number[];
  readonly pick: (periodKey: number) => void;
}

/** ✎ submitted-months AC-3: як часто річна сторінка перечитує стани всіх місяців (як опитування якоря, `SheetChangesPollMs`). */
export const YearMonthsPollMs = 30_000;

/**
 * ✎ D-6: місяць річного аркуша — стан і права ЦІЄЇ людини над ним (сервер, `submission-target.monthColumns`: те саме
 * правило, що й дія). Право в річному аркуші своє на кожен місяць: крок маршруту, автор подання.
 */
interface MonthState {
  readonly periodKey: number;
  readonly status: string;
  /** Затвердити / відхилити (місяць `Submitted`). */
  readonly canDecide: boolean;
  /** Відкликати власне подання (місяць `Submitted`, перший крок не підписано). */
  readonly canRecall: boolean;
  /** Повернути затверджений місяць у роботу. */
  readonly canReturn: boolean;
  /** Місяць джерела HSE400, ще не затверджений, через який сервер відхилить затвердження цього (поданого) місяця. */
  readonly unapprovedSource: number | null;
}

/** ✎ D-6: стани місяців річного аркуша за зростанням — з `monthColumns` (колонки різних таблиць одного місяця зливаються). */
function monthStatesOf(data: SubmissionTarget | undefined): readonly MonthState[] {
  if (data === undefined || !Array.isArray(data.monthColumns)) return [];

  const byKey = new Map<number, MonthState>();
  for (const column of data.monthColumns) {
    const seen = byKey.get(column.periodKey);
    // ⚠ Права місяця однакові в усіх його колонках; поле, якого немає (старіший сервер), — «не можна».
    byKey.set(column.periodKey, {
      periodKey: column.periodKey,
      status: seen?.status ?? column.sheetStatus,
      canDecide: (seen?.canDecide ?? false) || column.canDecide === true,
      canRecall: (seen?.canRecall ?? false) || column.canRecall === true,
      canReturn: (seen?.canReturn ?? false) || column.canReturn === true,
      unapprovedSource: seen?.unapprovedSource ?? column.unapprovedSourcePeriodKey ?? null,
    });
  }

  return [...byKey.values()].sort((a, b) => a.periodKey - b.periodKey);
}

/**
 * ✎ Аудит BL-1: відмова «аркуш змінився, відколи ви його відкрили» (`409 approvalStateChanged`) — ревізія стану, з якою
 * сервер порівнював (`statusRevision`); `null` — інша відмова.
 */
function changedSinceOpened(error: unknown): { readonly revision: string | null } | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== 409) return null;
  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] !== ApprovalStateChangedKey) return null;
  const revision = extensions['statusRevision'];

  return { revision: typeof revision === 'string' ? revision : null };
}

/** ✎ Аудит BL-1: ключ відмови затвердження/відхилення аркуша, що змінився після відкриття. */
const ApprovalStateChangedKey = 'err.ECR-DOC-0409.approvalStateChanged';

/** ✎ D-6: відмова «стан змінився» (`409`) — стани місяців на екрані застаріли. */
function isConflict(error: unknown): boolean {
  return error instanceof EcrApiError && error.problem.status === 409;
}

/** Вибір місяця: явний вибір → місяць із посилання → найраніший; жоден не підходить — `null` (дії немає). */
function chooseMonth(options: readonly number[], picked: number | null, preferred: number | null): number | null {
  if (picked !== null && options.includes(picked)) return picked;
  if (preferred !== null && options.includes(preferred)) return preferred;

  return options[0] ?? null;
}

/** ✎ D-6: підпис рішення з місяцем — «Approve: April 2026»; без місяця (не річна розкладка) — як було. */
export function decisionLabel(action: 'approve' | 'reject' | 'reopen' | 'recall', periodKey: number | null): string {
  if (periodKey === null) {
    return action === 'approve'
      ? t('workflow.approve')
      : action === 'reject'
        ? t('workflow.reject')
        : action === 'reopen'
          ? t('workflow.reopen')
          : t('workflow.recall');
  }

  const period = periodLabel(periodKey);

  return action === 'approve'
    ? t('workflow.approvePeriod', { period })
    : action === 'reject'
      ? t('workflow.rejectPeriod', { period })
      : action === 'reopen'
        ? t('workflow.reopenPeriod', { period })
        : t('workflow.recallPeriod', { period });
}

/** Дія, що виконується одразу (з очікуванням збереження набраного). */
export interface RunnableSheetAction {
  readonly loading: boolean;
  readonly run: () => void;
}

/**
 * Що дозволено над аркушем і як це запустити — без розкладки кнопок.
 *
 * ✎ UI-14 (макет `docs/design/hybrid/screen-document.js`, `renderActions`):
 * сторінка документа розкладає ті самі дії інакше — одна головна дія, ≤ 2
 * другорядні, решта в меню «More» (KIT §1 п.2). Правила показу (стан, право,
 * грант, симуляція, `F-18`, A2-08) лишаються ТУТ і не дублюються: `null` —
 * дії немає, і розкладка її не малює. `dialogs` монтуються поза меню: меню
 * розмонтовує вміст, щойно закривається.
 */
export interface SheetActionsModel {
  /** `blockedReason` - чому перерахунок зараз неможливий (поданий сусідній аркуш); `null` - можна. */
  readonly recalculate:
    | (RunnableSheetAction & {
        readonly running: boolean;
        readonly blockedReason: string | null;
        /** «Full recalculation» (`full: true`): лише з правом `Calculation.Recalculate` і для річного документа; інакше `null`. */
        readonly runFull: (() => void) | null;
        /**
         * ✎ b29 (P-1202-RECALC-FULL-DOC): «Recalculate whole document» — `sheetDefId: null`, усі аркуші в порядку залежностей
         * (для річного документа — усі відкриті місяці року). Лише з правом `Calculation.Recalculate`; інакше `null`.
         */
        readonly runWholeDocument: (() => void) | null;
        /** «Queued: position N …» — лише коли сервер віддав позицію в черзі; інакше `null`. */
        readonly queueText: string | null;
        /** ✎ DOCUX L4: власна задача цього екрана в черзі (ще не почалась). */
        readonly queued: boolean;
        /** ✎ DOCUX L4: власна задача цього екрана впала — чип «Recalculation failed · Retry» до наступного запуску. */
        readonly failed: { readonly errorCode: string | null; readonly correlationId: string | null } | null;
      })
    | null;
  /**
   * ✎ D-441: `periodKey` — період, який подасть кнопка; `options` — неподані відкриті періоди для вибору.
   * ✎ D-441 «миготіння скелета»: `checking` — аркуш чи період щойно змінився, а на руках лише відповідь
   * ПОПЕРЕДНЬОГО ключа (`isPlaceholderData`). Кнопка лишається на місці (та сама ширина — «More» не рухається), але
   * `run` і `pick` нічого не роблять: ціль чужого аркуша/періоду не подається.
   */
  readonly submit:
    | (RunnableSheetAction & {
        readonly periodKey: number;
        readonly nextPeriodKey: number | null;
        /** ✎ fx-doc-workflow-ux (коорд. 07.12): найраніший неподаний період РАНІШЕ за той, що подасть кнопка; 
ull — раніших немає. */
        readonly earlierPeriodKey: number | null;
        readonly options: readonly number[];
        readonly pick: (periodKey: number) => void;
        readonly checking: boolean;
        /**
         * ✎ D-6 (п. 11): чому подання цього періоду сервер зараз відхилить — місяць документа-джерела HSE400 не
         * затверджено (`submission-target.periods[].unapprovedSourcePeriodKey`, те саме правило, що ворота подання);
         * кнопка недоступна, `run` нічого не робить. `null` — перешкоди немає. Помилки формул сюди не входять.
         */
        readonly blockedReason: string | null;
        /**
         * ✎ doc-head-a2 (макет A″, вада 2): КОРОТКА причина поруч із кнопкою («Wait: recalculating 3 of 12») — та сама
         * перешкода, що `blockedReason`, словами для рядка дій; `null` — перешкоди немає.
         */
        readonly waitText: string | null;
      })
    | null;
  /**
   * ✎ D-441 CLS: форма рядка дій ще невідома — перша відповідь `submission-target` у дорозі, а людина МОЖЕ подавати
   * (місце «Подати» з'явиться). Без права подання (симуляція, грант нижче `Write`, архівний проєкт) — `false`
   * одразу: «Подати» не буде за будь-якої відповіді, і скелет лише миготів би.
   */
  readonly submitPending: boolean;
  /**
   * ✎ D-6 (п. 5): річна розкладка, перша відповідь зі станами й правами місяців ще в дорозі — дій рішення ще немає
   * (не вгадуємо місяць за якорем), рядок тримає скелет.
   */
  readonly decisionPending: boolean;
  /**
   * ✎ D-6: `periodKey` — місяць, який вирішить кнопка (річна розкладка: найраніший, над яким ця людина МОЖЕ вирішувати,
   * або обраний у ▾ / позначкою колонки / з посилання черги); `null` — період сторінки, підпис без місяця. `options` —
   * місяці, над якими людина може цю дію, `pick` — вибір.
   */
  readonly approve:
    | (DecisionPeriod & {
        readonly loading: boolean;
        readonly ask: () => void;
        /**
         * ✎ D-6 (борг координатора): чому затвердження цілі сервер зараз відхилить — місяць документа-джерела HSE400 не
         * затверджено (`submission-target`: `monthColumns[]` / `periods[].unapprovedSourcePeriodKey`, те саме правило,
         * що ворота затвердження на будь-якому кроці); кнопка недоступна, `ask` нічого не робить. «Reject» — доступна.
         */
        readonly blockedReason: string | null;
        /** ✎ doc-head-a2: коротка причина для рядка дій (див. `submit.waitText`). */
        readonly waitText: string | null;
      })
    | null;
  readonly reject: { readonly ask: () => void; readonly periodKey: number | null } | null;
  readonly reopen: (DecisionPeriod & { readonly ask: () => void }) | null;
  /**
   * ✎ D-6 (п. 4): відкликання — окремо від цілі «Approve»: по пункту на кожен місяць, який ця людина може відкликати
   * (річна розкладка, «Recall: <місяць>»); поза нею — один пункт без місяця (`periodKey: null`). Порожньо — нічого.
   */
  readonly recall: readonly { readonly ask: () => void; readonly periodKey: number | null }[];
  /**
   * ✎ LIVE-STATUS: стан аркуша на екрані застарів (чужий перехід, новий стан у дорозі) — дії процесу лишаються
   * на місці, але недоступні (`aria-disabled`), і їхні `run`/`ask` нічого не роблять.
   */
  readonly stale: boolean;
  /**
   * ✎ D-6: місяць, про який говорить банер стану річної розкладки: ціль «Approve» (людина вирішує), інакше ціль «Return
   * for edits», інакше найраніший поданий, інакше найраніший затверджений. `canDecide` — ця людина вирішує цей місяць
   * (крок для ролі в банері). `null` — поданих/затверджених місяців немає або вони ще невідомі.
   */
  readonly monthBanner: { readonly periodKey: number; readonly state: DecisionKind; readonly canDecide: boolean } | null;
  /** ✎ submitted-months AC-2: стан КОЖНОГО місяця річного аркуша (`submission-target.monthColumns`); порожньо — не «рік» чи ще невідомо. */
  readonly monthStates: readonly { readonly periodKey: number; readonly status: string }[];
  /**
   * ✎ doc-head-a2 (макет A″, вада 4): останнє УСПІШНЕ затвердження з цієї вкладки — місяць (річна розкладка; інакше період
   * сторінки) і лічильник (кожне нове — нове значення); шапка відкриває наступний місяць, що чекає, і каже підсумок.
   */
  readonly lastApproved: { readonly periodKey: number; readonly seq: number } | null;
  readonly dialogs: JSX.Element;
}

/**
 * ⛔ N3-01: адреса дії - `аркуш × період`, ЗНЯТА В МИТЬ КЛІКУ. Кнопка спершу чекає збереження набраного
 * (`settleAndFlushEdits`, до 3 с), і якщо за цей час перемкнути вкладку, опції мутації вже від ІНШОГО
 * аркуша: подавалося б не те, що оператор бачив під курсором, і права на нього не перевірялися б заново.
 * Тож адреса їде ЗМІННОЮ мутації, а не береться з пропів під час виконання. `sheetName` - лише для тосту
 * відмови (він називає аркуш, над яким дія).
 */
type SheetAddress = { readonly sheetDefId: number; readonly periodKey: number };
type ActionTarget = SheetAddress & { readonly sheetName: string | null; readonly sheetCopyId: number | null };

/** Поле `sheetCopyId` запиту: лише для копії — оригінал його не шле (контракт: без нього — оригінал). */
function copyPart(sheetCopyId: number | null): { sheetCopyId?: number } {
  return sheetCopyId === null ? {} : { sheetCopyId };
}

/** Поле `confirmedImpact` запиту: лише коли воно є — інакше тіло запиту таке, як було до B80 N5. */
function impactPart(confirmed: ConfirmedImpact | undefined): {
  confirmedImpact?: { hash: string | null; reason: string | null; recalculateApproved: boolean };
} {
  return confirmed === undefined
    ? {}
    : {
        confirmedImpact: {
          hash: confirmed.hash,
          reason: confirmed.reason,
          recalculateApproved: confirmed.recalculateApproved ?? false,
        },
      };
}

/**
 * ✎ Аудит BL-1: поле `expectedStatusRevision` — ревізія стану, яку бачив погоджувач; невідома (немає живого опитування
 * цього аркуша × місяця) — поля немає, і сервер не порівнює.
 */
function revisionPart(revision: string | null): { expectedStatusRevision?: string } {
  return revision === null ? {} : { expectedStatusRevision: revision };
}

/** B80 N5: вплив, що чекає рішення людини (діалог впливу); `proceed` виконує саму дію з підтвердженням. */
interface ImpactAsk {
  readonly action: SourceImpactAction;
  readonly impact: SourceImpact;
  readonly proceed: (confirmed: ConfirmedImpact) => Promise<unknown>;
}

export function useSheetActions({
  documentId,
  sheetDefId,
  sheetCopyId = null,
  periodKey,
  state,
  sheetName = null,
  sheetCode = null,
  lock = null,
  yearLayout = false,
  decideMonth = null,
  onDecideConsumed,
}: SheetActionsProps): SheetActionsModel {
  const queryClient = useQueryClient();
  const session = useSession();

  // Знімок адреси цього рендеру: те, що оператор бачить у мить кліку (N3-01).
  const here: ActionTarget = { sheetDefId, periodKey, sheetName, sheetCopyId };

  // Яка дія чекає на причину; `null` — діалог закритий.
  // ✎ UAT-p3 №1: «Submit: <місяць>» теж питає (як Approve / Return) — ціль може бути не тим місяцем, що на екрані.
  const [asking, setAsking] = useState<'submit' | 'approve' | 'reject' | 'reopen' | 'recall' | null>(null);
  const closeSubmitConfirm = (): void => setAsking((now) => (now === 'submit' ? null : now));
  // Місяць у тексті підтвердження — стан, а не `askedAt` (ref у рендері не читаємо).
  const [askedPeriod, setAskedPeriod] = useState<number>(periodKey);

  // ⚠ Адреса, для якої відкрито діалог: підтвердження діє на аркуш, що питали, а не на той, що відкритий
  // на мить підтвердження (вкладку можна перемкнути й під діалогом - історія браузера, гарячі клавіші).
  const askedAt = useRef<ActionTarget>(here);

  // ✎ B80 N5 (D-554): вплив дії на залежні документи — діалог, що чекає підтвердження; `null` — немає.
  const [impactAsk, setImpactAsk] = useState<ImpactAsk | null>(null);
  // Іде запит впливу: діалог дії лишається зайнятим, щоб подвійний клік не пустив дію двічі.
  const [impactChecking, setImpactChecking] = useState(false);
  // ✎ doc-head-a2 (вада 4): останнє успішне затвердження — шапка відкриває наступний місяць, що чекає.
  const [lastApproved, setLastApproved] = useState<{ readonly periodKey: number; readonly seq: number } | null>(null);

  const ask = (action: 'approve' | 'reject' | 'reopen' | 'recall', targetPeriod: number): void => {
    // ✎ D-6: адреса — ЦІЛЬОВИЙ місяць рішення, знятий у мить кліку (N3-01); поза річною розкладкою це `periodKey` сторінки.
    const at = { ...here, periodKey: targetPeriod };
    askedAt.current = at;
    setAskedPeriod(at.periodKey);
    setAsking(action);
  };

  /**
   * Перечитує стан документа після кожної зміни робочого процесу - ТОГО аркуша й періоду, над якими була дія.
   * ✎ LIVE-STATUS: перелік ключів — один (`refreshSheetWorkflow`), спільний із живим опитуванням чужих переходів.
   */
  const refresh = async (at: SheetAddress): Promise<void> => {
    // ✎ Аудит BL-1: власна дія зсунула ревізію стану — те, що бачив екран, знову скаже живе опитування.
    forgetApprovalRevision(documentId, at.sheetDefId, at.periodKey, sheetCopyId);
    await refreshSheetWorkflow(queryClient, documentId, at);
    // ✎ D-6: річна сторінка стоїть на якорі, а дія була над іншим місяцем — стан сторінки (резюме, кнопки) теж перечитати.
    if (yearLayout && at.periodKey !== periodKey) {
      await refreshSheetWorkflow(queryClient, documentId, { sheetDefId: at.sheetDefId, periodKey });
    }
  };

  /*
   * ✎ D-6 (п. 10): живе опитування стежить лише за якорем, а рішення річної сторінки — над іншими місяцями. Відмова
   * «стан змінився» (`409`: хтось устиг затвердити, відкликати, повернути) — перечитати стани й права місяців, щоб
   * кнопки й позначки стали правдивими; саму відмову людина бачить, як завжди.
   */
  const refreshMonthsOnConflict = (error: unknown): void => {
    if (isConflict(error)) void queryClient.invalidateQueries({ queryKey: ['submission-target', documentId] });
  };

  // ✎ LIVE-STATUS: хтось інший щойно змінив стан аркуша, і новий стан ще в дорозі — дія проти старого стану
  // недоступна (кнопки лишаються на місці з `aria-disabled`, клік нічого не шле).
  const statusStale = useStatusStale(documentId, periodKey);

  // ФВ-5.19: попередження, які сервер попросив підтвердити; `null` — діалог закритий.
  const [warnings, setWarnings] = useState<string[] | null>(null);
  // ⚠ Адреса подання, на яке сервер попросив підтвердити попередження: «Submit anyway» подає ЇЇ.
  const warnedAt = useRef<ActionTarget>(here);

  const submit = useMutation({
    mutationFn: ({
      sheetDefId: sheet,
      periodKey: period,
      sheetCopyId: copy,
      acknowledgeWarnings,
    }: ActionTarget & { acknowledgeWarnings: boolean }) =>
      apiFetch(`/api/v1/documents/${documentId}/submit`, {
        method: 'POST',
        body: JSON.stringify({
          sheetDefId: sheet,
          periodKey: period,
          ...copyPart(copy),
          acknowledgeWarnings,
        } satisfies SheetWorkflowRequest),
      }),
    onSuccess: async (_result, at) => {
      setWarnings(null);
      closeSubmitConfirm();
      withdrawNotice(SubmitWaitsRecalcNoticeId);
      await refresh(at);
      // ✎ D-441: попередження «наступний — …» стоїть поруч із кнопкою ДО подання (`SubmitPeriodPicker`); після
      // нього кнопка сама переходить на наступний період.
      showDone(t('document.submitted'));
    },
    // ⚠ Причина показується як є: Submit при осиротілих рядках
    // (`ECR-SUB-4221`) — це не «помилка сервера», а перелік того, що треба
    // виправити. Виняток — «попередження без підтвердження» (ФВ-5.19): це
    // питання, а не відмова, тож замість тосту — діалог із переліком.
    onError: (error, at) => {
      closeSubmitConfirm();
      // ✎ submitted-months AC-3: інше вікно подало цей місяць раніше — зрозуміле слово замість «лише чернетку…», а стани
      // (ціль подання, резюме, зрізи) перечитуються самі, без F5.
      if (isSubmitWrongState(error)) {
        setWarnings(null);
        showWarning(t('workflow.submitAlreadySubmitted'));
        void refresh(at);
        return;
      }
      // ✎ DOCUX L9 (Q6): сервер відмовив через порожні обов'язкові входи — не тост, а перехід до першої комірки з поясненням
      // (переліки таблиць перечитуються: сервер знає й рядки, яких людина не правила, і таблиці, яких ще не відкрито).
      // ✎ DOCUX (RC b18): правки щойно збережено, тихий перерахунок ще йде — не тупик і не тост помилки: рядок повідомлень
      // каже, що подання чекає перерахунку (чип показує стан), і дає «Submit again».
      if (isOwnRecalculationPending(error)) {
        void queryClient.invalidateQueries({ queryKey: calcStatusKey(documentId, at.periodKey) });
        showSubmitWaitsRecalc(() => void settled.run(() => submit.mutateAsync({ ...at, acknowledgeWarnings: false })));
        return;
      }
      if (isRequiredInputsRefusal(error)) {
        void refreshAllRequiredInputs(queryClient, documentId).then(() =>
          window.setTimeout(() => {
            if (!guardSubmitNeedsInput(yearLayout ? at.periodKey : null)) showSheetError(error, at.sheetName);
          }, 0),
        );
        return;
      }
      const pending = warningsToConfirm(error);
      if (pending === null) {
        setWarnings(null);
        showSheetError(error, at.sheetName);
        return;
      }
      warnedAt.current = at;
      setWarnings(pending);
    },
  });

  const decide = useMutation({
    mutationFn: (
      verdict: ActionTarget & { approved: boolean; reason: string | null; confirmedImpact?: ConfirmedImpact | undefined },
    ) =>
      apiFetch(`/api/v1/documents/${documentId}/approve`, {
        method: 'POST',
        body: JSON.stringify({
          sheetDefId: verdict.sheetDefId,
          periodKey: verdict.periodKey,
          ...copyPart(verdict.sheetCopyId),
          approved: verdict.approved,
          reason: verdict.reason,
          ...impactPart(verdict.confirmedImpact),
          ...revisionPart(seenApprovalRevision(documentId, verdict.sheetDefId, verdict.periodKey, verdict.sheetCopyId)),
        } satisfies ApproveSheetRequest),
      }),
    onSuccess: async (_result, verdict) => {
      await refresh(verdict);
      setAsking(null);
      setImpactAsk(null);
      showDone(verdict.approved ? t('workflow.approved') : t('workflow.rejected'));
      if (verdict.approved) setLastApproved((before) => ({ periodKey: verdict.periodKey, seq: (before?.seq ?? 0) + 1 }));
    },
    // ✎ B80 N5: відмова через вплив на залежні (сервер вимагає підтвердження чи забороняє) — діалог впливу за відмовою.
    onError: (error, verdict) => {
      refreshMonthsOnConflict(error);
      // ✎ Аудит BL-1: аркуш змінився, відколи погоджувач його відкрив (відкликано й подано знову, інший крок…) — рішення
      // не прийнято; діалог закривається, стан і дані аркуша перечитуються, і лише тоді екран знову «бачить» нову ревізію.
      const changed = changedSinceOpened(error);
      if (changed !== null) {
        setAsking(null);
        setImpactAsk(null);
        showWarning(t('workflow.approvalStateChanged'));
        void refresh(verdict).then(() => {
          if (changed.revision !== null) {
            acknowledgeApprovalRevision(documentId, verdict.sheetDefId, verdict.periodKey, verdict.sheetCopyId, changed.revision);
          }
        });
        return;
      }
      if (verdict.approved && impactRefusal(error) !== null) {
        void askImpactAfterRefusal('approve', verdict, error, (confirmed) =>
          decide.mutateAsync({ ...verdict, confirmedImpact: confirmed }),
        );
        return;
      }
      showSheetError(error, verdict.sheetName);
    },
  });

  const reopen = useMutation({
    mutationFn: ({
      sheetDefId: sheet,
      periodKey: period,
      sheetCopyId: copy,
      reason,
      confirmedImpact,
    }: ActionTarget & { reason: string; confirmedImpact?: ConfirmedImpact | undefined }) =>
      apiFetch(`/api/v1/documents/${documentId}/reopen`, {
        method: 'POST',
        body: JSON.stringify({
          sheetDefId: sheet,
          periodKey: period,
          ...copyPart(copy),
          reason,
          ...impactPart(confirmedImpact),
        } satisfies ReopenDocumentRequest),
      }),
    onSuccess: async (_result, at) => {
      await refresh(at);
      setAsking(null);
      setImpactAsk(null);
      showDone(t('workflow.reopened'));
    },
    // ⚠ Найчастіша відмова тут — `ECR-PRD-4223`: період закрито, і спершу
    // треба відкрити період, а це інше право (`D-67`). Текст веде саме туди.
    // ✎ B80 N5: відмова через вплив на залежні — діалог впливу за відмовою.
    onError: (error, at) => {
      refreshMonthsOnConflict(error);
      if (impactRefusal(error) !== null) {
        void askImpactAfterRefusal('reopen', at, error, (confirmed) =>
          reopen.mutateAsync({ ...at, confirmedImpact: confirmed }),
        );
        return;
      }
      showSheetError(error, at.sheetName);
    },
  });

  /**
   * ✎ B80 N5 (D-554): ПЕРЕД дією, що змінює джерело залежних документів (остаточне затвердження, повернення із
   * затвердженого), питає вплив. Вплив не потрібен — дія йде одразу; потрібен — відкривається діалог впливу, і дію
   * виконує його підтвердження (з відбитком, який людина бачила, і причиною за політикою зв'язки).
   *
   * ⚠ Збій запиту впливу дію не блокує: сервер однаково вимагає підтвердження (`409`), і діалог відкриється за відмовою.
   */
  async function guardImpact(
    action: SourceImpactAction,
    at: ActionTarget,
    proceed: (confirmed: ConfirmedImpact | undefined) => Promise<unknown>,
  ): Promise<unknown> {
    setImpactChecking(true);
    let impact: SourceImpact | null;
    try {
      impact = await fetchSourceImpact(documentId, at, action);
    } finally {
      setImpactChecking(false);
    }
    // ✎ Рішення 19.11: через UI діалог впливу ЗАВЖДИ, коли є хоч один залежний (сервер вимагає підтвердження лише за політикою).
    if (impact === null || impact.dependentCount === 0) return proceed(undefined);

    setAsking(null);
    setImpactAsk({ action, impact, proceed: (confirmed) => proceed(confirmed) });
    return undefined;
  }

  /** Діалог впливу ЗА відмовою сервера (підтвердження застаріло чи його не було); вплив зник — звичайна відмова. */
  async function askImpactAfterRefusal(
    action: SourceImpactAction,
    at: ActionTarget,
    error: unknown,
    proceed: (confirmed: ConfirmedImpact) => Promise<unknown>,
  ): Promise<void> {
    const impact = await fetchSourceImpact(documentId, at, action);
    if (impact === null || impact.dependentCount === 0) {
      showSheetError(error, at.sheetName);
      return;
    }

    setAsking(null);
    setImpactAsk({ action, impact, proceed });
  }

  /*
   * ✎ D-6: цільовий місяць рішень на річній сторінці. Сторінка стоїть на якорі (січень), а подано може бути квітень.
   * Стани місяців І ПРАВА ЦІЄЇ ЛЮДИНИ над кожним (затвердити/відхилити, відкликати, повернути) — `monthColumns`
   * відповіді `submission-target` (той самий запит, що й у подання; один ключ): право в річному аркуші своє на кожен
   * місяць (крок маршруту, автор подання), тож ціль, ▾ і позначки колонок — лише з місяців, над якими людина МОЖЕ діяти.
   * Ціль за замовчуванням — найраніший такий місяць; далі вибір ▾ / позначкою колонки / місяць із посилання черги.
   *
   * ⛔ Поки відповіді немає (перша чи підставна — чужого аркуша, `keepPreviousData`) — дій рішення НЕМАЄ: «Approve» за
   * якорем вирішив би не той місяць. Збій запиту чи відповідь без місяців — стара поведінка за якірним станом.
   */
  const submissionTarget = useSubmissionTarget(
    documentId,
    sheetDefId,
    periodKey,
    sheetCopyId,
    yearLayout ? YearMonthsPollMs : false,
  );
  const yearPending =
    yearLayout && !submissionTarget.isError && (submissionTarget.isLoading || submissionTarget.isPlaceholderData);
  const months = yearLayout && !yearPending ? monthStatesOf(submissionTarget.data) : [];
  const monthly = months.length > 0;
  // Якірний режим: звичайний документ, або річний, чиї місяці невідомі (збій, відповідь без місяців).
  const anchorMode = !yearPending && !monthly;
  // Вибір людини (▾ чи позначка стану в заголовку колонки) — у спільному сховищі: сітка живе в іншій гілці дерева.
  const picks = useDecisionPicks(documentId, sheetDefId);
  const decideOptions = months.filter((m) => m.status === 'Submitted' && m.canDecide).map((m) => m.periodKey);
  const reopenOptions = months.filter((m) => m.status === 'Approved' && m.canReturn).map((m) => m.periodKey);
  const recallMonths = months.filter((m) => m.status === 'Submitted' && m.canRecall).map((m) => m.periodKey);
  const decideMonthKey = monthly ? chooseMonth(decideOptions, picks.decide, decideMonth) : null;
  const reopenMonthKey = monthly ? chooseMonth(reopenOptions, picks.reopen, null) : null;

  /*
   * ✎ D-6 (п. 9): `?decide` діє один раз — щойно місяці відомі, він стає вибором людини (якщо цей місяць вона може
   * вирішувати) і зникає з адреси; зміна аркуша теж прибирає його. Звичайний документ параметра не вживає — теж прибрати.
   */
  const decideConsumed = useRef(onDecideConsumed);
  decideConsumed.current = onDecideConsumed;
  const decideKnown = monthly || (!yearLayout && queryClient.getQueryData(['document', documentId, periodKey]) !== undefined);
  useEffect(() => {
    if (decideMonth === null || !decideKnown) return;
    if (monthly && decideOptions.includes(decideMonth)) pickDecisionMonth(documentId, sheetDefId, decideMonth, 'Submitted');
    decideConsumed.current?.();
  }, [decideMonth, decideKnown]);
  const decideSheet = useRef(sheetDefId);
  const decidePending = useRef(decideMonth);
  decidePending.current = decideMonth;
  useEffect(() => {
    if (decideSheet.current === sheetDefId) return;
    decideSheet.current = sheetDefId;
    if (decidePending.current !== null) decideConsumed.current?.();
  }, [sheetDefId]);

  /*
   * `BE-31`: відкликання подання автором. ⛔ Чи показати пункт, вирішує СЕРВЕР: «автор подання» і «жоден крок не
   * підписано» з `/api/v1/me` і стану аркуша не виводяться. Якірний режим — `GET …/recall` (лише на поданому аркуші;
   * доки відповіді немає — пункту немає); річна розкладка — `canRecall` кожного місяця.
   */
  const recallAvailability = useRecallAvailability(
    documentId,
    sheetDefId,
    periodKey,
    anchorMode && isAllowed('recall', state),
    sheetCopyId,
  );
  const canRecall = anchorMode && isAllowed('recall', state) && recallAvailability.data?.canRecall === true;

  const recall = useMutation({
    mutationFn: ({ sheetDefId: sheet, periodKey: period, sheetCopyId: copy, reason }: ActionTarget & { reason: string }) =>
      apiFetch(`/api/v1/documents/${documentId}/recall`, {
        method: 'POST',
        body: JSON.stringify({ sheetDefId: sheet, periodKey: period, ...copyPart(copy), reason } satisfies RecallSheetRequest),
      }),
    onSuccess: async (_result, at) => {
      await refresh(at);
      setAsking(null);
      showDone(t('workflow.recalled'));
    },
    // ⚠ `409` тут — не збій: погоджувач устиг підписати крок, і текст каже саме це.
    onError: (error, at) => {
      refreshMonthsOnConflict(error);
      showSheetError(error, at.sheetName);
    },
  });

  /**
   * Перерахунок: постановка в чергу і **стеження за нею**.
   *
   * ⛔ Тут була одна нотифікація «поставлено в чергу як `4f2c…`» — і на цьому
   * все (директива №09 `W8` п.7). Перерахунок іде у фон, і зворотного зв'язку
   * не було жодного: оператор не дізнавався ні коли числа оновилися, ні що
   * задача впала. Він бачив GUID і не мав куди його ввести — той самий
   * дефект, який експорт уже пройшов (`ExportButton.tsx`), і виправлений тим
   * самим прийомом.
   *
   * ⚠ Сітка перечитується САМЕ на завершенні, а не на постановці в чергу:
   * оновити її одразу означало б показати старі числа під написом
   * «перераховано».
   *
   * ── Стан: задача РАЗОМ із адресою, для якої її поставили ───────────────
   *
   * ⛔ Аудит 2026-09-16 §10.6: тут жив самотній `recalcJobId`, а ефект
   * завершення (нижче) замикався на ПОТОЧНИХ пропах `documentId`/`periodKey` —
   * не на тих, що були активні при постановці в чергу. Компонент не
   * перемонтовується при перемиканні аркуша/періоду (`DocumentPage.tsx`
   * рендерить його без `key`), тож оператор, що на 202401 натиснув
   * «Перерахувати» й перейшов на 202402, отримував три тихі наслідки:
   * (1) кнопка на 202402 крутилася на задачі, якої там ніхто не ставив, і
   * повторний перерахунок цього періоду був недоступний; (2) тост
   * «перерахунок завершено» з'являвся над ЧУЖИМ періодом без жодної згадки,
   * якого він; (3) інвалідувався кеш `['document', id, 202402]` замість
   * `202401` — період, що справді перерахувався, лишався зі старими числами.
   *
   * ⚠ Стеження НЕ обривається при переході (це був би четвертий наслідок,
   * протилежний): задача триває, і її завершення однаково має оновити кеш
   * СВОГО періоду. Від поточного екрана залежить лише вигляд КНОПКИ.
   *
   * ⚠ Слот ОДИН, і це свідомо. Розблокована кнопка на іншому періоді дає
   * оператору поставити другий перерахунок, поки перший іде, — і тоді клієнт
   * перестає стежити за першим: його кеш оновиться не на завершенні, а
   * звичайним `staleTime` (30 с, `App.tsx`) при повторному заході. Ціна
   * несумірна з попередньою поведінкою, де кнопка була заблокована на ВСІХ
   * періодах і другий перерахунок був недосяжний узагалі; черга задач на
   * клієнті — окрема задача, не ця.
   */
  const [recalc, setRecalc] = useState<{
    jobId: string;
    documentId: number;
    sheetDefId: number;
    periodKey: number;
  } | null>(null);

  const recalcJobId = recalc?.jobId ?? null;

  const recalculate = useMutation({
    mutationFn: ({ full, ...at }: ActionTarget & { readonly full?: boolean }) =>
      // ⛔ Q-331: `sheetDefId` тепер справді звужує перерахунок до ЦЬОГО
      // аркуша (директива паритету зі старою системою, прогалина 2) — до
      // цього пакета кнопка передавала лише `periodKey`, і сервер
      // перераховував увесь документ незалежно від того, з якого аркуша її
      // натиснули.
      apiFetch<RecalcRequestOutcome>(`/api/v1/documents/${documentId}/recalculate`, {
        method: 'POST',
        body: JSON.stringify({
          periodKey: at.periodKey,
          sheetDefId: at.sheetDefId,
          full: full === true,
        } satisfies RecalculateDocumentRequest),
      }),
    onSuccess: (outcome, at) => {
      // ✎ UAT-recalc-ux: аркуш затверджено — рахувати нічого; не помилка, а пояснення (затверджене не змінюється).
      if (outcome.jobId === null || outcome.jobId === undefined) {
        showDone(t('recalc.nothingToRecalculate'));
        return;
      }

      const job = { jobId: outcome.jobId };
      // ⚠ Адреса фіксується САМЕ ТУТ — у мить, коли задача стала в чергу, — і
      // далі не змінюється, хай оператор ходить по періодах скільки хоче.
      setRecalc({ jobId: job.jobId, documentId, sheetDefId: at.sheetDefId, periodKey: at.periodKey });
      // ⛔ B46(2): у ТОСТІ ідентифікатора задачі немає зовсім (сирий `Recalculation-doc96-…` бачила людина);
      // `jobId` у стані — і, отже, в запиті опитування нижче — не змінюється.
      showSheetRecalcQueued(job.jobId, can(session.data, 'System.ViewHealth'));
    },
    onError: (error, at) => showSheetError(error, at.sheetName),
  });

  /**
   * ✎ b29 (P-1202-RECALC-FULL-DOC): «Recalculate whole document» — `sheetDefId: null`: сервер ставить ОДНУ задачу на весь
   * документ, яка рахує всі незатверджені аркуші в порядку графа залежностей (формули — порядок публікації шаблону через
   * аркуші, методології — пачки за читанням результатів), а не по аркушах за Id. Річний документ — `full: true` (усі
   * відкриті місяці року). Затверджені аркуші сервер пропускає й повертає переліком — його показує `RecalcSkippedList`.
   */
  const [wholeOutcome, setWholeOutcome] = useState<RecalcRequestOutcome | null>(null);
  const recalculateWhole = useMutation({
    mutationFn: (at: ActionTarget) =>
      apiFetch<RecalcRequestOutcome>(`/api/v1/documents/${documentId}/recalculate`, {
        method: 'POST',
        body: JSON.stringify({
          periodKey: at.periodKey,
          sheetDefId: null,
          full: yearLayout,
        } satisfies RecalculateDocumentRequest),
      }),
    onSuccess: (outcome, at) => {
      if (outcome.jobId === null || outcome.jobId === undefined) {
        setWholeOutcome({ ...outcome, nothingToRecalculate: true });
        showDone(t('recalc.nothingToRecalculate'));
        return;
      }

      setRecalc({ jobId: outcome.jobId, documentId, sheetDefId: at.sheetDefId, periodKey: at.periodKey });
      showSheetRecalcQueued(outcome.jobId, can(session.data, 'System.ViewHealth'));
      if ((outcome.skipped?.length ?? 0) > 0) setWholeOutcome(outcome);
    },
    onError: (error, at) => showSheetError(error, at.sheetName),
  });

  /**
   * ⛔ Захист від подвійного кліку — СИНХРОННИЙ, не через `isPending`.
   * Mantine `Button` вимикається лише разом із `loading`, а той оновлюється
   * лише на НАСТУПНОМУ рендері React — швидкий подвійний клік встигає
   * викликати `mutate()` двічі ДО першого перерендеру.
   *
   * ✎ AN-28 P2-2: раніше так був захищений лише Recalculate (`recalculateInFlight`);
   * Submit/Approve/Reject після L8-01 мали ще й вікно збереження набраного, у
   * якому кнопка не показувала зайнятості. Тепер усі дії аркуша — один
   * single-flight на весь шлях «зберегти -> дія -> відповідь».
   */
  const narrow = useNarrowScreen();
  const settled = useSettledAction(
    submit.isPending || decide.isPending || recalculate.isPending || recalculateWhole.isPending,
  );

  /*
   * ✎ B80 N5 (D-554, рішення людини 19.11): ПЕРША правка аркуша-джерела за сесію показує, хто з залежних буде перерахований,
   * а хто ні (затверджені пропускаються). Не блокує правку й збереження — лише відомості; «не питати до кінця сесії для
   * цього аркуша» — у самому діалозі. Адміністратор з правом `Calculation.RecalculateApprovedDependents` може відмітити
   * «й затверджені» — тоді перерахунок затверджених іде ПІСЛЯ збереження правок (явний запит із причиною, усе в журналі).
   */
  const pendingCount = usePendingCount();
  const previousPending = useRef(0);
  // ✎ D-5: вплив питається за МІСЯЦЬ(і) справжніх правок (місяць = колонка правки, `editedPeriods`), а не за якірний період
  // сторінки: річний шаблон показує місяці колонками, і сторінка завжди стоїть на січні (зріз правок теж якірний). Місяць питається раз за життя екрана.
  const checkedEditPeriods = useRef(new Set<number>());
  const editCheckRunning = useRef(false);
  const [editNoticeState, setEditNotice] = useState<{ impact: SourceImpact; periodKey: number; months: number[] | undefined } | null>(null);
  const editNotice = editNoticeState?.impact ?? null;
  const approvedRecalcRequest = useRef<{ hash: string; reason: string; sheetDefId: number; periodKey: number; months: number[] | undefined } | null>(null);

  const runApprovedRecalc = (request: { hash: string; reason: string; sheetDefId: number; periodKey: number; months: number[] | undefined }): void => {
    approvedRecalcRequest.current = null;
    recalculateApprovedDependents(documentId, request, request.hash, request.reason).then(
      (result) => showDone(t('sourceImpact.approved.queued', { queued: result.queued })),
      (error: unknown) => showApiError(error),
    );
  };

  useEffect(() => {
    const was = previousPending.current;
    previousPending.current = pendingCount;

    // Правка є (нове значення в зрізі): питаємо вплив для кожного ще не питаного місяця правок, один раз на аркуш за життя
    // екрана; показуємо перший місяць із залежними. Послідовно, щоб не завалити сервер і не відкрити кілька діалогів.
    if (pendingCount > 0 && sheetCopyId === null && editNoticeState === null && !editCheckRunning.current && !isEditNoticeSuppressed(documentId, sheetDefId)) {
      const nextPeriod = (): number | undefined => {
        const target = queryClient.getQueryData<SubmissionTarget>(submissionTargetKey(documentId, sheetDefId, periodKey, sheetCopyId));
        const edited = editedPeriods(pendingSlices(), Array.isArray(target?.monthColumns) ? target.monthColumns : undefined);
        // Без зрізів (не має бути при pendingCount > 0) — період сторінки, як було до D-5.
        return (edited.length > 0 ? edited : [periodKey]).find((p) => !checkedEditPeriods.current.has(p));
      };
      // ✎ Місяці правки (річний HSE400: місяць — колонка): сервер покаже ті місяці споживачів, які порахує каскад (D-572).
      const monthsOfEdits = (): number[] | undefined => {
        const target = queryClient.getQueryData<SubmissionTarget>(submissionTargetKey(documentId, sheetDefId, periodKey, sheetCopyId));
        return editedMonths(pendingSlices(), target?.monthColumnCodes);
      };
      if (nextPeriod() !== undefined) {
        editCheckRunning.current = true;
        void (async () => {
          try {
            for (let p = nextPeriod(); p !== undefined; p = nextPeriod()) {
              checkedEditPeriods.current.add(p);
              if (isEditNoticeSuppressed(documentId, sheetDefId)) break;
              const months = monthsOfEdits();
              const impact = await fetchSourceImpact(documentId, { sheetDefId, periodKey: p, sheetCopyId, months }, 'edit');
              if (impact !== null && impact.dependentCount > 0) {
                setEditNotice({ impact, periodKey: p, months });
                break;
              }
            }
          } finally {
            editCheckRunning.current = false;
          }
        })();
      }
    }

    // Правки збережено (є що → нічого): виконуємо відкладений перерахунок затверджених.
    if (was > 0 && pendingCount === 0 && approvedRecalcRequest.current !== null) {
      runApprovedRecalc(approvedRecalcRequest.current);
    }
  }, [pendingCount]);
  // ✎ UI-14: дії стали моделлю для панелі документа — спінер за порогом
  // `ФВ-14.26`, а не з першого кадру (храповик `pendingSpinner.ratchet`).
  const submitLoading = usePendingLoading(submit.isPending);
  const decideLoading = usePendingLoading(decide.isPending);
  const recalculateLoading = usePendingLoading(recalculate.isPending || recalculateWhole.isPending);

  const recalcJob = useQuery({
    queryKey: ['job', recalcJobId],
    queryFn: () => apiFetch<JobStatus>(`/api/v1/jobs/${encodeURIComponent(recalcJobId ?? '')}`),
    enabled: recalcJobId !== null,

    // ⚠ Правило опитування — у чистому модулі `jobFollow.ts`: саме його не
    // було, і саме його треба перевіряти окремо від компонента.
    // PERF-08: «Queued» back-off 2→4→8→15 с, «Running» ~1.5 с, ±20 %.
    refetchInterval: (query) => jobRefetchInterval(query),

    // ⚠ `retry: false` і мовчазна зупинка на відмові: `GET /jobs/{id}` вимагає
    // окремого права (`System.ViewHealth`, `Q-156`), і оператор без нього має
    // лишитися з поставленою задачею, а не з червоним сповіщенням про право,
    // якого він не просив.
    retry: false,
  });

  /*
   * ⛔ Стан задачі, якого НЕ ВДАЛОСЯ прочитати, — це не «ще виконується».
   * `GET /jobs/{id}` вимагає окремого права (`System.ViewHealth`, `Q-156`), і
   * без нього кнопка крутилася б вічно: оператор бачив би «перераховується»
   * на задачі, стан якої йому просто не показують. Тому відмова читання
   * зупиняє стеження мовчки — задача поставлена, і про це вже сказано.
   */
  const outcome = recalcJobId === null
    ? null
    : outcomeOf(recalcJob.data?.state, recalcJob.isError, recalcJob.data?.effectiveState);

  // ⛔ §10.6: «виконується» — про ЦЕЙ екран, а не про будь-яку задачу в
  // пам'яті компонента. Кнопка на іншому аркуші/періоді мусить бути звичайною
  // й натискабельною: там нічого не поставлено, і заборонити його перерахунок
  // означало б показати заблоковану кнопку без жодної причини.
  const recalcIsHere =
    recalc !== null &&
    recalc.documentId === documentId &&
    recalc.sheetDefId === sheetDefId &&
    recalc.periodKey === periodKey;

  const recalcRunning = recalcIsHere && outcome === 'running';

  /*
   * ✎ debts-1216-perf: кінець задачі видно в `calc-status` (чип опитує його щосекунди, поки задача йде), а стан самої задачі —
   * з відкладанням PERF-08 (у черзі 2→4→8→15 с). Задача, що постояла в черзі кілька секунд і завершилась, показувала
   * «Recalculating…» ще до 15 с (живий замір: 12–14 с від кліку до «Calculated» на крихітному документі, POST — 0,3 с).
   * Тепер: свіжіший за останню відповідь задачі `calc-status` документа без цієї задачі серед активних — одразу перепитати
   * задачу (кінець видно за ≈ 1 с). Опитування задачі як таке не частішає.
   */
  const recalcJobAnsweredAt = recalcJob.dataUpdatedAt;
  useEffect(() => {
    if (recalc === null || outcome !== 'running' || recalcJobAnsweredAt === 0) return undefined;
    const { jobId, documentId: recalcDocumentId } = recalc;
    return queryClient.getQueryCache().subscribe((event) => {
      if (event.type !== 'updated' || event.action.type !== 'success') return;
      const { queryKey, state } = event.query;
      if (queryKey[0] !== 'document' || queryKey[1] !== recalcDocumentId || queryKey[3] !== 'calc-status') return;
      const status = state.data as { readonly activeJobs?: readonly { readonly jobId: string }[] } | undefined;
      if (!Array.isArray(status?.activeJobs) || state.dataUpdatedAt <= recalcJobAnsweredAt) return;
      if (status.activeJobs.some((job) => job.jobId === jobId)) return;
      void queryClient.refetchQueries({ queryKey: ['job', jobId], exact: true });
    });
  }, [recalc, outcome, recalcJobAnsweredAt, queryClient]);

  // ⛔ Про КІНЕЦЬ повідомляється рівно один раз на задачу: опитування триває
  // кілька тактів після завершення (React Query віддає ті самі дані з кешу), і
  // без цієї позначки оператор отримав би серію однакових сповіщень.
  const reported = useRef<string | null>(null);

  useEffect(() => {
    if (recalc === null || outcome === null || outcome === 'running') return;

    // Стан прочитати не вдалося — мовчимо: задача поставлена, і про це вже
    // сказано; повідомляти про право, якого оператор не просив, нема сенсу.
    if (outcome === 'unknown') return;
    if (reported.current === recalc.jobId) return;

    reported.current = recalc.jobId;

    if (outcome === 'succeeded') {
      // ⛔ §10.6: період — У ТЕКСТІ тосту. «Перерахунок завершено», показане
      // над іншим періодом (оператор перейшов, поки задача йшла), стверджує
      // неправду про те, на що людина дивиться. Нового рядка каталогу тут не
      // заводиться — каталог живе в сіді БД, поза цим пакетом, — тому період
      // дописується до наявного рядка тим самим `·`, яким уже підписано
      // діалоги (`UserAccessEditor.tsx`).
      // ✎ DOCUX L4 (ST-7): «figures are up to date» — лише коли картка після перечитування справді не застаріла
      // (правка під час прогону лишає результати застарілими — тоді про це каже чип, а не тост «актуально»).
      const doneText = `${t('workflow.recalcDone')} · ${String(recalc.periodKey)}`;
      const cardKey = ['document', recalc.documentId, recalc.periodKey] as const;
      void queryClient.invalidateQueries({ queryKey: cardKey }).then(() => {
        if (queryClient.getQueryData<{ resultsStale?: boolean | null }>(cardKey)?.resultsStale !== true) showDone(doneText);
      });

      // ⚠ Сітка перечитується САМЕ тут: оновити її на постановці в чергу
      // означало б показати старі числа під написом «перераховано».
      //
      // ⛔ І саме за ЗАХОПЛЕНОЮ адресою, а не за поточними пропами: інакше
      // оновлення дістається періоду, який не перераховували, а той, що
      // перерахувався, лишається зі старими числами назавжди (до перезаходу).
      //
      // ⛔ `CL-02`: і саме зрізи ЦЬОГО аркуша, а не збіг за префіксом
      // `['table-slice']` — під нього підпадав кожен змонтований зріз (до 91
      // на аркуші), і всі вони йшли одночасно найважчим запитом системи.
      // Зрізи поза аркушем позначаються застарілими без запиту.
      void invalidateSlices(queryClient, {
        documentId: recalc.documentId,
        periodKey: recalc.periodKey,
        sheetDefId: recalc.sheetDefId,
      });

      // Чіп «Needs recalculation (N)» у переліку документів читає зведення періоду.
      void queryClient.invalidateQueries({ queryKey: ['documents', 'summary'] });

      return;
    }

    // ⛔ Q-234: `error`, а не `message` — та сама плутанина полів, що й на
    // `PeriodsPage`/`ExportButton`. `Message` — останній прогрес
    // (`IJobProgress.ReportAsync`), на відмові він лишається тим, яким був
    // до неї; причину відмови несе `Error` (`FinishAsync`, `QuartzJobAdapter.cs`).
    // ⛔ `X-04`: тут ішов сирий `error` задачі — українське речення сервера чи
    // текст винятку SQL на англійському екрані. Людині — причина КОДОМ через
    // каталог (`JobFailure`: `err.<errorCode>`) і кореляція для підтримки.
    notifications.show({
      color: 'statusError',
      title: t('workflow.recalcFailed'),
      message: (
        <JobFailure
          state="Failed"
          errorCode={recalcJob.data?.errorCode}
          correlationId={recalcJob.data?.correlationId}
        />
      ),
    });
  }, [recalc, outcome, recalcJob.data?.errorCode, recalcJob.data?.correlationId, queryClient]);

  const me = session.data;

  /*
   * ⛔ F9 (`docs/build/UI-WALKTHROUGH.md`). До цього «Submit», «Approve» і
   * «Reject» показувалися ЛИШЕ за станом аркуша, тоді як сусідні
   * «Recalculate» і «Return for edits» — ще й за правом. Наслідок зі знімка
   * `07-document-open.png`: оператор із грантом `Write` на проєкт бачив синю
   * кнопку «Submit», а сервер на неї відповідає `ECR-ACCS-0403`
   * (`EditRules.CanSubmit`: поріг `GrantLevel.Submit`).
   *
   * ⚠ Проєкт береться з УЖЕ прочитаного кеша, а не новим запитом: `DocumentPage`
   * тримає `['document', id, periodKey]` (той самий ключ, що інвалідує `refresh`
   * вище) і рендерить цей компонент лише всередині власного `AsyncBoundary`,
   * тобто коли `DocumentSummary` вже є. Порожній кеш — це `null`, тобто
   * `None`, тобто кнопки немає: відмова закрита, а не відкрита.
   */
  const summary = queryClient.getQueryData<DocumentSummary>([
    'document',
    documentId,
    periodKey,
  ]);

  // ✎ P-1129-ACCESS: режим власника — роль у ЧУЖОМУ документі прав не дає (`myAccess` картки — рішення сервера).
  // ✎ P-1130-ADMIN-ALL: адміністратор документів (рішення картки) — Manage скрізь; звуження на аркуш його не знижує.
  const grant =
    summary?.administersAll === true
      ? 'Manage'
      : summary !== undefined && !roleGrantsApply(summary)
        ? 'None'
        : effectiveGrant(me, summary?.projectId ?? null, sheetDefId, summary?.actsAsDeputy === true);

  /**
   * ✎ B139 (B75): версія шаблону «без подання й затвердження» (`DocumentSummary.workflowMode = 'None'`) — подання,
   * затвердження, повернення й відкликання не показуються зовсім: сервер на них відповів би відмовою, а значення
   * звітність бачить одразу після збереження. Захист даних у такому шаблоні — блокування рядків, не стан аркуша.
   * ⚠ «Reopen» лишається за станом аркуша: документ, перенесений на таку версію з поданими аркушами, інакше не
   * мав би шляху назад у чернетку.
   */
  const workflowOff = summary?.workflowMode === 'None';

  /**
   * Чи пропустить сервер дію робочого процесу цієї людини.
   *
   * ⚠ Симуляція відмовляється ПЕРШОЮ — так само, як у сервера: `CanSubmit`,
   * `CanApprove` і `CanReopen` починаються з `profile.IsSimulation` →
   * `SimulationReadOnly`. Адміністратор, який дивиться чужими правами
   * (`ФВ-6.16a`), не пише від чужого імені.
   */
  /**
   * ✎ D-285 (варіант B′, рішення координатора): сервер дозволяє подання з
   * рівнем >= Submit АБО >= Write разом із проєктним правом `Document.Submit`.
   * Клієнт цього права НЕ перевіряє: `/me` віддає лише глобальні права, тож
   * для ролі з областю проєкту його не видно. Тому «Submit» активна вже з
   * рівня `Write`, а відмову без права дає СЕРВЕР (403 `submitDenied`,
   * `deny.InsufficientGrantLevel.Submit`) — її показує `showSheetError` (з назвою аркуша, A2-08).
   */
  const mayWorkflow = (action: 'submit' | 'approve' | 'reject'): boolean =>
    me !== undefined &&
    !me.isSimulation &&
    // ✎ P-1129-ACCESS: режим власника — затверджує власник чи суперкористувач, без порога Approve й маршруту; заборона
    // аркуша (Deny) сильніша й тут.
    (action !== 'submit' && summary?.documentAccessMode === 'OwnerScoped' && summary.administersAll !== true
      ? summary.canApproveSheets === true &&
        ![`Project:${String(summary.projectId)}`, `Sheet:${String(sheetDefId)}`].some((scope) => (me.denies ?? []).includes(scope))
      : meetsGrant(grant, action === 'submit' ? 'Write' : RequiredGrant[action]));

  // ⛔ `F-18`: архівний проєкт, закритий чи ще не відкритий період — подання й
  // перерахунок сервер однаково відхилить. Кнопка, яка гарантовано дасть
  // відмову, — це обіцянка, якої система не виконає; причину каже банер.
  const dataLocked = locksDataActions(lock);

  /*
   * ⛔ D-441 (AN-128): «Подати» подає НАЙРАНІШИЙ неподаний період у стані Open/Grace (рішення сервера,
   * `GET …/submission-target`), а не відкритий на екрані: у лютому з неподаним січнем кнопка подає січень.
   * Інший відкритий період оператор вибирає сам (`pick`). Доки відповіді немає — кнопки немає: інакше клік
   * до відповіді подав би відкритий період, тобто саме те, що D-441 скасовує. Збій запиту — стара поведінка
   * (відкритий на екрані період), щоб робочий процес не зупинявся через недоступну підказку.
   */
  // ⚠ Відповідь без переліку періодів (старіший сервер, проксі, порожнє тіло) — та сама невідомість, що й збій.
  const target = Array.isArray(submissionTarget.data?.periods) ? submissionTarget.data : undefined;
  const targetUnknown = submissionTarget.isError || (submissionTarget.isSuccess && target === undefined);
  const [picked, setPicked] = useState<{ readonly sheetDefId: number; readonly periodKey: number } | null>(null);
  const submittable = (target?.periods ?? [])
    .filter((period) => period.submittable)
    .map((period) => period.periodKey);
  const pickedHere = picked !== null && picked.sheetDefId === sheetDefId && submittable.includes(picked.periodKey)
    ? picked.periodKey
    : null;
  // ✎ fx-doc-workflow-ux AC-0 (A-04; коорд. 07.12): головна дія іде за ВИБРАНИМ місяцем. Не річна розкладка: вибраний —
  // відкритий на екрані (вибір періоду зверху); якщо його можна подати (чернетка/відхилений) — «Submit: <він>», а не
  // найранішого неподаного (D-441 діє, коли відкритий період подавати нічого). Річна — `ActionMonthPicker`.
  const viewedRejected =
    !yearLayout && (target?.periods ?? []).some((period) => period.periodKey === periodKey && period.submittable);
  const computedSubmitPeriod: number | null =
    target !== undefined
      ? (pickedHere ?? (viewedRejected ? periodKey : null) ?? target.targetPeriodKey ?? null)
      : targetUnknown && !dataLocked && isAllowed('submit', state)
        ? periodKey
        : null;
  // ✎ b51 (e2e submissionTargetLive: «More» зсунулась під час перемикання): доки ціль нового періоду в дорозі, відповідь —
  // підставна (keepPreviousData), а «вибраний місяць» уже новий: без цього кнопка/підказка на мить ставали іншими (ширина
  // правої групи, а з нею й «More», мінялась). Тому на підставних даних лишається те, що рядок показував ДО перемикання.
  const confirmedSubmitPeriod = useRef<number | null>(null);
  if (!submissionTarget.isPlaceholderData) confirmedSubmitPeriod.current = computedSubmitPeriod;
  const submitPeriod: number | null =
    submissionTarget.isPlaceholderData && confirmedSubmitPeriod.current !== null ? confirmedSubmitPeriod.current : computedSubmitPeriod;
  const nextPeriodKey: number | null =
    submitPeriod === null || target === undefined
      ? null
      : submitPeriod === target.targetPeriodKey
        ? (target.nextPeriodKey ?? null)
        : (submittable.find((key) => key > submitPeriod) ?? null);

  // ⚠ Архівний проєкт блокує подання будь-якого періоду; стан ВІДКРИТОГО періоду (закритий, не відкритий) —
  // ні: подається інший період, і його стан уже врахував сервер.
  const maySubmit = lock !== 'projectArchived' && mayWorkflow('submit');
  const canSubmit = submitPeriod !== null && maySubmit;
  // ✎ D-6 (п. 11): місяць джерела HSE400 для ЦІЛІ подання (не для відкритого періоду) не затверджено — сервер відмовить.
  const unapprovedSource =
    submitPeriod === null
      ? null
      : (target?.periods.find((period) => period.periodKey === submitPeriod)?.unapprovedSourcePeriodKey ?? null);
  const earlierPeriodKey: number | null =
    submitPeriod === null ? null : (submittable.find((key) => key < submitPeriod) ?? null);
  // Підписка без власного запиту: стан розрахунку читає чип (`CalcStatusChip`), тут — той самий кеш.
  const calcStatus = useQuery({
    queryKey: calcStatusKey(documentId, periodKey),
    queryFn: () => getCalcStatus(documentId, periodKey),
    enabled: false,
  });
  // ✎ fx-doc-workflow-ux AC-1: той самий кеш проблем розрахунку, що читає чип «Calculated with issues» (запиту не робить).
  const issuesCache = useQuery({
    queryKey: yearLayout
      ? calculationIssuesYearKey(documentId, periodKey, sheetCopyId)
      : calculationIssuesKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId, yearLayout),
    enabled: false,
  });
  // ✎ b47: сервер відмовляє Submit/Approve (422 `ECR-SUB-4221 ownRecalculationPending`), поки жива власна задача перерахунку
  // (не каскад від джерела — для нього своя відмова). Клієнт це вже знає з `calc-status`: кнопка недоступна з причиною
  // ЗАВЧАСНО, а коли чип дошле «задач немає», вмикається сама — без перезавантаження.
  const ownRecalcPending =
    recalcRunning ||
    (Array.isArray(calcStatus.data?.activeJobs) && calcStatus.data.activeJobs.some((job) => job.kind !== 'cascade'));
  // ✎ doc-head-a2 (вада 2): коротко поруч із кнопкою — «Wait: recalculating 3 of 12» з кроку задачі (`calc-status`), у черзі —
  // позиція; кроку ще немає — «Wait: recalculating». Та сама перешкода, що й `ownRecalcPending` (відмова сервера `ownRecalculationPending`).
  const ownJob = Array.isArray(calcStatus.data?.activeJobs)
    ? (calcStatus.data.activeJobs.find((job) => job.kind !== 'cascade' && job.state === 'Running') ??
      calcStatus.data.activeJobs.find((job) => job.kind !== 'cascade'))
    : undefined;
  const recalcWaitText = !ownRecalcPending
    ? null
    : ownJob !== undefined && ownJob.state === 'Queued' && ownJob.queuePosition != null
      ? t('document.head.waitQueued', { position: ownJob.queuePosition })
      : ownJob?.stepDone != null && ownJob.stepTotal != null
        ? t('document.head.waitRecalculating', { done: ownJob.stepDone, total: ownJob.stepTotal })
        : t('document.head.waitRecalculatingNoStep');
  const submitBlockedReason =
    submitPeriod === null
      ? null
      : unapprovedSource !== null
        ? t('workflow.submitSourceNotApproved', { period: periodLabel(submitPeriod), source: periodLabel(unapprovedSource) })
        : ownRecalcPending
          ? t('document.notices.submitWaitsRecalc')
          : null;

  /*
   * ✎ D-441 «миготіння скелета»: `keepPreviousData` (`useSubmissionTarget`) тримає відповідь попереднього
   * аркуша/періоду, доки йде запит нового. ⛔ Подати можна лише ПІДТВЕРДЖЕНУ ціль: поки дані підставні,
   * `confirmedPeriod === null` і `run` — порожній, хай би кнопка й показувала період зі старої відповіді.
   */
  // ✎ LIVE-STATUS: чужий перехід, новий стан у дорозі — та сама недоступність, що й підставна ціль.
  const checking = submissionTarget.isPlaceholderData || statusStale;
  const confirmedPeriod = checking ? null : submitPeriod;

  // Перша відповідь у дорозі (без підставних даних) — лише ПЕРША спроба: збій із повторами не тримає скелет
  // (див. `DocumentActionBar`). Профілю ще немає — право невідоме, тож місце «Подати» тримається.
  const submitPending =
    !workflowOff && submissionTarget.isLoading && submissionTarget.failureCount === 0 && (me === undefined || maySubmit);

  /*
   * ⚠ D-440: правило чотирьох очей скасоване — автор подання з потрібною роллю
   * погоджує власний аркуш, тож Approve/Reject НЕ ховаються на власному поданні
   * (доти ознакою «автора» був `canRecall`). Видимість — лише стан і права.
   */
  /*
   * ✎ PB2-P2-2 (D-444 пп. 2–3): хто погоджує ПОДАНИЙ аркуш, знає лише сервер — роль поточного кроку маршруту, учасник
   * документа без маршруту з правом Approve, грант. Грант із `/me` цього не бачить: учасник без маршруту не мав кнопок
   * (сервер його пропускає), а погоджувач ІНШОГО кроку бачив Approve/Reject і отримував 403. Тепер видимість — відповідь
   * сервера `GET …/approver-edit` (`CanApproveOfAsync`, те саме правило, що й `POST …/approve`); поки її немає чи
   * вона збійна — кнопок немає (відмова закрита). Запит той самий, що в `DocumentPage` (той самий ключ, один запит).
   */
  // ✎ D-6: річна розкладка цього запиту не робить — право кожного місяця вже в `monthColumns` (без миготіння на виборі).
  const approverCheck = useApproverEditAvailability(
    documentId,
    sheetDefId,
    periodKey,
    anchorMode && editsDeferToServer(state),
    sheetCopyId,
  );
  const mayDecide = me !== undefined && !me.isSimulation && approverCheck.data?.canApproverEdit === true;
  const notSimulating = me !== undefined && !me.isSimulation;
  const canApprove = monthly ? decideMonthKey !== null && notSimulating : anchorMode && isAllowed('approve', state) && mayDecide;
  const canReject = monthly ? decideMonthKey !== null && notSimulating : anchorMode && isAllowed('reject', state) && mayDecide;
  // ✎ D-6 (борг координатора): місяць джерела HSE400 для ЦІЛІ затвердження не затверджено — сервер відмовить (на будь-якому
  // кроці маршруту); відхилення — ні. Ціль: місяць рішення (річна розкладка) чи період сторінки; дані — лише непідставні.
  const approveSource = monthly
    ? (months.find((m) => m.periodKey === decideMonthKey)?.unapprovedSource ?? null)
    : // ⛔ L2: період сторінки — і тоді, коли він закритий (у `periods[]` лише відкриті): окреме поле відповіді.
      anchorMode && !submissionTarget.isPlaceholderData && state === 'Submitted'
      ? (submissionTarget.data?.anchorUnapprovedSourcePeriodKey ?? null)
      : null;
  const approveTargetPeriod = monthly ? decideMonthKey : periodKey;
  const approveBlockedReason =
    approveTargetPeriod === null
      ? null
      : approveSource !== null
        ? t('workflow.approveSourceNotApproved', { period: periodLabel(approveTargetPeriod), source: periodLabel(approveSource) })
        : ownRecalcPending
          ? t('document.notices.submitWaitsRecalc')
          : null;

  // ⛔ Аудит Етапу 3, лана "Documents core" (`lane3-workflow-buttons-not-grouped`,
  // знахідка людини зі скріншотом): `DocumentPage.tsx` рендерить ОДИН
  // пласкій `Group`, що несе Period/Validate/Import/Export і — до цього
  // фіксу — ВКЛАДЕНИЙ `<Group>` цього компонента (Recalculate/Submit/
  // Approve/Reject/Reopen). Вкладена Group у флекс-контейнері поводиться
  // як ОДИН елемент переносу, тож рядок ламався нерівномірно залежно від
  // того, скільки кнопок показано (права/стан аркуша різні для кожного
  // користувача) — «кнопки не згруповані та не в одному ряду».
  //
  // ⚠ Фікс — без Group ТУТ: кнопки повертаються ПРЯМИМИ дітьми фрагмента,
  // тобто прямими flex-елементами БАТЬКІВСЬКОГО `Group` (`DocumentPage.tsx`),
  // а не вкладеним контейнером. `Divider` перед ними — видимий кордон між
  // «безпечними» діями (Period/Validate/Export/Import) і «робочим процесом»
  // (Recalculate/Submit/Approve/Reject/Reopen, останні три вже кольорові:
  // green/statusError) — те саме розділення класів ризику, що директива вже
  // застосувала для лан 1-7.
  // ✎ 2026-10-02: перерахунок СВОГО документа — за читанням (сервер: `RecalculateDocumentHandler`),
  // а не за `Calculation.Recalculate` (те — проєктний/масовий перерахунок).
  // ✎ `UI-42`: на вузькому екрані документ лише для читання — перерахунок, що переписує
  // обчислені комірки, теж ні (макет: `Recalculate` вимкнений, коли `readOnlyReason()`).
  // ✎ RC14-B: поданий/затверджений СУСІДНІЙ аркуш не ховає кнопку чернеткового, а вимикає її з
  // причиною (`DisabledReason`) - раніше «Перерахувати» (і F9) мовчки зникала.
  const canRecalculate = !dataLocked && !narrow && can(me, 'Document.View');
  // ✎ DOCUX L1 / ST-3 (підтверджено сервером 26.11): поданий аркуш перераховується (202 + задача); «нічого рахувати» —
  // лише коли ЗАТВЕРДЖЕНО все в області (оригінал і кожна копія аркуша); річний документ не відмовляє через затверджений
  // місяць. Вимкнена кнопка — лише тоді; рішення — `recalcBlockOf` (правда сервера з `calc-status`, коли вона є).
  // ✎ Q3 координатора: рішення — одна функція (`recalcAvailability.ts`); поле сервера «можна перерахувати» (контракт L3)
  // береться, щойно картка його віддає.
  // ✎ Контракт doc-ux-server: «можна перерахувати» — із `calc-status` (`staleMonths[].recalculable / lockedReason`).
  const eligibility = serverEligibility(Array.isArray(calcStatus.data?.staleMonths) ? calcStatus.data.staleMonths : undefined);
  const recalcBlock = recalcBlockOf({
    yearLayout,
    state,
    sheetCode,
    sheetStates: summary?.sheetStates,
    serverCanRecalculate: eligibility.canRecalculate,
    serverLockedReason: eligibility.lockedReason,
  });
  const recalcBlockedReason =
    recalcBlock === 'sheetApproved'
      ? t('workflow.recalculateSheetApproved', { sheet: sheetName ?? String(sheetDefId) })
      : recalcBlock === 'allApproved'
        ? t('workflow.recalculateAllApproved', { period: formatPeriodKey(periodKey) || String(periodKey) })
        : recalcBlock === 'locked'
          ? t('workflow.recalculateLocked')
          : null;
  const recalcBusy = recalculate.isPending || recalcRunning || settled.settling;

  /*
   * ✎ `UI-41` (макет `screen-document.js`: F9 → `doRecalc`, «Recalculate» з `kbd: 'F9'`): F9
   * запускає РІВНО ту саму дію, що й кнопка, — `settled.run`, тобто спершу зберегти набране
   * (AN-28/L8-01). Кнопки немає (стан, права, блокування) — F9 нічого не робить.
   *
   * ⚠ Не з поля вводу, редактора комірки чи діалогу (`isTypingOrDialogTarget`): у редакторі
   * набір ще не зафіксовано (`keyCommitGate`), а дія за модальним вікном сталася б непомітно.
   * ⚠ Обробник ставиться ОДИН раз; актуальну дію він бере з `f9` (оновлюється після рендера).
   * ⚠ Пачка batch-3: після `UI-14` це хук `useSheetActions` — на сторінці його кличе
   * один споживач (`DocumentActionBar`), тож обробник один.
   */
  const f9 = useRef<(() => void) | null>(null);
  useEffect(() => {
    f9.current = !canRecalculate || recalcBusy
      ? null
      : recalcBlockedReason !== null
        ? () => showWarning(recalcBlockedReason)
        : () => void settled.run(() => recalculate.mutateAsync(here));
  });
  useEffect(() => {
    const onKey = (event: KeyboardEvent): void => {
      if (!isRecalculateKey(event) || isTypingOrDialogTarget(event.target)) return;
      const run = f9.current;
      if (run === null) return;

      event.preventDefault();
      run();
    };

    window.addEventListener('keydown', onKey);

    return () => window.removeEventListener('keydown', onKey);
  }, []);

  /*
   * ⚠ Повернення в роботу — окреме небезпечне право (`ФВ-6.12`): воно
   * дає змогу змінити вже подані числа. Тому і дія окрема, і причина
   * обов'язкова.
   *
   * ✎ P3 пермітів: сервер перевіряє ОБИДВІ умови (`ReopenDocumentHandler`:
   * `profile.Has("Document.Reopen")`, далі `CanReopenAsync` → `EditRules.CanReopen`
   * з порогом `GrantLevel.Approve`, і не в симуляції). Раніше кнопка стояла лише за
   * правом, і людина з `Document.Reopen`, але без гранта Approve на аркуш, діставала
   * `403 reopenDenied`. Тепер, як для Approve/Reject, кнопки немає, коли гранта
   * замало (`mayWorkflow('approve')`: не симуляція + поріг Approve).
   */
  /*
   * ✎ AU-13: на ПОДАНОМУ аркуші сервер вимагає ще й ролі поточного кроку маршруту (`CanReopenCoreAsync`, P2-4:
   * `EditRules.CanReopen(profile, context, requiredRoleId)` — те саме правило кроку, що й `CanApprove`, D-444 п. 2).
   * Грант із `/me` маршруту не бачить: погоджувач поза маршрутом бачив «Return for edits» і діставав 403 `reopenDenied`.
   * Тому для Submitted — відповідь сервера `approver-edit` (`mayDecide`, роль кроку + грант Approve) разом із правом
   * `Document.Reopen`. Для Approved (крок — останній маршруту) `approver-edit` не відповідає — лишається грант.
   */
  // ✎ D-6: річна розкладка — `canReturn` місяця (сервер: `Document.Reopen` або власник + `CanReopenOfAsync`, як `POST …/reopen`).
  // Повернення ПОДАНОГО місяця там — «Reject» (свідома відмінність, D-559): «Return for edits» лише над затвердженими.
  const canReopen = monthly
    ? reopenMonthKey !== null && notSimulating
    : anchorMode &&
      isAllowed('reopen', state) &&
      // ✎ P-1129-ACCESS (AC-38), P-1201-OWNER-REOPEN: у режимі власника ВЛАСНИК повертає поданий і затверджений аркуш і без права.
      (can(me, 'Document.Reopen') ||
        summary?.administersAll === true ||
        // ✎ P-1201-DEPUTY: заступник і супервізор із роллю НА ПРОЄКТ — рішення картки (`/me` прав з області не показує).
        (summary?.documentAccessMode === 'OwnerScoped' &&
          (summary.myAccess === 'Owner' || summary.canReopenSheets === true))) &&
      (editsDeferToServer(state) ? mayDecide : mayWorkflow('approve'));

  /*
   * ✎ D-6: сітці — які місяці людина може зробити ціллю (позначка стану колонки стає кнопкою) і які колонки — цілі
   * (підсвічуються): ціль «Approve/Reject» і, окремо, ціль «Return for edits» (п. 7: свій вигляд і `aria-pressed`).
   * Права відомі наперед для всіх місяців, тож вибір не перетворює кнопку на текст (п. 2: фокус лишається на позначці).
   */
  const decideTarget = monthly && !workflowOff && canApprove ? decideMonthKey : null;
  const returnTarget = monthly && canReopen ? reopenMonthKey : null;
  const eligibleMonths = new Map<number, DecisionKind>();
  if (decideTarget !== null) decideOptions.forEach((key) => eligibleMonths.set(key, 'Submitted'));
  if (returnTarget !== null) reopenOptions.forEach((key) => eligibleMonths.set(key, 'Approved'));
  const viewSignature = `${String(decideTarget)}|${String(returnTarget)}|${[...eligibleMonths]
    .map(([key, kind]) => `${String(key)}${kind}`)
    .join(',')}`;
  useEffect(() => {
    publishDecisionView(documentId, sheetDefId, {
      eligible: eligibleMonths,
      targets: { Submitted: decideTarget, Approved: returnTarget },
    });
  }, [documentId, sheetDefId, viewSignature]);
  useEffect(() => () => clearDecisionTarget(documentId, sheetDefId), [documentId, sheetDefId]);

  // ✎ D-6: банер річної розкладки говорить про місяць — ціль людини, інакше найраніший поданий / затверджений.
  const firstSubmitted = months.find((m) => m.status === 'Submitted')?.periodKey ?? null;
  const firstApproved = months.find((m) => m.status === 'Approved')?.periodKey ?? null;
  const monthBanner: SheetActionsModel['monthBanner'] = !yearLayout
    ? null
    : monthly
      ? decideTarget !== null
        ? { periodKey: decideTarget, state: 'Submitted', canDecide: true }
        : returnTarget !== null
          ? { periodKey: returnTarget, state: 'Approved', canDecide: false }
          : firstSubmitted !== null
            ? { periodKey: firstSubmitted, state: 'Submitted', canDecide: false }
            : firstApproved !== null
              ? { periodKey: firstApproved, state: 'Approved', canDecide: false }
              : null
      : // Місяці невідомі через збій — про якір, коли він сам поданий чи затверджений (поки вантажиться — нічого).
        anchorMode && (state === 'Submitted' || state === 'Approved')
        ? { periodKey, state, canDecide: !workflowOff && (canApprove || canReject) }
        : null;

  /*
   * ✎ D-6 (UX): відхилений місяць ЗАКРИТОГО періоду автор не зможе правити й подати знову, доки період не відкриють
   * (`Period.Reopen`) — діалог відхилення каже це заздалегідь (поведінка та сама). Закритий = поданий період, якого немає
   * серед відкритих (`periods[]`: Open/Grace з винятком «відкрито для документа»; поданий місяць не буває Scheduled).
   */
  const rejectPeriodClosed =
    asking === 'reject' && target !== undefined && !target.periods.some((period) => period.periodKey === askedPeriod);

  // ✎ LIVE-STATUS: діалог проти застарілого стану не відкривається.
  const askFresh = (action: 'approve' | 'reject' | 'reopen' | 'recall', targetPeriod: number): void => {
    if (!statusStale) ask(action, targetPeriod);
  };

  // ✎ fx-doc-workflow-ux AC-1 (A-05): «Calculated with issues» — діалоги Submit/Approve кажуть скільки; не блок.
  const issueCount = issueWarningCount(issuesCache.data, yearLayout ? askedPeriod % 100 : null);
  const issueConsequences = issueCount > 0 ? [{ text: t('workflow.confirmIssues', { count: String(issueCount) }) }] : undefined;

  const dialogs = (
    <>
      {/* ✎ b29: «Recalculate whole document» пропустив затверджені аркуші — перелік із посиланнями (AC-2). */}
      <Modal
        opened={wholeOutcome !== null}
        onClose={() => setWholeOutcome(null)}
        title={t('workflow.recalculateWholeDocument')}
        data-recalc-whole-outcome=""
      >
        {wholeOutcome !== null && <RecalcSkippedList outcome={wholeOutcome} />}
      </Modal>

      <LazyConfirmModal
        opened={warnings !== null}
        title={t('workflow.submitWarningsTitle')}
        text={t('workflow.submitWarningsHint')}
        consequences={warnings ?? []}
        verb={t('workflow.submitAnyway')}
        danger={false}
        isPending={submit.isPending || settled.settling}
        onConfirm={() => settled.run(() => submit.mutateAsync({ ...warnedAt.current, acknowledgeWarnings: true }))}
        onClose={() => setWarnings(null)}
      />

      <LazyConfirmModal
        opened={asking === 'submit'}
        title={t('workflow.submitConfirmTitle', { period: periodLabel(askedPeriod) })}
        text={t('workflow.submitConfirmHint', { period: periodLabel(askedPeriod) })}
        consequences={issueConsequences}
        verb={t('document.submit')}
        danger={false}
        isPending={submit.isPending || settled.settling}
        onConfirm={() => settled.run(() => submit.mutateAsync({ ...askedAt.current, acknowledgeWarnings: false }))}
        onClose={() => setAsking(null)}
      />

      <LazyConfirmModal
        opened={asking === 'approve'}
        title={monthly ? t('workflow.approvePeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.approveTitle')}
        text={t('workflow.approveHint')}
        consequences={issueConsequences}
        verb={t('workflow.approve')}
        danger={false}
        isPending={decide.isPending || settled.settling || impactChecking}
        onConfirm={() =>
          settled.run(() =>
            guardImpact('approve', askedAt.current, (confirmed) =>
              decide.mutateAsync({ ...askedAt.current, approved: true, reason: null, confirmedImpact: confirmed }),
            ),
          )
        }
        onClose={() => setAsking(null)}
      />

      <LazyReasonModal
        opened={asking === 'recall'}
        title={monthly ? t('workflow.recallPeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.recallTitle')}
        label={t('workflow.reason')}
        description={t('workflow.recallHint')}
        confirmLabel={t('workflow.recall')}
        isPending={recall.isPending}
        onConfirm={(reason) => recall.mutate({ ...askedAt.current, reason })}
        onClose={() => setAsking(null)}
      />

      <LazyReasonModal
        opened={asking === 'reject'}
        title={monthly ? t('workflow.rejectPeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.rejectTitle')}
        label={t('workflow.reason')}
        description={
          rejectPeriodClosed
            ? `${t('workflow.rejectHint')} ${t('workflow.rejectClosedPeriodNote', { period: periodLabel(askedPeriod) })}`
            : t('workflow.rejectHint')
        }
        confirmLabel={t('workflow.reject')}
        isPending={decide.isPending || settled.settling}
        onConfirm={(reason) => settled.run(() => decide.mutateAsync({ ...askedAt.current, approved: false, reason }))}
        onClose={() => setAsking(null)}
      />

      <LazyReasonModal
        opened={asking === 'reopen'}
        title={monthly ? t('workflow.reopenPeriodTitle', { period: periodLabel(askedPeriod) }) : t('workflow.reopenTitle')}
        label={t('workflow.reason')}
        description={t('workflow.reopenHint')}
        confirmLabel={t('workflow.reopen')}
        isPending={reopen.isPending || impactChecking}
        onConfirm={(reason) => {
          const at = askedAt.current;
          // ✎ B80 N5: вплив питаємо лише при поверненні ІЗ затвердженого — інше джерела залежних не змінює.
          // ✎ D-6: річна розкладка повертає лише затверджені місяці.
          if (!monthly && state !== 'Approved') {
            reopen.mutate({ ...at, reason });
            return;
          }
          void guardImpact('reopen', at, (confirmed) =>
            reopen.mutateAsync({ ...at, reason, confirmedImpact: confirmed }),
          ).catch(() => undefined);
        }}
        onClose={() => setAsking(null)}
      />

      <LazySourceImpactModal
        opened={editNotice !== null}
        action="edit"
        impact={editNotice}
        onConfirm={(confirmed, extras) => {
          if (extras.suppress) suppressEditNotice(documentId, sheetDefId);
          if (confirmed.recalculateApproved === true && confirmed.hash !== null) {
            const request = {
              hash: confirmed.hash,
              reason: confirmed.reason ?? '',
              sheetDefId,
              periodKey: editNoticeState?.periodKey ?? periodKey,
              months: editNoticeState?.months,
            };
            // Правки вже збережено — виконуємо одразу; ні — після збереження (див. ефект вище).
            if (pendingCount === 0) runApprovedRecalc(request);
            else approvedRecalcRequest.current = request;
          }
          setEditNotice(null);
        }}
        onClose={() => setEditNotice(null)}
      />

      <LazySourceImpactModal
        opened={impactAsk !== null}
        action={impactAsk?.action ?? 'approve'}
        impact={impactAsk?.impact ?? null}
        isPending={decide.isPending || reopen.isPending || settled.settling}
        onConfirm={(confirmed) => {
          if (impactAsk !== null) settled.run(() => impactAsk.proceed(confirmed));
        }}
        onClose={() => setImpactAsk(null)}
      />
    </>
  );

  return {
    recalculate: canRecalculate
      ? {
          loading: recalculateLoading || recalcRunning || settled.settling,
          running: recalcRunning,
          blockedReason: recalcBlockedReason,
          runFull:
            yearLayout && can(me, 'Calculation.Recalculate') && recalcBlockedReason === null
              ? () => void settled.run(() => recalculate.mutateAsync({ ...here, full: true }))
              : null,
          // ⚠ Без умови `recalcBlockedReason`: вона про ЦЕЙ аркуш (поданий сусід тощо), а весь документ пропускає затверджені
          // аркуші сам і каже, які саме (межа — на сервері: право без звуження, стан періоду).
          runWholeDocument: can(me, 'Calculation.Recalculate')
            ? () => void settled.run(() => recalculateWhole.mutateAsync(here))
            : null,
          queueText: recalcIsHere && outcome === 'running' && recalcJob.data?.state === 'Queued' ? queueText(recalcJob.data) : null,
          queued: recalcIsHere && outcome === 'running' && recalcJob.data?.state === 'Queued',
          failed:
            recalcIsHere && (outcome === 'failed' || outcome === 'partial')
              ? { errorCode: recalcJob.data?.errorCode ?? null, correlationId: recalcJob.data?.correlationId ?? null }
              : null,
          // AN-28/L8-01: спершу зберегти набране; відмова збереження - дії немає.
          run: () =>
            recalcBlockedReason !== null ? showWarning(recalcBlockedReason) : settled.run(() => recalculate.mutateAsync(here)),
        }
      : null,
    submit: !workflowOff && canSubmit && submitPeriod !== null
      ? {
          loading: submitLoading || settled.settling,
          periodKey: submitPeriod,
          nextPeriodKey,
          earlierPeriodKey,
          options: submittable,
          checking,
          pick: (key: number) => {
            if (!checking) setPicked({ sheetDefId, periodKey: key });
          },
          // N3-01: адреса — знята в мить кліку; період — ЦІЛЬ подання, а не відкритий на екрані (D-441).
          // ⛔ Лише підтверджена ціль (`confirmedPeriod`): поки дані підставні, клік нічого не шле.
          // UAT-p3 №1: клік лише відкриває підтвердження з назвою місяця; подає — «Submit» у діалозі.
          blockedReason: submitBlockedReason,
          waitText: submitBlockedReason === null ? null : unapprovedSource !== null ? submitBlockedReason : recalcWaitText,
          run: () => {
            if (confirmedPeriod === null || submitBlockedReason !== null) return;
            // ✎ DOCUX L9 (Q6): порожні обов'язкові комірки — запиту немає, фокус на першу, пояснення в рядку повідомлень.
            if (guardSubmitNeedsInput(yearLayout ? confirmedPeriod : null)) return;
            askedAt.current = { ...here, periodKey: confirmedPeriod };
            setAskedPeriod(confirmedPeriod);
            setAsking('submit');
          },
        }
      : null,
    submitPending,
    decisionPending: yearLayout && !workflowOff && submissionTarget.isLoading && submissionTarget.failureCount === 0,
    // ✎ D-6: `periodKey` — місяць, який вирішить кнопка (лише річна розкладка; `null` — період сторінки, підпис без місяця).
    approve:
      !workflowOff && canApprove
        ? {
            loading: decideLoading || settled.settling,
            blockedReason: approveBlockedReason,
            waitText: approveBlockedReason === null ? null : approveSource !== null ? approveBlockedReason : recalcWaitText,
            ask: () => {
              if (approveBlockedReason === null) askFresh('approve', decideMonthKey ?? periodKey);
            },
            periodKey: monthly ? decideMonthKey : null,
            options: decideOptions,
            pick: (key: number) => pickDecisionMonth(documentId, sheetDefId, key, 'Submitted'),
          }
        : null,
    reject:
      !workflowOff && canReject
        ? { ask: () => askFresh('reject', decideMonthKey ?? periodKey), periodKey: monthly ? decideMonthKey : null }
        : null,
    reopen: canReopen
      ? {
          ask: () => askFresh('reopen', reopenMonthKey ?? periodKey),
          periodKey: monthly ? reopenMonthKey : null,
          options: reopenOptions,
          pick: (key: number) => pickDecisionMonth(documentId, sheetDefId, key, 'Approved'),
        }
      : null,
    recall: workflowOff
      ? []
      : monthly
        ? recallMonths.map((key) => ({ ask: () => askFresh('recall', key), periodKey: key }))
        : canRecall
          ? [{ ask: () => askFresh('recall', periodKey), periodKey: null }]
          : [],
    stale: statusStale,
    monthBanner,
    monthStates: months,
    lastApproved,
    dialogs,
  };
}

/**
 * Тексти попереджень із відмови «потрібне підтвердження» (ФВ-5.19):
 * `422 ECR-SUB-4221`, `messageKey = err.ECR-SUB-4221.warningsNeedConfirmation`,
 * перелік у `messages[].message` (локалізований сервером). `null` — це інша відмова.
 */
export function warningsToConfirm(error: unknown): string[] | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-SUB-4221') return null;

  const extensions = error.problem.extensions2;
  if (extensions?.['messageKey'] !== 'err.ECR-SUB-4221.warningsNeedConfirmation') return null;

  const messages = extensions['messages'];
  if (!Array.isArray(messages)) return [];

  return messages.map((m: { message?: unknown }) => String(m.message ?? ''));
}

// ✎ debt-1110: правила правки — у `sheetEditability.ts` (бюджет маршруту `DocumentPage`); тут — реекспорт.
export { editsDeferToServer, isEditable };

export type { WorkflowAction };
