import { lazy, Suspense, useEffect, useId, useRef, useState, type JSX, type MouseEvent, type ReactNode, type RefObject } from 'react';
import { createPortal } from 'react-dom';
import { Button, Menu, Text, UnstyledButton } from '@mantine/core';
import { useDocumentMenuItems } from './documentMenuItems';
import { exportFormatOptions, type ExportFormat } from '@/features/export/exportFormat';
import { decisionLabel, periodLabel, RecalculateKbd, submitLabel, useSheetActions, type SheetActionsModel } from '@/features/workflow/SheetActions';
import { Hint } from '@/shared/ui/Hint';
import type { DocumentLock } from './documentLock';
import { DocumentSheetBanner } from './DocumentSheetBanner';
import { DocumentSaveState } from './DocumentSaveState';
import { DocumentToolbar } from './DocumentToolbar';
// ✎ doc-head-a2 (макет A″, вада 8): ▾ біля головної дії (`SubmitPeriodPicker`, `DecisionPeriodPicker`) прибрано — місяць
// вибирають у смузі, чипом «Waiting for you» або в «More» («Submit another month» / «Approve or return another month»).
import { useActionMonth } from './useActionMonth';
import { DueText, MonthHead, MonthStrip, ResultRow, RoleText, WarnRow, type WaitingKind } from './header/DocumentHeadParts';
import { afterApproveOf, dueOf, nextWaitingOf, roleLineOf, type HeadPeriod } from './header/headModel';
import { requestCompareVersions, useRequiredHeader } from './header/headSignals';
import { headSlotRef, useHeadSlot } from './header/headSlots';
import { requestIssuesTab } from './notices/useOpenStatus';
import { useStaleResultsReminder, type StaleReminderState } from './useStaleResultsReminder';
import { publishIssueRecalcAction } from './issues/issueRecalcAction';
import { t } from '@/shared/i18n';

// ⚠ `import()` — той самий чанк, що й раніше в `DocumentPage` (`D-132`): імпорт
// не потрібен у мить першого малюнка сторінки.
const ImportPanel = lazy(async () => ({ default: (await import('@/features/import/ImportPanel')).ImportPanel }));
// ✎ DOCUX L4: чип стану розрахунку (замість банера «Calculation results are out of date») — окремим чанком (`D-132`).
const CalcStatusChip = lazy(async () => ({ default: (await import('./calcStatus/CalcStatusChip')).CalcStatusChip }));
// Експорт (задача, опитування, тост із посиланням) — окремим чанком, з першим запуском (`D-132`).
const loadExportButton = () => import('@/features/export/ExportButton');
const ExportButton = lazy(async () => ({ default: (await loadExportButton()).ExportButton }));

/** Що сторінка знає про документ і аркуш для рядка дій. */
interface DocumentActionBarProps {
  readonly documentId: number;
  readonly periodKey: number;
  readonly sheetDefId: number;
  /** Код активного аркуша — для банера «хто, коли» (UI-26). */
  readonly sheetCode: string;
  /** RS: копія активного аркуша; `null`/не задано — оригінал. */
  readonly sheetCopyId?: number | null;
  readonly sheetName: string;
  /** Стан активного аркуша за період. */
  readonly state: string;
  readonly lock: DocumentLock | null;
  /** Сітки не редагуються (стан аркуша чи `F-18`). */
  readonly readOnly: boolean;
  /** Мова книги експорту. */
  readonly language: string;
  readonly canImport: boolean;
  readonly canExport: boolean;
  /** Числа методологій застаріли: пункт перерахунку в «More» називається «Recalculate calculations». */
  readonly calculationsStale?: boolean;
  /** Перевірка: лише читає збережене. */
  readonly validate: { readonly loading: boolean; readonly run: () => void };
  /** Рідкісні дії документа (зміна ключа, перенос версії, видалення) — кінцем меню. */
  readonly documentItems: readonly (JSX.Element | null)[];
  /** Ліва частина рядка: чип аркуша, прогрес, стан збереження. */
  readonly status?: ReactNode;
  /** Результати методологій застаріли (сервер виводить; `null`/відсутнє — банера немає). */
  readonly resultsStale?: boolean | null;
  /** Відколи застаріло (UTC ISO); `null`/відсутнє — без дати. */
  readonly resultsStaleSince?: string | null;
  /** ✎ DOCUX: є проблеми розрахунку (рядок повідомлень) — чип «Calculated with issues», а не «✓ Calculated». */
  readonly calcIssues?: boolean;
  /** ✎ submitted-months AC-4: проблеми розрахунку ще вантажаться — чип розрахунку не каже «Calculated». */
  readonly calcIssuesPending?: boolean;
  /** Власник нагадування «вихід із застарілим» - сторінка (N3-08); без нього нагадує сам рядок. */
  readonly staleReminderHost?: RefObject<StaleReminderState>;
  /** ✎ UAT-recalc-ux: поданий аркуш перераховано після подання — позначка в банері для погоджувача. */
  readonly recalculatedAfterSubmission?: boolean;
  /** ✎ recalc-window: чернетку перераховано в місяці, закритому для вводу, — позначка біля банера й довідка в чипі розрахунку. */
  readonly recalculatedAfterInputClosed?: boolean;
  /** Приймальна 08.11 (i1): дія банера закритого періоду — «Reopen … for this document…». */
  readonly periodAction?: JSX.Element | null;
  /** ✎ LAND-YEAR L7a: документ «рік» — банер замка називає «Year YYYY» замість місяця-якоря. */
  readonly yearLayout?: boolean;
  /** ✎ D-6: місяць із посилання черги погодження (`?decide=`) — ціль «Approve» за замовчуванням, якщо він чекає затвердження. */
  readonly decideMonth?: number | null;
  /** ✎ D-6: `?decide` застосовано (чи аркуш змінився) — сторінка прибирає його з адреси. */
  readonly onDecideConsumed?: () => void;
  /** ✎ B143 (B75): шаблон без подання й затвердження — чипа стану й рядка процесу немає («Nothing to do»). */
  readonly workflowOff?: boolean;
  /** ✎ doc-head-a2: календар проєкту — термін «Due …» і стан періоду в смузі (Late, замок); порожньо — без терміну. */
  readonly periods?: readonly HeadPeriod[];
  /** ✎ doc-head-a2: місяці, відкриті для ЦЬОГО документа (`reopenedPeriods`) — ↺ у смузі, без «Due». */
  readonly reopenedMonths?: readonly number[];
  /**
   * ✎ doc-head-a2 (вада 3): затверджені місяці, чиє джерело змінилося після затвердження (`sourceChangedPeriods` чи причина
   * проблем розрахунку `sourceChangedAt`) — рядок «PROBLEM · Source changed after approval · Review changes».
   */
  readonly sourceChangedMonths?: readonly number[];
}

/**
 * Дії документа за макетом (UI-14; `docs/design/hybrid/screen-document.js`,
 * `renderActions`): Draft — «Validate · More · Submit»; Submitted для
 * погоджувача — «Reject · More · Approve»; затверджений — «Return for edits ·
 * More». Імпорт, експорт (формати), перерахунок, відкликання й рідкісні дії
 * документа — у «More».
 *
 * ⛔ ЯКІ дії дозволені — вирішує `useSheetActions` (стан, право, грант,
 * симуляція, `F-18`, A2-08 «автор не погоджує свого»), тут лише розкладка.
 * Імпорт і експорт лишаються змонтованими ПОЗА меню (поле файлу, діалог
 * перегляду, стеження за задачею експорту): меню розмонтовує вміст, щойно
 * закривається, а пункти лише запускають їх.
 */
export function DocumentActionBar({
  documentId,
  periodKey,
  sheetDefId,
  sheetCode,
  sheetCopyId = null,
  sheetName,
  state,
  lock,
  readOnly,
  language,
  canImport,
  canExport,
  calculationsStale = false,
  recalculatedAfterSubmission = false,
  recalculatedAfterInputClosed = false,
  validate,
  documentItems,
  status,
  resultsStale,
  resultsStaleSince,
  calcIssues = false,
  calcIssuesPending = false,
  staleReminderHost,
  periodAction = null,
  yearLayout = false,
  decideMonth = null,
  onDecideConsumed,
  workflowOff = false,
  periods = NoPeriods,
  reopenedMonths = NoMonths,
  sourceChangedMonths = NoMonths,
}: DocumentActionBarProps): JSX.Element {
  // ✎ perf-live-doc96 (бюджет D-132): пункти «More» від лінивого `DocumentMenuActionsHost` сторінки — після переданих.
  const publishedItems = useDocumentMenuItems();
  const actions = useSheetActions({
    documentId,
    sheetDefId,
    sheetCopyId,
    sheetName,
    sheetCode,
    periodKey,
    state,
    lock,
    yearLayout,
    decideMonth,
    onDecideConsumed,
  });
  useStaleResultsReminder(documentId, resultsStale === true, actions.recalculate !== null, staleReminderHost);
  // ✎ issue-recalc-action: та сама дія перерахунку — для пункту Issues «результати застаріли» (інспектор — сусід, не нащадок).
  // Без списку залежностей: `run` свіжий кожен рендер, а знімок для підписників змінюється лише коли змінилося видиме.
  useEffect(() => {
    const recalculate = actions.recalculate;
    publishIssueRecalcAction(
      recalculate === null
        ? null
        : { loading: recalculate.loading, running: recalculate.running, blockedReason: recalculate.blockedReason, run: recalculate.run },
    );
  });
  useEffect(() => () => publishIssueRecalcAction(null), []);
  // ✎ D-441 CLS: доки сервер не відповів, ЧИ і ЯКИЙ період подавати, остаточна форма рядка дій невідома
  // (кнопка «Подати: <період>», ▾, «Next to submit: …» або нічого) — скелет замість дій (`DocumentToolbar`,
  // `ActionsPlaceholder`). Рішення — у моделі (`useSheetActions().submitPending`):
  // - лише ПЕРША відповідь і лише перша спроба: збій із повторами не тримає дії схованими; `isLoading`, а не
  //   `isPending`: без мережі запит стоїть на паузі і скелет висів би вічно;
  // - ✎ зміна аркуша/періоду скелета НЕ дає: лишається відповідь попереднього ключа (`keepPreviousData`), рядок на
  //   місці, а «Подати» недоступна (`submit.checking`), доки не прийде ціль нового;
  // - ✎ людина без права подання скелета не бачить: «Подати» їй не буде за будь-якої відповіді.
  // ✎ D-6 (п. 5): річна розкладка — і доки не відомі стани й права місяців (дій рішення ще немає, місце тримає скелет).
  const actionsPending = actions.submitPending || actions.decisionPending;
  // ✎ LIVE-STATUS: чужий перехід, новий стан у дорозі — кнопки процесу на місці, але недоступні (фокус лишається).
  const staleProps = actions.stale ? { 'data-disabled': true, 'aria-disabled': true } : {};
  const month = useActionMonth(documentId, sheetDefId, actions, decideMonth);
  // ✎ P-1204-ACTION-BAR-A: річний документ — дії лише ВИБРАНОГО місяця й без його назви; решта — як було.
  const eff = month.active
    ? {
        submit: actions.submit !== null && actions.submit.periodKey === month.selected ? actions.submit : null,
        approve: actions.approve !== null && actions.approve.periodKey === month.selected ? actions.approve : null,
        reject: actions.reject !== null && actions.reject.periodKey === month.selected ? actions.reject : null,
        reopen: actions.reopen !== null && actions.reopen.periodKey === month.selected ? actions.reopen : null,
        recall: actions.recall.filter((recall) => recall.periodKey === month.selected),
      }
    : { submit: actions.submit, approve: actions.approve, reject: actions.reject, reopen: actions.reopen, recall: actions.recall };
  const labelPeriod = (key: number | null): number | null => (month.active ? null : key);

  /*
   * ✎ doc-header-redesign (макет v5): шапка показує ОДИН місяць — вибраний у смужці (річний документ) чи період сторінки — і
   * його стан. Немає місяця з діями цієї людини — місяць, про який доти казав банер (найраніший поданий, далі затверджений,
   * `monthBanner`), інакше період сторінки, якщо він серед місяців, інакше перший. Стан — лише з відповіді сервера
   * (`monthColumns`), до неї — невідомий (`null`).
   */
  const shownMonth: number | null = month.active
    ? (month.selected ??
      actions.monthBanner?.periodKey ??
      (actions.monthStates.some((m) => m.periodKey === periodKey) ? periodKey : (actions.monthStates[0]?.periodKey ?? null)))
    : periodKey;
  const shownStatus: string | null = month.active
    ? (actions.monthStates.find((m) => m.periodKey === shownMonth)?.status ?? null)
    : state;
  const headActions = { submit: eff.submit !== null, decide: eff.approve !== null || eff.reject !== null, reopen: eff.reopen !== null };
  // ✎ doc-head-a2 (вада 7): роль словами лише там, де дії немає чи вона одна («You can return this month»), без «Read-only».
  const roleLine = actionsPending ? null : roleLineOf(shownStatus, headActions, workflowOff);
  // ✎ doc-head-a2 (вада 6): «Due <дата>» місяця шапки — з календаря проєкту (`graceEndsAt`), лише поки його треба подати.
  const dueMonth = shownMonth ?? periodKey;
  const due = dueOf(
    periods.find((period) => period.periodKey === dueMonth),
    workflowOff ? null : shownStatus,
    new Date(),
    reopenedMonths.includes(dueMonth),
  );
  const acceptsSubmit = (key: number): boolean => {
    if (!(actions.submit?.options ?? []).includes(key)) return false;
    const state = periods.find((period) => period.periodKey === key)?.state ?? null;
    return state === null || state === 'Open' || state === 'Grace' || reopenedMonths.includes(key);
  };
  // ✎ doc-head-a2 (огляд L): підсумок рішення живе, доки людина на тому місяці, куди її привело рішення; будь-яка зміна місяця
  // (смуга, маркер колонки, `?decide`, «Waiting for you») його прибирає — `at` звіряємо з `month.selected`.
  const [result, setResult] = useState<{
    readonly sheetDefId: number;
    readonly approved: number;
    readonly next: number | null;
    readonly at: number | null;
  } | null>(null);
  const choose = (key: number): void => {
    setResult(null);
    month.choose(key);
  };
  const seenApproval = useRef(actions.lastApproved?.seq ?? 0);
  const approvedSeq = actions.lastApproved?.seq ?? 0;
  useEffect(() => {
    const last = actions.lastApproved;
    if (last === null || last.seq === seenApproval.current) return;
    seenApproval.current = last.seq;
    // Після «Approve» — наступний місяць, що чекає цієї людини (затвердження не скасувати, тож без Undo: лише підсумок).
    const next = month.active ? afterApproveOf(actions.approve?.options ?? [], last.periodKey) : null;
    if (next !== null) month.choose(next);
    setResult({ sheetDefId, approved: last.periodKey, next, at: next ?? month.selected });
  }, [approvedSeq]);
  const shownResult =
    result !== null && result.sheetDefId === sheetDefId && (!month.active || result.at === month.selected) ? result : null;
  // «Повернути можна через Return for edits» — лише тому, кому сервер дає повернення цього місяця.
  const canUndoResult = shownResult !== null && (actions.reopen?.options ?? []).includes(shownResult.approved);
  const requiredHeader = useRequiredHeader();
  const stripSlot = useHeadSlot('strip');
  // «Submitted … by …» / «Approved … by …» — про місяць шапки (річний документ), а не про найраніший поданий.
  const factTarget = !yearLayout
    ? undefined
    : !month.active
      ? actions.monthBanner
      : shownMonth !== null && (shownStatus === 'Submitted' || shownStatus === 'Approved')
        ? { periodKey: shownMonth, state: shownStatus as 'Submitted' | 'Approved', canDecide: headActions.decide }
        : null;
  const openImport = useRef<((returnTo?: HTMLElement | null) => void) | null>(null);
  const startExport = useExportStarter();

  // ✎ P-1201-SUBMIT-LOCK: на поданому аркуші імпорту немає нікому (D-445 скасовано).
  const showImport = canImport && !readOnly;

  // ⚠ «Validate» ховається в меню лише там, де панель зайнята рішенням
  // погоджувача чи поверненням у роботу (макет: «Reject · More · Approve»,
  // «Return for edits · More»); на чернетці й там, де дій процесу немає
  // (перегляд, закритий період), перевірка лишається видимою.
  const validateVisible =
    eff.submit !== null || (eff.approve === null && eff.reject === null && eff.reopen === null);

  const validateButton = (
    <Button variant="default" loading={validate.loading} onClick={validate.run}>
      {t('document.validate')}
    </Button>
  );

  // ⛔ Одна головна дія (L1): подання або затвердження — ніколи обидві; submitPrimary потрібен і меню нижче.
  const submitPrimary = eff.submit !== null && eff.approve === null;

  // ✎ doc-head-a2 (вада 2): причина недоступності головної дії — та сама, що відмовить сервер: власний перерахунок іде
  // (`ownRecalculationPending`), місяць джерела HSE400 не затверджено, порожні обов'язкові поля шапки (`ECR-HDR-0422`).
  const whyId = useId();
  const submitWait = submitPrimary && eff.submit !== null && !eff.submit.checking ? eff.submit.waitText : null;
  const approveWait = eff.approve !== null ? eff.approve.waitText : null;
  const requiredMissing = submitPrimary && submitWait === null && requiredHeader !== null ? requiredHeader.missing : 0;
  const blockReason =
    submitWait !== null || approveWait !== null ? (
      <span className="ecr-head-block" id={whyId} data-testid="document-head-block-reason">
        {submitWait ?? approveWait}
      </span>
    ) : requiredMissing > 0 && requiredHeader !== null ? (
      <UnstyledButton
        className="ecr-head-link"
        id={whyId}
        data-testid="document-head-fill-required"
        onClick={requiredHeader.reveal}
      >
        {t('document.head.fillRequired', { count: requiredMissing })}
      </UnstyledButton>
    ) : null;

  const items: (JSX.Element | null)[] = [
    validateVisible ? null : (
      <Menu.Item key="validate" disabled={validate.loading} onClick={validate.run}>
        {t('document.validate')}
      </Menu.Item>
    ),
    showImport ? (
      <Menu.Item
        key="import"
        // ⚠ Фокус після перегляду — на «More»: пункт меню на той час розмонтовано.
        onClick={() => openImport.current?.(document.querySelector<HTMLElement>('[data-testid="document-more"]'))}
      >
        {`${t('import.pick')}…`}
      </Menu.Item>
    ) : null,
    ...(canExport
      ? [
          <Menu.Label key="export-label">{t('document.export')}</Menu.Label>,
          ...exportFormatOptions().map((option) => (
            <Menu.Item
              key={`export-${option.value}`}
              onClick={() => startExport.start(option.value)}
              onPointerEnter={() => void loadExportButton()}
            >
              {option.label}
            </Menu.Item>
          )),
        ]
      : []),
    // ✎ fx-doc-workflow-ux AC-0 (A-04): головна дія одна — на поданому аркуші це «Approve»; подання іншого періоду — у «More».
    eff.submit !== null && !submitPrimary ? (
      <Menu.Item
        key="submit-other"
        disabled={eff.submit.checking}
        onClick={eff.submit.run}
        data-testid="document-submit-other"
        data-period-key={eff.submit.periodKey}
      >
        {month.active ? t('document.submit') : submitLabel(eff.submit.periodKey)}
      </Menu.Item>
    ) : null,
    // ✎ doc-head-a2 (вада 8): замість ▾ біля головної дії — інший місяць тут (для клавіатури й рідкісних випадків); пункт лише
    // ВИБИРАЄ місяць (головна кнопка називає його), саму дію людина підтверджує кнопкою, як і доти.
    ...otherMonthItems(month.active, eff, acceptsSubmit),
    actions.recalculate !== null || eff.recall.length > 0 ? <Menu.Divider key="workflow-divider" /> : null,
    actions.recalculate !== null ? (
      <Menu.Item
        key="recalculate"
        disabled={actions.recalculate.loading}
        // RC14-B: поданий сусідній аркуш - пункт лишається, `aria-disabled` + причина замість підказки.
        {...(actions.recalculate.blockedReason !== null ? { 'data-disabled': true, 'aria-disabled': true } : {})}
        onClick={actions.recalculate.run}
        // `UI-41` (пачка batch-3): F9 — та сама дія; клавішу видно й чути і в меню «More».
        aria-keyshortcuts="F9"
        rightSection={<RecalculateKbd />}
        // ✎ ux-typing-1366: назва пункту — лише заголовок, підказка — опис; інакше два блоки склеюються
        // («RecalculateRecalculate…»).
        aria-labelledby="menu-recalculate-title"
        aria-describedby="menu-recalculate-hint"
      >
        <Text size="sm" id="menu-recalculate-title">
          {actions.recalculate.running
            ? t('workflow.recalcRunning')
            : calculationsStale
              ? t('workflow.recalculateCalculations')
              : t('workflow.recalculate')}
        </Text>
        <Text size="xs" c="dimmed" maw={280} id="menu-recalculate-hint">
          {actions.recalculate.blockedReason ?? actions.recalculate.queueText ?? t('workflow.recalculateHint')}
        </Text>
      </Menu.Item>
    ) : null,
    // ✎ PERF-01 (D-564a): «Повний перерахунок» року — лише з правом Calculation.Recalculate (межа — на сервері).
    actions.recalculate?.runFull != null ? (
      <Menu.Item
        key="recalculate-full"
        disabled={actions.recalculate.loading}
        onClick={actions.recalculate.runFull}
        data-testid="document-recalculate-full"
        aria-labelledby="menu-document-recalculate-full-title"
        aria-describedby="menu-document-recalculate-full-hint"
      >
        <Text size="sm" id="menu-document-recalculate-full-title">{t('workflow.recalculateFull')}</Text>
        <Text size="xs" c="dimmed" maw={280} id="menu-document-recalculate-full-hint">
          {t('workflow.recalculateFullHint')}
        </Text>
      </Menu.Item>
    ) : null,
    // ✎ b29 (P-1202-RECALC-FULL-DOC): увесь документ — усі незатверджені аркуші в порядку залежностей; право
    // Calculation.Recalculate (межа — на сервері), затверджені — переліком пропущених.
    actions.recalculate?.runWholeDocument != null ? (
      <Menu.Item
        key="recalculate-whole"
        disabled={actions.recalculate.loading}
        onClick={actions.recalculate.runWholeDocument}
        data-testid="document-recalculate-whole"
        aria-labelledby="menu-document-recalculate-whole-title"
        aria-describedby="menu-document-recalculate-whole-hint"
      >
        <Text size="sm" id="menu-document-recalculate-whole-title">{t('workflow.recalculateWholeDocument')}</Text>
        <Text size="xs" c="dimmed" maw={280} id="menu-document-recalculate-whole-hint">
          {t('workflow.recalculateWholeDocumentHint')}
        </Text>
      </Menu.Item>
    ) : null,
    // ✎ D-6 (п. 4): відкликання — по пункту на кожен місяць, який людина може відкликати («Recall: <місяць>»), окремо
    // від цілі «Approve»: автор не погоджує, і ціль рішення йому нічого не каже.
    ...eff.recall.map((recall) => (
      <Menu.Item
        key={`recall-${String(recall.periodKey ?? 'sheet')}`}
        disabled={actions.stale}
        onClick={recall.ask}
        data-testid="document-recall"
        data-period-key={recall.periodKey ?? undefined}
        aria-describedby={`menu-document-recall-hint-${String(recall.periodKey ?? 'sheet')}`}
      >
        <Text size="sm">{decisionLabel('recall', labelPeriod(recall.periodKey))}</Text>
        <Text size="xs" c="dimmed" maw={280} id={`menu-document-recall-hint-${String(recall.periodKey ?? 'sheet')}`}>
          {t('workflow.recallMenuHint')}
        </Text>
      </Menu.Item>
    )),
  ];

  const rare = [...documentItems, ...publishedItems].filter((item) => item !== null);
  if (rare.length > 0) items.push(<Menu.Divider key="document-divider" />, ...rare);

  // ⛔ Одна головна дія (`L1`): подання або затвердження — ніколи обидві `filled`.
  // ✎ D-441: подання йде в НАЙРАНІШИЙ неподаний період, а не у відкритий, тож на поданому аркуші
  // погоджувач-автор може мати обидві дії: тоді головна — затвердження (воно про те, що на екрані),
  // а подання — другорядною кнопкою поруч.
  const primary =
    eff.submit !== null && submitPrimary ? (
      // ⚠ `variant="filled"` явно: за ним екранний тест рахує головні дії (`L1`).
      <SubmitAction
        submit={eff.submit}
        variant="filled"
        monthFirst={month.active}
        requiredMissing={requiredHeader?.missing ?? 0}
        describedBy={blockReason !== null ? whyId : undefined}
      />
    ) : eff.approve !== null ? (
      <>
        {/* ⛔ `X-05`: `statusSuccess` підібрано до AA 4.5:1 (`theme.ts`, `contrast.test.ts`).
            ✎ D-6: сервер відхилить затвердження цілі (місяць джерела HSE400 не затверджено) — кнопка на місці, але
            недоступна, підказка й опис для читача кажуть чому; ▾ лишається (інший місяць), «Reject» — доступна.
            ⚠ `Hint` завжди (лише `disabled`): умовна обгортка перемонтовувала б кнопку й губила фокус. */}
        <Hint label={eff.approve.blockedReason ?? ''} disabled={eff.approve.blockedReason === null}>
          <Button
            variant="filled"
            color="statusSuccess"
            loading={eff.approve.loading}
            onClick={eff.approve.ask}
            data-testid="document-approve"
            data-period-key={eff.approve.periodKey ?? undefined}
            data-blocked={eff.approve.blockedReason !== null || undefined}
            {...staleProps}
            {...(eff.approve.blockedReason !== null ? { 'data-disabled': true, 'aria-disabled': true } : {})}
            {...(approveWait !== null ? { 'aria-describedby': whyId } : {})}
          >
            {decisionLabel('approve', labelPeriod(eff.approve.periodKey))}
          </Button>
        </Hint>
      </>
    ) : null;

  // ✎ doc-head-a2 (вада 3): попередження — лише коли є причина, кожне з дією.
  // ✎ ux-head-waiting-in-strip: окремого рядка немає — місяці, що чекають ЦЮ людину, позначені в смузі місяців:
  // погоджувач — подані до рішення, виконавець — місяці «треба подати» (його варіанти, що приймають подання).
  const waiting = new Map<number, WaitingKind>();
  if (month.active && !workflowOff) {
    // Може погоджувати цей документ (є що рішати) — лише місяці, що чекають РІШЕННЯ; інакше — місяці, які треба подати.
    const decide = actions.approve?.options ?? [];
    if (decide.length > 0) for (const key of decide) waiting.set(key, 'decide');
    else for (const key of actions.submit?.options ?? []) if (acceptsSubmit(key)) waiting.set(key, 'submit');
  }
  const nextWaiting = nextWaitingOf([...waiting.keys()], month.selected);
  const recalculatedShown =
    recalculatedAfterSubmission && shownStatus === 'Submitted' && (!month.active || shownMonth === periodKey);
  const sourceChangedShown = shownMonth !== null && shownStatus === 'Approved' && sourceChangedMonths.includes(shownMonth);
  const earlierPeriod = eff.submit !== null && !eff.submit.checking ? eff.submit.earlierPeriodKey : null;
  // ✎ doc-head-a2 (огляд L): «Submit <month> first» — лише коли той місяць можна подати: є серед варіантів сервера І його
  // період приймає подання (`SubmissionPeriodSelector.AcceptsSubmission`: Open/Grace) або відкритий для цього документа.
  // Замкнений місяць (`Submittable` у DTO не зважає на стан періоду) — рядок CHECK без дії.
  const earlierSubmittable = earlierPeriod !== null && acceptsSubmit(earlierPeriod);
  const strip = month.active ? (
    <MonthStrip months={actions.monthStates} selected={shownMonth} onSelect={choose} periods={periods} reopened={reopenedMonths} waiting={waiting} next={nextWaiting} />
  ) : null;

  return (
    <>
      <div className="ecr-doc-head" data-testid="document-head" data-year-layout={month.active || undefined}>
      {/* ✎ doc-head-a2 (рядок 1): смуга місяців — у рядку назви документа (місце `strip` у `PageHeader`); без нього — тут. */}
      {strip !== null && (stripSlot === null ? <div className="ecr-head-strip-inline">{strip}</div> : createPortal(strip, stripSlot))}
      <DocumentToolbar
        status={
          <>
            {/* ✎ doc-head-a2 (рядок 2): «<аркуш> · <Місяць YYYY>» + стан, хто · коли, термін, роль; збереження й розрахунок —
                лише коли щось не так (вада «нормальне кричить»). */}
            {shownMonth !== null && !workflowOff && <MonthHead periodKey={shownMonth} status={shownStatus} sheetName={sheetName} />}
            <DocumentSheetBanner
              part="chips"
              documentId={documentId}
              periodKey={periodKey}
              sheetCode={sheetCode}
              sheetCopyId={sheetCopyId}
              state={state}
              lock={lock}
              monthTarget={factTarget}
              canDecide={actions.approve !== null || actions.reject !== null}
              recalculatedAfterInputClosed={recalculatedAfterInputClosed}
              periodAction={periodAction}
              yearLayout={yearLayout}
            />
            {due !== null && <DueText due={due} />}
            {roleLine !== null && <RoleText role={roleLine} />}
            <DocumentSaveState readOnly={readOnly} periodKey={periodKey} quiet />
            {/* ✎ DOCUX L4 (Q2, Q3): стан розрахунку — один чип (застаріло · Recalculate / у черзі / рахується / збій · Retry /
                з проблемами); актуальний без проблем — нічого. Стан — `GET …/calc-status` (сервер), до відповіді — картка. */}
            <Suspense fallback={null}>
              <CalcStatusChip
                documentId={documentId}
                periodKey={periodKey}
                card={{ resultsStale: resultsStale ?? null, resultsStaleSince: resultsStaleSince ?? null }}
                issues={calcIssues}
                issuesPending={calcIssuesPending}
                recalculatedAfterInputClosed={recalculatedAfterInputClosed}
                quiet
                local={{
                  running: actions.recalculate?.running === true && actions.recalculate.queued !== true,
                  queued: actions.recalculate?.queued === true,
                  failed: actions.recalculate?.failed ?? null,
                }}
                recalculate={
                  actions.recalculate === null
                    ? null
                    : { run: actions.recalculate.run, loading: actions.recalculate.loading, blockedReason: actions.recalculate.blockedReason }
                }
              />
            </Suspense>
            {status}
            {/* Задача експорту триває — «Building…» тут, поруч зі станом. */}
            {canExport && startExport.mounted && (
              <Suspense fallback={null}>
                <ExportButton
                  documentId={documentId}
                  periodKey={periodKey}
                  language={language}
                  withTrigger={false}
                  startRef={startExport.ref}
                />
              </Suspense>
            )}
          </>
        }
        // ✎ doc-head-a2: «Issues · Discussion · History» — поруч із діями (порталом інспектора, `headSlots.ts`).
        tools={<div className="ecr-head-tools-inspector" ref={headSlotRef.inspector} />}
        // ✎ fx-sheet-header-ui (людина, live b89): «Discussion · History» — окремим рядом ПІД кнопками дій, праворуч.
        below={<div className="ecr-head-tools-inspector" ref={headSlotRef.inspectorBelow} />}
        more={items}
        primary={primary}
        pending={actionsPending}
        fixedActions
      >
        {/* ✎ doc-head-a2 (вада 2): чому головна дія зараз недоступна — коротко ЛІВОРУЧ від кнопок (і в її описі). */}
        {blockReason}

        {validateVisible && validateButton}

        {/* ⛔ Затвердження і відхилення — пара: «Reject» поруч з «Approve». */}
        {eff.reject !== null && (
          <Button
            color="statusError"
            variant="outline"
            onClick={eff.reject.ask}
            data-testid="document-reject"
            data-period-key={eff.reject.periodKey ?? undefined}
            {...staleProps}
          >
            {decisionLabel('reject', labelPeriod(eff.reject.periodKey))}
          </Button>
        )}

        {/* ⚠ На затвердженому аркуші головної дії немає — повернення в роботу
            (окреме небезпечне право, причина обов'язкова) лишається видимим. */}
        {eff.reopen !== null && (
          <Button
            variant="default"
            onClick={eff.reopen.ask}
            data-testid="document-reopen"
            data-period-key={eff.reopen.periodKey ?? undefined}
            {...staleProps}
          >
            {decisionLabel('reopen', labelPeriod(eff.reopen.periodKey))}
          </Button>
        )}
      </DocumentToolbar>

      {/* ✎ doc-head-a2: рядки під станом — ЛИШЕ коли є причина: підсумок рішення, попередження з дією, «Waiting for you»,
          повернення з причиною і «Reply» (⛔ `F-18`: ЧОМУ тут нічого не змінити — одразу під рядком дій). */}
      <div className="ecr-doc-head-rows" data-testid="document-head-rows">
        {shownResult !== null && (
          <ResultRow>
            <span>
              {shownResult.next === null
                ? t('document.head.approvedDone', { month: periodLabel(shownResult.approved) })
                : t('document.head.approvedNext', { month: periodLabel(shownResult.approved), next: periodLabel(shownResult.next) })}
            </span>
            {canUndoResult && (
              <span className="ecr-head-sig" data-testid="document-head-undo-hint">
                {t('document.head.approvedUndoHint', { month: periodLabel(shownResult.approved) })}
              </span>
            )}
          </ResultRow>
        )}
        {recalculatedShown && (
          <WarnRow
            tone="check"
            kind="recalculatedAfterSubmit"
            text={t('sheet.recalculatedAfterSubmission')}
            action={t('document.head.compareSubmitted')}
            onAction={requestCompareVersions}
          />
        )}
        {sourceChangedShown && (
          <WarnRow
            tone="problem"
            kind="sourceChanged"
            text={t('document.head.sourceChanged')}
            action={t('document.head.reviewChanges')}
            onAction={requestIssuesTab}
          />
        )}
        {/* ⛔ D-441: кнопка подає ВИБРАНИЙ місяць, а раніший неподаний не має загубитися — CHECK із переходом на нього
            (без ▾ біля кнопки: вада 8). */}
        {earlierPeriod !== null && (
          <WarnRow
            tone="check"
            kind="earlierPeriod"
            textTestId="submit-earlier-period"
            text={t('workflow.submitEarlierPeriod', { period: periodLabel(earlierPeriod) })}
            {...(earlierSubmittable
              ? {
                  action: t('document.head.submitEarlierFirst', { month: periodLabel(earlierPeriod) }),
                  onAction: () => (month.active ? choose(earlierPeriod) : eff.submit?.pick(earlierPeriod)),
                }
              : {})}
          />
        )}
        <DocumentSheetBanner
          part="alerts"
          documentId={documentId}
          periodKey={periodKey}
          sheetCode={sheetCode}
          sheetCopyId={sheetCopyId}
          state={state}
          lock={lock}
          // ✎ D-6: річна розкладка — банер місяця (поданий / затверджений), а не «увесь аркуш»; якірний Rejected — свій.
          monthTarget={yearLayout ? actions.monthBanner : undefined}
          canDecide={actions.approve !== null || actions.reject !== null}
          recalculatedAfterInputClosed={recalculatedAfterInputClosed}
          periodAction={periodAction}
          yearLayout={yearLayout}
        />
      </div>
      {/* ✎ fx-dochead-legend-popup (людина 11.12): «Document header» — окремий рядок на всю ширину. */}
      <div className="ecr-head-header-row" data-testid="document-head-header-row" ref={headSlotRef.header} />
      </div>

      {showImport && (
        <Suspense fallback={null}>
          <ImportPanel documentId={documentId} periodKey={periodKey} withTrigger={false} openRef={openImport} />
        </Suspense>
      )}

      {actions.dialogs}
    </>
  );
}

/**
 * «Почати експорт у формат» для пунктів «More», коли сама кнопка експорту — лінивий чанк (`D-132`).
 *
 * ⚠ До першого запуску `ExportButton` не змонтована (стежити ще нема за чим): пункт меню запам'ятовує
 * формат і монтує її, а щойно кнопка покладе свій запуск у `ref` (ефект `ExportButton`), запам'ятований
 * формат іде в нього — рівно один раз. Далі кнопка лишається змонтованою: задача, «Building…» і тост
 * живуть у ній, як і доти.
 */
function useExportStarter(): {
  readonly mounted: boolean;
  readonly ref: { current: ((format: ExportFormat) => void) | null };
  readonly start: (format: ExportFormat) => void;
} {
  const [mounted, setMounted] = useState(false);
  const [state] = useState(() => {
    let current: ((format: ExportFormat) => void) | null = null;
    let queued: ExportFormat | null = null;

    const ref = {
      get current(): ((format: ExportFormat) => void) | null {
        return current;
      },
      set current(next: ((format: ExportFormat) => void) | null) {
        current = next;
        if (next === null || queued === null) return;

        const format = queued;
        queued = null;
        next(format);
      },
    };

    const enqueue = (format: ExportFormat): boolean => {
      if (current !== null) {
        current(format);
        return true;
      }
      queued = format;
      return false;
    };

    return { ref, enqueue };
  });

  return {
    mounted,
    ref: state.ref,
    start: (format) => {
      if (!state.enqueue(format)) setMounted(true);
    },
  };
}

/**
 * «Подати: <період>» (D-441): кнопка називає період, який подасть, — найраніший неподаний Open/Grace.
 * ✎ doc-head-a2 (вада 8): ▾ поруч прибрано — інший місяць вибирають у смузі чи в «More» (`otherMonthItems`).
 */
function SubmitAction({
  submit,
  variant,
  monthFirst = false,
  requiredMissing = 0,
  describedBy,
}: {
  readonly submit: NonNullable<SheetActionsModel['submit']>;
  /** ✎ doc-head-a2: id видимої причини блоку поруч (Hint додає свій опис до цього). */
  readonly describedBy?: string | undefined;
  readonly variant: 'filled' | 'default';
  /** ✎ P-1204-ACTION-BAR-A: місяць уже вибрано зверху — кнопка без його назви. */
  readonly monthFirst?: boolean;
  /**
   * ✎ doc-head-a2 (вада 2): порожніх обов'язкових полів шапки за збереженими значеннями — сервер відмовить (`ECR-HDR-0422`,
   * `RequiredHeaderCheck`); кнопка недоступна, причина — посилання «Fill N required fields» поруч.
   */
  readonly requiredMissing?: number;
}): JSX.Element {
  // ✎ D-441 «миготіння скелета»: аркуш/період щойно змінився, ціль ще від попереднього (`submit.checking`) —
  // кнопка лишається ТІЄЮ САМОЮ (той самий текст і ширина: «More» не рухається), але недоступна: `aria-disabled`
  // + `data-disabled` (не `disabled`: фокус і наведення лишаються) і підказка «Loading…» в описі; клік гаситься,
  // а `run` моделі й сам нічого не шле. ⚠ `Hint` — завжди (лише `disabled`), а не умовна обгортка: та
  // перемонтовувала б кнопку при кожному перемиканні, і фокус клавіатури падав би на `body` (WCAG 2.4.3).
  // ⚠ `data-period-key` — лише підтверджена ціль: під час перевірки атрибута немає.
  const checking = submit.checking;
  // ✎ D-6 (п. 11): сервер відхилить подання цього періоду (місяць джерела HSE400 не затверджено, іде власний перерахунок) —
  // кнопка на місці, але недоступна, а підказка (і опис для читача) каже чому.
  const blockedByServerRule = !checking && submit.blockedReason !== null;
  const blockedByHeader = !checking && !blockedByServerRule && requiredMissing > 0;
  const blocked = blockedByServerRule || blockedByHeader;
  const inert = checking || blocked;
  const reason = blockedByServerRule
    ? (submit.blockedReason ?? '')
    : blockedByHeader
      ? t('document.head.fillRequiredHint', { count: requiredMissing })
      : t('common.loading');
  return (
    <Hint label={reason} disabled={!inert}>
      <Button
        variant={variant}
        loading={submit.loading}
        onClick={inert ? (event: MouseEvent<HTMLButtonElement>) => event.preventDefault() : submit.run}
        data-disabled={inert}
        aria-disabled={inert || undefined}
        aria-busy={checking || undefined}
        aria-describedby={inert ? describedBy : undefined}
        data-testid="document-submit"
        data-period-key={checking ? undefined : submit.periodKey}
        data-checking={checking || undefined}
        data-blocked={blocked || undefined}
        data-blocked-by={blockedByHeader ? 'requiredHeader' : blockedByServerRule ? 'server' : undefined}
      >
        {monthFirst ? t('document.submit') : submitLabel(submit.periodKey)}
      </Button>
    </Hint>
  );
}

const NoPeriods: readonly HeadPeriod[] = [];
const NoMonths: readonly number[] = [];

/** Дії над місяцем, що лишилися після вибору місяця смугою (річна розкладка) чи без неї. */
interface MonthTargets {
  readonly submit: SheetActionsModel['submit'];
  readonly approve: SheetActionsModel['approve'];
  readonly reopen: SheetActionsModel['reopen'];
}

/**
 * ✎ doc-head-a2 (вада 8): «Submit another month» / «Approve or return another month» у «More» замість ▾ біля головної дії —
 * лише поза річною розкладкою (там місяць вибирають у смузі). Пункт ВИБИРАЄ місяць (той самий `pick`, що доти ▾); головна
 * кнопка називає його, а дію людина підтверджує нею.
 */
function otherMonthItems(yearStrip: boolean, eff: MonthTargets, acceptsSubmit: (key: number) => boolean): JSX.Element[] {
  if (yearStrip) return [];
  const items: JSX.Element[] = [];
  const submit = eff.submit;
  const submitOthers =
    submit === null || submit.checking ? [] : submit.options.filter((key) => key !== submit.periodKey && acceptsSubmit(key));
  if (submit !== null && submitOthers.length > 0) {
    items.push(<Menu.Label key="submit-other-label">{t('document.head.more.submitOther')}</Menu.Label>);
    for (const key of submitOthers) {
      items.push(
        <Menu.Item key={`submit-pick-${String(key)}`} onClick={() => submit.pick(key)} data-testid="document-submit-pick" data-period-key={key}>
          {periodLabel(key)}
        </Menu.Item>,
      );
    }
  }
  const approve = eff.approve;
  const reopen = eff.reopen;
  const approveOthers = approve === null ? [] : approve.options.filter((key) => key !== approve.periodKey);
  const reopenOthers = reopen === null ? [] : reopen.options.filter((key) => key !== reopen.periodKey);
  if (approveOthers.length + reopenOthers.length > 0) {
    items.push(<Menu.Label key="decide-other-label">{t('document.head.more.decideOther')}</Menu.Label>);
    for (const key of approveOthers) {
      items.push(
        <Menu.Item key={`approve-pick-${String(key)}`} onClick={() => approve?.pick(key)} data-testid="document-approve-pick" data-period-key={key}>
          {decisionLabel('approve', key)}
        </Menu.Item>,
      );
    }
    for (const key of reopenOthers) {
      items.push(
        <Menu.Item key={`reopen-pick-${String(key)}`} onClick={() => reopen?.pick(key)} data-testid="document-reopen-pick" data-period-key={key}>
          {decisionLabel('reopen', key)}
        </Menu.Item>,
      );
    }
  }
  return items;
}
