import { lazy, memo, Suspense, useCallback, useDeferredValue, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import { ActionIcon, Badge, Button, Group, Popover, Stack, Text } from '@mantine/core';
import { useMediaQuery } from '@mantine/hooks';
import { RevoGrid } from '@revolist/react-datagrid';
import { RevoGridDefaults } from './revoGridDefaults';
import type { ColumnRegular } from '@revolist/revogrid';
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import type { UseQueryResult } from '@tanstack/react-query';
import { apiFetch, EcrApiError, isSessionClosed, type RequiredInputCell } from '@/api/client';
import {
  PagedFromRows,
  fetchTableSlice,
  fetchTableSliceHead,
  fetchTableSlicePaged,
  fetchTableSliceRest,
  headCoversSlice,
} from './sliceFetch';
import { tableStatusKey } from '@/features/documents/tableStatusKey';
import { SliceHeadPreview } from './SliceHeadPreview';
import { queryKeys } from '@/api/queryKeys';
import type {
  CellConflictDto,
  ColumnDto,
  RegistryEntryDto,
  TableSliceDto,
  UnitRef,
} from '@/api/types';
import { useColumnWidths } from '@/features/preferences/columnWidthsSync';
import { useFrozenColumns } from '@/features/preferences/frozenColumnsSync';
import { applyFrozenColumns, defaultFrozenCount, frozenProbesOf, resolveFrozenCount } from './frozenColumns';
import { cellAppearanceClassOf, cellAppearanceOf, withExplicitTextColour } from './cellAppearance';
import { cellFormatOf, withCellFormat } from './conditionalAppearance';
import type { ColourTarget } from './CellColorMenu';
import './cellColorMenuBar.css';
import { useCellStyles } from './useCellStyles';
import { OptimisticMaxCells, areaChunks, areaOf, colourableCells, headerStyleProps, scopeRange, userStyleOf, withRowStyle, withUserStyle, type StyleScope } from './userCellStyle';
import { cellDisplayMemo, cellText, isNumericColumn, isTextColumnType, sameColumnValue } from './cellValue';
import { columnIndexOf, rowIndexOf } from './rowIndex';
import { planPaste, type PasteRejection } from './clipboard';
import { parseClipboard, toClipboard } from './tsvClipboard';
import {
  asShownStep,
  captureEdit,
  captureOverInFlight,
  coerce,
  revertStep,
  revertsToSaved,
  valueOf,
  withKnownVersions,
} from './edits';
import { NumericTypes, numericInputProblem, showNumericProblem } from './numericInput';
import { captureRange, isRangeEdit, type RangeEditDetail } from './rangeEdit';
import { hasCurrentVersion, type OpenConflict } from './conflictModel';
import { cellStateClass, cellStateOf, gridReadOnlyFor, rowsLockedBySheet, sheetLockClass, type LocalCellFlags } from './cellState';
import { isMissingColumns, isSliceEmpty } from './emptiness';
import { columnWidth, fitRowLabelWidth, stepRowLabelWidth, widthsFromEvent } from './columnWidths';
import { createLookupCellEditor, lookupCellDisplay, lookupIdOfText } from './LookupCellEditor';
import { entriesOfLevel, sharedLookupLevel } from './lookupLevel';
import { unlistedIdsOf, unlistedLabelsOf, useUnlistedLookupDetails } from './unlistedLookupEntries';
import { boolCellDisplay, createBoolCellEditor } from './BoolCellEditor';
import { createUnitCellEditor, unitCellDisplay, unitIdOfCode } from './UnitCellEditor';
import { createDateCellEditor } from './DateCellEditor';
import { roundToScale, type RoundedCell } from './rounding';
import {
  addRowDenialOf,
  cellKey,
  cellsNeedingConfirmation,
  confirmationOf,
  decide,
  guardOf,
  rowKeyOfCellKey,
  denyText,
} from './permissions';
import { markConfirmed } from './confirmedEdits';
import {
  annotateOverrideHistory,
  historyWriteOf,
  manualCellHint,
  manualCellOf,
  overrideIntentOf,
  manualIndexOf,
  restorableCellsIn,
  splitOverrideEdits,
} from './formulaOverride';
import {
  isPiManual,
  loadedPiText,
  overrideKindOf,
  piSourceOf,
  restoreLabelOf,
  usePiText,
  type OverrideKind,
  type PiText,
} from './piCells';
import { calcErrorHint, calcErrorOf } from './calcError';
import { markOverrideReason, overrideReasonOf, previousOverrideReasonOf } from './overrideReasons';
import {
  publishTableAttention,
  requestAttentionFocus,
  rowAttentionReason,
  rowLookupProblemsOf,
  rowWarningFocusKey,
  rowWarningsOf,
  tableAttentionOf,
  useRowFindings,
  type RowLookupProblem,
} from './rowAttention';

/**
 * ✎ D-461: крок історії зі станом «ручне значення / формула» до й після (`annotateOverrideHistory`) — Undo/Redo
 * відтворюють саме стан комірки формули, а не лише число.
 */
function withOverrideHistory<S extends { edits: CellEdit[] }>(
  slice: TableSliceDto,
  tableInstanceId: number,
  periodKey: number,
  step: S,
  revert = false,
): S {
  if (slice.formulaOverride?.canOverride !== true) return step;

  const pending = pendingSlice(tableInstanceId, periodKey);

  return {
    ...step,
    edits: annotateOverrideHistory(
      slice,
      step.edits,
      {
        held: (cell) => pending.get(pendingCellKey(cell)),
        reason: (cell) => overrideReasonOf(tableInstanceId, periodKey, cell),
        previousReason: (cell) => previousOverrideReasonOf(tableInstanceId, periodKey, cell),
      },
      revert,
    ),
  };
}

// ✎ D-461: діалог причини ручного значення — лінивим модулем (`D-132`): потрібен лише тоді, коли людина справді
// замінює формулу.
const ConflictPanel = lazy(async () => ({ default: (await import('./ConflictPanel')).ConflictPanel }));
const FormulaOverrideReasonDialog = lazy(() => import('./FormulaOverrideReasonDialog'));
// ⛔ Бюджет чанка сітки: рідкісні діалоги й вміст меню «View ▾» — окремими чанками.
const GridDialogs = lazy(() => import('./GridDialogs'));
const GridViewMenu = lazy(() => import('./GridViewMenu'));
const SaveErrorAlert = lazy(async () => ({ default: (await import('./GridNoticeBlocks')).SaveErrorAlert }));
const RoundedNotice = lazy(async () => ({ default: (await import('./GridNoticeBlocks')).RoundedNotice }));
const PatchNoticesAlert = lazy(async () => ({ default: (await import('./GridNoticeBlocks')).PatchNoticesAlert }));
const NoReasons: readonly RejectedCellReason[] = [];
// ✎ D-603: «Прив'язати до PI…» — хост діалогу вантажиться з першим натисканням.
const GridBindingHost = lazy(() => import('@/features/piBinding/GridBindingHost'));
// ✎ doc-header-1366-4 (бюджет PSS-20, чанк RowLockDialog тягне сітку): палітра кольорів - лінивим модулем; на час завантаження -
// заглушка тієї ж розмітки й розміру (кнопки неактивні), тож панель не стрибає. Завантаження стартує при монтуванні сітки.
const RequiredInputsBlockedAlert = lazy(async () => ({ default: (await import('./requiredInputsAlert')).RequiredInputsBlockedAlert }));
const loadCellColorMenu = () => import('./CellColorMenu');
const CellColorMenu = lazy(async () => ({ default: (await loadCellColorMenu()).CellColorMenu }));

function CellColorMenuPlaceholder({ scope }: { scope: StyleScope }): JSX.Element {
  return (
    <div className="ecr-cell-color-menu" aria-hidden="true">
      <select className="ecr-cell-color-scope" disabled value={scope} onChange={() => undefined}>
        <option value="selection">{t('grid.cellColor.scope.selection')}</option>
        <option value="row">{t('grid.cellColor.scope.row')}</option>
        <option value="column">{t('grid.cellColor.scope.column')}</option>
        <option value="table">{t('grid.cellColor.scope.table')}</option>
      </select>
      <Button variant="default" data-disabled>
        {t('grid.cellColor.fill')}
      </Button>
      <Button variant="default" data-disabled>
        {t('grid.cellColor.text')}
      </Button>
    </div>
  );
}
import { markSliceHidden, takeMissedInvalidation } from './sliceCache';
import { useHeldWhileEditing } from './heldWhileEditing';
import { installGridKeyNav, pageRowsOf, type GridExtent } from './gridKeyNav';
import { UndoStack, type CellEdit } from './undo';
import {
  buildRequest,
  moreConflictsOf,
  useCellPatch,
  useRecalculationStatus,
  settleRecalculation,
  type PendingEdit,
} from './useCellPatch';
import {
  noteBusyRetryResolved,
  holdRejectedEdits,
  isBusyRetryWaiting,
  noteSaveSucceeded,
  registerSliceSaver,
  scheduleAutosave,
  useBusyRetryWaiting,
  useFailedSave,
} from './autosave';
import { beginInFlight, deferUntilInFlightSettles, inFlightEdit, splitByInFlight } from './inFlightEdits';
import { saveInParts, type PartResult } from './patchParts';
import { createGridRowsCache, RowLabelProp, rowLabelOf, type GridRow } from './gridRowModels';
import { GridAriaPlugin } from './gridAria';
import { attachStickyGroupLabels, withHeaderGroups } from './headerGroups';
import { mergePatchNotices, type PatchNotice } from './patchNotices';
import { dedupeRequiredInputs } from './requiredInputsDedupe';
import {
  needsInputByColumn,
  needsInputCells,
  needsInputInfoCells,
  needsInputInfoMap,
  needsInputMaps,
  type NeedsInputCell,
  type NeedsInputSources,
} from './needsInput';
import { clearNeedsInput, installNeedsInputKeys, publishNeedsInput, stepNeedsInput, useNeedsInputEmphasis } from './needsInputStore';
import { useNoticeHost } from '@/features/documents/notices/noticeStore';
import { useOpenStatus } from '@/features/documents/notices/useOpenStatus';
import { NoticeRow } from '@/features/documents/notices/NoticeRow';
import { NeedsInputCounter } from './NeedsInputCounter';
import { getRequiredInputs, requiredInputsKey } from './requiredInputsServer';
import { calculationIssuesKey, calculationIssuesYearKey, getCalculationIssues } from '@/features/calculationIssues/api';
// ⚠ Ключ комірки СХОВИЩА під власним іменем: у цьому файлі вже є `cellKey`
// з `permissions.ts`, і хоч обидва дають `rowKey:columnCode`, ключем мапи
// правок має бути рівно той, яким її будує сам сховищний модуль.
import {
  cellKey as pendingCellKey,
  discardPendingEdit,
  discardPendingRows,
  pendingSlice,
  putPendingEdit,
  putPendingEdits,
  markPendingRejected,
  usePendingRejections,
  usePendingSlice,
} from './pendingStore';
import { rowDisplayName } from '@/features/permits/history/rowName';
import { installF2Edit } from './f2Edit';
import { installEnterKeyCompat } from './keyboardCompat';
import {
  deferWhileCommitting,
  installCopyDefer,
  installKeyCommitGate,
  isInCellEditor,
} from './keyCommitGate';
import { gridShortcut } from './shortcutKey';
import { trackEditorTouched, type EditorTouched } from './editorTouched';
import { installBodyPasteRedirect } from './bodyPaste';
import {
  TableCornerAnchor,
  clampSelection,
  trackFocusedCell,
  trackSelection,
  type GridSelection,
} from './selection';
import { publishFocus } from './focusStore';
import { publishSelection, useSelectedRange } from './selectionStore';
import {
  NavigationHighlightMs,
  cellCoordinateOf,
  completeCellNavigation,
  requestCellNavigation,
  revealGridCell,
  type CellNavigationRequest,
} from './cellNavigation';
import { GridFormulaBar } from './GridFormulaBar';
import { GridStatusBar } from './GridStatusBar';
import { useOutOfWindowMarks } from './outOfWindowMarks';
import {
  columnTotals,
  isTotalableColumn,
  totalOfColumn,
  isTotalsRow,
  totalsRow,
  type ColumnTotal,
  type GridTotalsRow,
} from './gridTotals';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showWarning } from '@/shared/ui/notify';
import {
  computedEditsOf,
  deniedCellReasons,
  deniedCountOf,
  refusalText,
  rejectedCellReasons,
  type RejectedCellReason,
} from './saveErrors';
import { useAddRow } from './useAddRow';
import { DeleteRowControl } from './DeleteRowControl';
import { useRowHeight } from '@/shared/theme/preferences';
import { t } from '@/shared/i18n';
import { useMonthColumnMonths, useMonthColumnStatuses, type MarkedMonthStatus } from '@/features/grid/monthColumnStatus';
import { formatPeriodKey } from '@/shared/format/periodKey';
import { pickDecisionMonth, useDecisionView, type DecisionView } from '@/features/workflow/decisionTarget';
// ⚠ Порядок стилів збережений: `cell-states.css` (раніше — у `App.tsx`) іде
// РАНІШЕ за `cellEditors.css`, як і було в єдиному бандлі. Причина, чому файл
// тут, а не у вхідному чанку, — бюджет маршруту (`D-132`).
import '@/shared/theme/cell-states.css';
import './cellEditors.css';
import './headerGroups.css';
import './frozenColumns.css';
import './gridToolbar.css';

/** ✎ AC-5 п.4: з цієї ширини вікна «Delete row» і «Lock rows» — у меню «⋯». */
export const NarrowToolbarQuery = '(max-width: 1100px)';
export const PanelNarrowQuery = '(min-width: 1181px) and (max-width: 1800px)';

/** Відкритий інспектор або Discussion: позначки `data-inspector-open` / `data-discussion-open` на `<body>`. */
function useSidePanelOpen(): boolean {
  const read = (): boolean => document.body.hasAttribute('data-inspector-open') || document.body.hasAttribute('data-discussion-open');
  const [open, setOpen] = useState(read);
  useEffect(() => {
    const observer = new MutationObserver(() => setOpen(read()));
    observer.observe(document.body, { attributes: true, attributeFilter: ['data-inspector-open', 'data-discussion-open'] });
    setOpen(read());

    return () => observer.disconnect();
  }, []);

  return open;
}
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { LookupEntriesStaleTimeMs } from '@/features/registries/api';
import {
  documentLookupTargetsQuery,
  isPermitTarget,
  lookupTargetsQuery,
  useLookupTargetsSource,
} from '@/features/registries/lookupTargets';
import { splitTargetOfEditStart, withPermitMarks } from '@/features/permits/history/gridPermitMarks';
import { NoPermitMarks, permitGridMarksOf, splitRefusalOf, type SplitRefusal } from '@/features/permits/history/splitModel';
import { requestCellSplit } from '@/features/permits/history/splitRequest';
import { usePermitHistory } from '@/features/permits/history/usePermitHistory';
import { localized } from '@/shared/i18n/localized';
import { withRowLockMarks } from '@/features/rowLocks/gridRowLockMarks';
import { RowLockControl } from '@/features/rowLocks/RowLockControl';
import { activeLocksByRow, belongsTo } from '@/features/rowLocks/rowLockModel';
import { useRowLocks } from '@/features/rowLocks/useRowLocks';
import { gridBindingTargetOf, PiBindPermission } from '@/features/piBinding/gridBindingTarget';
import type { GridBindingRequest } from '@/features/piBinding/GridBindingHost';
import { can, MeQueryKey, type MeDto } from '@/shared/session/useSession';
import { GridHeight } from '@/features/grid/gridFitHeight';
import { TableQueryBar } from './TableQueryBar';
import { useTableQueryState } from './tableQueryState';
import { useTableQueryView } from './useTableQueryView';
import { countNonMatching, nextSort, type QueryContext } from './tableQuery';

/** Властивості grid. */
interface DocumentGridProps {
  /** Документ. */
  documentId: number;
  /** Екземпляр таблиці. */
  tableInstanceId: number;
  /** Визначення таблиці — ключ ширин колонок (`D-201`). */
  tableDefId: number;
  /** Ключ періоду. */
  periodKey: number;
  /**
   * Аркуш таблиці — ключ статусів місячних колонок (D-441, `useMonthColumnStatuses`). Не задано — колонки
   * без позначок (сітка поза сторінкою документа).
   */
  sheetDefId?: number;
  /** ✎ RS: копія аркуша (ключ статусів місячних колонок копії); не задано/`null` — оригінал. */
  sheetCopyId?: number | null;
  /**
   * ✎ B139 (B75): коди аркуша й таблиці — адреса блокувань рядків (`RowLockDto.sheetCode`/`tableCode`). Не задано
   * (сітка поза сторінкою документа) — блокувань не питаємо, значків і кнопок блокування немає.
   */
  sheetCode?: string;
  tableCode?: string;
  /**
   * Останній день періоду документа (`PeriodDto.periodEnd`, `YYYY-MM-DD`) —
   * `asOf` темпоральних Lookup-довідників комірок (ФВ-8.5). `null` — календар
   * проєкту ще не завантажено (або сітка поза сторінкою документа): тоді
   * темпоральний довідник не питається зовсім.
   *
   * ⛔ Дата приходить із сервера, а не виводиться з `periodKey` (D1-02): раніше
   * тут стояла арифметика `YYYYMM`, і для квартального Q2 (202602) пікер питав
   * довідник на 28.02 замість 30.06, а для річного 2026 — на 31.01 замість
   * 31.12. PATCH комірки при цьому звіряв чинність на справжній `PeriodEnd`, і
   * вибране зі списку значення відхилялося (`PeriodKey.cs` прямо забороняє
   * виводити місяць з ключа).
   */
  periodEnd?: string | null;
  /** Чи доступне редагування на рівні всієї таблиці. */
  readOnly: boolean;

  /**
   * ✎ D-442: стан аркуша. Затверджений — «лише читання» без штриховки (`sheetLockClass`, замок лишається);
   * поданий і затверджений — без додавання й видалення рядків (`rowsLockedBySheet`): погоджувач править
   * лише значення. Не задано — як доти.
   */
  sheetState?: string | undefined;

  /**
   * Чи додає рядки користувач.
   *
   * ⛔ Відповідь ДОМЕНУ, а не режим таблиці. Складати `Dynamic || Mixed` на
   * клієнті означало б завести друге визначення того самого правила — і воно
   * вже одного разу розійшлося саме з собою всередині сервера, коштувавши
   * режиму `Mixed` цілком (`A7-41`).
   */
  allowsDynamicRows: boolean;

  /** Стеля кількості рядків; `null` — без стелі. */
  maxDynamicRows: number | null;

  /**
   * Запит переходу до комірки цієї таблиці (`ФВ-5.6`); `null` — немає.
   *
   * ⚠ Приходить від `SheetTables` лише ЦІЛЬОВІЙ сітці: решта сіток аркуша не
   * перемальовуються від кліку по зауваженню чужої таблиці.
   */
  navigateTo?: CellNavigationRequest | null;

  /**
   * Сітка змонтована, але прихована (`C1-01`): режим «одна таблиця», вибрано іншу таблицю.
   *
   * ⚠ Прихований зріз не перезапитується після перерахунку чи імпорту — лише стає застарілим
   * (`markSliceHidden`), а дочитується в мить, коли сітку знову покажуть.
   */
  hidden?: boolean;
}

/**
 * Чи є в зрізі хоч один рядок із власним підписом.
 *
 * ⛔ Колонка підпису з'являється лише тоді, коли підписи справді є. У таблиці
 * з динамічними рядками (`RowMode` дозволяє додавати свої) підписів немає за
 * побудовою — `Label` там `null` на кожному рядку, — і колонка з самими
 * технічними ключами відбирала б ширину в даних, нічого не пояснюючи.
 */
function hasRowLabels(slice: TableSliceDto): boolean {
  return slice.rows.some((row) => row.label !== null && row.label.length > 0);
}

/**
 * Переводить індекс колонки СІТКИ (те, що несуть події RevoGrid і читає
 * `selection.ts` — `GridSelection.anchor.columnIndex`, `SelectionRange.from/
 * toColumn`) в індекс колонки ДАНИХ (`data.columns`, тобто `slice.columns`).
 *
 * ⛔ Коли є підписи рядків, `gridColumns` (нижче) вставляє колонку
 * `RowLabelProp` ПЕРШОЮ — і зсуває решту колонок на одну позицію праворуч.
 * `selection.ts` про це не знає навмисно (модуль розбирає сиру подію, без
 * контексту зрізу — див. коментар над `FocusedCell`): `columnIndex`/`x`/`x1`
 * там — координати у ВІДРЕНДЕРЕНИХ колонках. Без цього перетворення
 * `onPaste`/`onCopy` на будь-якій таблиці з підписами рядків (практично всі
 * форми з фіксованими рядками) працюють зі зсувом на одну колонку праворуч:
 * та сама категорія дефекту, що аудит §10.1 уже закривав для якоря рядка.
 *
 * @returns Індекс у `data.columns`, кламплений до 0. Колонка підпису сама —
 * `readonly`, тож для неї немає відповідного індексу в `data.columns`; кут
 * `gridColumnIndex === 0` (сама колонка підпису, коли підписи є) зводиться до
 * першої колонки ДАНИХ, а не до від'ємного індексу — так вставка в підпис
 * мовчки нічого туди не пише (`planPaste` однаково працює лише з кодами
 * `data.columns`), а копіювання з діапазону, що зачіпає підпис, не тягне за
 * собою зайву колонку даних за межею вибраного.
 */
function dataColumnIndexOf(gridColumnIndex: number, data: TableSliceDto): number {
  return hasRowLabels(data) ? Math.max(0, gridColumnIndex - 1) : gridColumnIndex;
}

/**
 * Ширина колонки підпису за замовчуванням.
 *
 * ⚠ Ширша за колонку даних (`DefaultColumnWidth`), бо несе не число, а назву
 * показника — «Валові викиди діоксиду вуглецю» не вміщується в ширину, якої
 * вистачає на `1 234,56`. Оператор може змінити її, і зміна зберігається тим
 * самим механізмом, що й для решти колонок.
 */
const RowLabelColumnWidth = 260;

const NoGroupCounts: ReadonlyMap<string, { readonly shown: number; readonly total: number }> = new Map();

/** Поправки ARIA поверх вбудованого `WCAGPlugin` (див. `gridAria.ts`). Масив стабільний: новий на кожен рендер перестворював би плагіни. */
const GridPlugins = [GridAriaPlugin];

/**
 * `combine` для `useQueries` записів Lookup-довідників: паралельні масиви за
 * індексом довідника. Модульна функція — стабільне посилання, тож TanStack не
 * перераховує результат без зміни даних, а `replaceEqualDeep` лишає масиви
 * `data`/`isPending` тими самими обʼєктами, поки їхній вміст не змінився.
 */
function combineLookupEntries(results: UseQueryResult<RegistryEntryDto[]>[]): {
  data: (RegistryEntryDto[] | undefined)[];
  isPending: boolean[];
  error: Error | null;
  refetch: UseQueryResult<RegistryEntryDto[]>['refetch'][];
} {
  return {
    data: results.map((result) => result.data),
    isPending: results.map((result) => result.isPending),
    error: results.find((result) => result.error !== null)?.error ?? null,
    refetch: results.map((result) => result.refetch),
  };
}

/**
 * Довідники, для яких сервер вимагав `asOf`, хоч у переліку вони нетемпоральні (D1-06): частини композиції з
 * темпоральним батьком. Модульний, а не стан сітки: на документі до 91 таблиці ділять довідник, і кожна не має
 * наново отримувати ту саму відмову.
 */
const asOfRequiredCodes = new Set<string>();

/** Забуває запам'ятоване «довідник вимагає asOf» (для тестів). */
export function forgetAsOfRequired(): void {
  asOfRequiredCodes.clear();
}

/** `422` «asOf обов'язковий» (`ECR-REQ-0422`, `err.ECR-REQ-0422.asOfRequired`). */
function isAsOfRequired(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.errorCode === 'ECR-REQ-0422' &&
    error.problem.extensions2?.['messageKey'] === 'err.ECR-REQ-0422.asOfRequired'
  );
}

/**
 * Grid-редактор документа.
 *
 * Обов'язкові можливості (`B21` §12, критерії FQ-1):
 *  1. навігація клавіатурою як в Excel: Tab / Enter / стрілки / Home-End / Ctrl+стрілки;
 *  2. виділення діапазону мишею, Shift+стрілки, Ctrl+A;
 *  3. **вставка з Excel**: Ctrl+V багатоклітинного буфера з правильним розбором
 *     роздільників і десяткової коми;
 *  4. копіювання у форматі, який Excel приймає;
 *  5. fill-handle (протягування);
 *  6. **Undo/Redo ≥50 кроків** у межах таблиці;
 *  7. віртуалізація: 5000 рядків без просідання;
 *  8. права по комірках із візуальним відрізненням.
 *
 * ⚠ Пункти 1, 2, 5 і 7 забезпечує RevoGrid; пункти 3, 4, 6 і 8 — наш код, і
 * саме вони винесені в чисті модулі `clipboard.ts`, `undo.ts`,
 * `permissions.ts`. Це не стиль: undo потребує **власної моделі команд**, і
 * саме на ній ламається більшість grid-бібліотек.
 *
 * ⛔ Поведінка вставки в read-only комірки визначена **до** реалізації: якщо у
 * вставленому діапазоні є заборонені комірки — **відхиляється весь батч**, і
 * користувач бачить перелік заборонених. Часткове застосування заборонене на
 * рівні API (B04 §2.3), і UI не має його імітувати.
 */
export function DocumentGridView(props: DocumentGridProps): JSX.Element {
  const {
    documentId,
    tableInstanceId,
    tableDefId,
    periodKey,
    sheetDefId,
    sheetCopyId = null,
    sheetCode,
    tableCode,
    periodEnd = null,
    readOnly: pageReadOnly,
    sheetState,
    allowsDynamicRows,
    maxDynamicRows,
    navigateTo = null,
    hidden = false,
  } = props;
  const rowsReadOnly = pageReadOnly || rowsLockedBySheet(sheetState);

  // ✎ debts-1216-perf: таблиця, що вміщається в перший екран (стан таблиць уже прочитано деревом), — перший екран і є зрізом
  // цілком: два однакові запити паралельно лише ділили сервер (Land: 2 × 387 КБ на відкритті). Тоді — лише зріз.
  const statusClient = useQueryClient();
  const headIsWhole =
    sheetCopyId === null && headCoversSlice(statusClient.getQueryData(tableStatusKey(documentId, periodKey)), tableDefId);
  const headKey = ['table-slice-head', tableInstanceId, periodKey] as const;

  const slice = useQuery({
    // ⚠ Період лишається в КЛЮЧІ КЕШУ, але не в адресі. Екземпляр таблиці
    // існує на кожен період окремо (R-A6), тобто `tableInstanceId` уже
    // визначає період однозначно — і сервер бере його звідти.
    queryKey: ['table-slice', tableInstanceId, periodKey],

    // Perf: див. `applySliceCachePolicy` — `replaceEqualDeep` на мапах у десятки тисяч ключів = O(n²). Задано і тут,
    // щоб не залежати від дефолтів клієнта (тестові клієнти без політики).
    structuralSharing: false,

    // ⛔ `?periodKey=` тут був, і сервер його НЕ ЧИТАВ: у дії немає такого
    // параметра взагалі. Шкоди він не завдавав лише випадково — бо
    // збігався з періодом екземпляра. Але виглядав як обіцянка: читач
    // припускав, що період можна задати, а інший період мовчки дав би ті
    // самі дані (`A7-48`). Ловить це сторож параметрів запиту.
    // ✎ perf-open (all1217): ПЕРШЕ читання таблиці з додаваними рядками — спершу перший екран (`?rows=N`), потім, лише якщо
    // таблиця більша, зріз цілком. Доти обидва запити йшли ПАРАЛЕЛЬНО: на копії live перший екран HSE401 сам — ~0,2–0,3 с,
    // а поруч зі зрізом цілком — ~1–3,5 с (ділили сервер і з'єднання браузера), а таблиця, що вміщалась у перший екран, коли
    // стан таблиць ще не прийшов (Land 3 рядки × 439 колонок), читалась двічі. Перший екран, що вміщає всю таблицю
    // (`totalRows` ≤ рядків), — і є зрізом цілком: той самий обробник, ті самі права (`TableSliceHeadTests`). Перечитування
    // (дані вже в кеші) — одним запитом, як і доти.
    // ✎ perf-open (all1217): більша за перший екран таблиця — далі СТОРІНКАМИ паралельно (`fetchTableSliceRest`), а не
    // одним запитом на весь зріз: сервер на запит робить роботу лише своєї сторінки. Перечитування таблиці, що вже
    // більша за сторінку, — теж сторінками (`fetchTableSlicePaged`). Сторінки не зійшлися — зріз цілком, як доти.
    // ✎ perf-open (all1217): сторінки — лише від `PagedFromRows` рядків; менша таблиця — рештою ОДНИМ запитом (процесорний
    // час сервера на відкриття не росте).
    queryFn: async () => {
      const cached = statusClient.getQueryData<TableSliceDto>(['table-slice', tableInstanceId, periodKey]);
      if (allowsDynamicRows && !hidden && !headIsWhole && cached === undefined) {
        // Перший екран не прочитався — зріз цілком, як і без нього (його відмову, якщо вона та сама, покаже зріз).
        const first = await fetchTableSliceHead(documentId, tableInstanceId).catch(() => undefined);
        if (first !== undefined && first.totalRows <= first.slice.rows.length) return first.slice;
        if (first !== undefined) {
          statusClient.setQueryData(headKey, first);
          return fetchTableSliceRest(documentId, tableInstanceId, first);
        }
      }

      if (cached !== undefined && cached.rows.length >= PagedFromRows) return fetchTableSlicePaged(documentId, tableInstanceId);
      return fetchTableSlice(documentId, tableInstanceId);
    },
  });

  // ✎ perf-doc93: перший екран таблиці з додаваними рядками (HSE401 — 6 430 рядків, ~2,7 с на зріз цілком), поки зрізу
  // цілком ще немає. Фіксовані таблиці обмежені шаблоном — їм вистачає одного запиту.
  // ⛔ Лише показ (`SliceHeadPreview`): усе, що рахує, правиться чи шукає, чекає зрізу цілком.
  // ✎ perf-open (all1217): перший екран читає сам `queryFn` зрізу (вище); тут — лише його кеш для показу.
  const head = useQuery({
    queryKey: headKey,
    queryFn: () => fetchTableSliceHead(documentId, tableInstanceId),
    enabled: false,
    structuralSharing: false,
    staleTime: Infinity,
    gcTime: 0,
  });

  // ✎ D-461: «Лише рядки з ручними значеннями». Індекс ручних комірок — раз на зріз (не на кожен рендер і не на
  // комірку); фільтр — ПОГЛЯД на зріз (`view`), а не другий кеш: усе, що адресує рядки індексом (виділення,
  // вставка, колір, «Повернути формулу», перехід), працює з тими самими рядками, що їх показує сітка. Запис —
  // за `rowKey`, тож прихованих рядків він не зачіпає. Без ручних комірок фільтр не діє.
  const [manualOnly, setManualOnly] = useState(false);
  const fullSlice = slice.data;
  const manualIndex = useMemo(() => manualIndexOf(fullSlice), [fullSlice]);
  const filteringManual = manualOnly && manualIndex.rowKeys.size > 0;
  const baseView = useMemo(
    () =>
      fullSlice === undefined || !filteringManual
        ? fullSlice
        : { ...fullSlice, rows: fullSlice.rows.filter((row) => manualIndex.rowKeys.has(row.rowKey)) },
    [fullSlice, filteringManual, manualIndex],
  );
  // ✎ integ-table-filter-sort: фільтри/сортування колонок — ще один ПОГЛЯД поверх `baseView` (0 запитів до сервера,
  // ключ запиту таблиці не змінюється; збережене, `Ordinal`, `RowKey` не чіпаються). Значення правок — з `queryContextRef`.
  const [tableQuery, setTableQuery] = useTableQueryState(tableDefId);
  const queryContextRef = useRef<QueryContext>({});
  const queryView = useTableQueryView(baseView, tableQuery, queryContextRef);
  const view = queryView.view;

  // AN-142: поданий аркуш із редаговною (за рішенням сервера) коміркою - текстом якоря - не замикається цілком.
  const readOnly = useMemo(
    () => gridReadOnlyFor(pageReadOnly, sheetState, slice.data),
    [pageReadOnly, sheetState, slice.data],
  );

  const { patch, isPending, status: saveStatus, recalculationJobId } = useCellPatch(documentId);

  // L4: колір комірок. Виділення — з сховища (реактивно), право — `colourableCells`.
  const styleSelection = useSelectedRange(tableInstanceId, periodKey);
  const cellStyles = useCellStyles(documentId, tableInstanceId, periodKey);
  const [styleScope, setStyleScope] = useState<StyleScope>('selection');
  // ⛔ Не матеріалізуємо «всю таблицю» (~180 тис. комірок) на кожну зміну виділення: для області потрібно лише
  // знати, чи є бодай одна дозволена комірка (early-exit); масив будується лише для «Виділення» й для оптимістики ≤ 5000.
  const styleOffset = view === undefined || !hasRowLabels(view) ? 0 : 1;
  const styleRange = useMemo(
    () => (view === undefined ? null : scopeRange(view, styleSelection, styleOffset, styleScope)),
    [view, styleSelection, styleOffset, styleScope],
  );
  const canColour = useMemo(
    () =>
      view !== undefined && !readOnly && colourableCells(view, styleRange, styleOffset, 1).length > 0,
    [view, styleRange, styleOffset, readOnly],
  );
  // Сервер вирішив, що фарбувати не можна нічого: причина — його (`styleAccess.deniedReason`, текст `deny.{reason}`).
  const styleAccess = view?.styleAccess;
  const styleDenied =
    styleAccess !== null && styleAccess !== undefined && !styleAccess.canStyle && styleAccess.deniedReason !== null
      ? { reason: styleAccess.deniedReason, hint: denyText(styleAccess.deniedReason) }
      : null;
  const applyColour = useCallback(
    (target: ColourTarget, hex: string | null) => {
      if (view === undefined || !canColour) return;

      // Сервер: `""` — зняти, `null` — не чіпати. «Без заливки»/«Автоматичний» = `""`.
      const value = hex ?? '';
      const style = target === 'fill' ? { backgroundHex: value } : { foregroundHex: value };
      const area = areaOf(view, styleSelection, styleOffset, styleScope);
      // Оптимістика — лише для малих областей; велика чекає відповіді сервера й перечитання зрізу.
      const cells = colourableCells(view, styleRange, styleOffset, area === null ? Number.POSITIVE_INFINITY : OptimisticMaxCells + 1);

      cellStyles.mutate({
        cells: area !== null && cells.length > OptimisticMaxCells ? [] : cells.map((cell) => ({ ...cell, ...style })),
        // Рядок/колонка/таблиця — один PATCH зі `scope` (сервер розгортає й дає часткову відмову).
        areas: area === null ? null : areaChunks(view, area),
        style,
      });
    },
    [canColour, cellStyles, view, styleSelection, styleScope, styleOffset, styleRange],
  );

  const queryClient = useQueryClient();
  // ✎ speed-first-open: перший зріз прийшов — сторінка пускає другу чергу читань (`DocumentPage`, ключ `first-slice`).
  useEffect(() => {
    if (slice.isSuccess) queryClient.setQueryData(['first-slice', documentId, periodKey], true);
  }, [slice.isSuccess, queryClient, documentId, periodKey]);

  // C1-01: прихована сітка не бере участі в перезапитах після перерахунку (`invalidateSlices`).
  useEffect(
    () => (hidden ? markSliceHidden(tableInstanceId, periodKey) : undefined),
    [hidden, tableInstanceId, periodKey],
  );

  // C1-01: показали знову — дочитати зріз, якщо його ІНВАЛІДУВАЛИ, доки сітку не було видно.
  // ⚠ Саме `isInvalidated`, а не `isStale`: звичайне старіння за `staleTime` поведінки не змінює
  // (раніше прихована сітка теж не перечитувалася від часу), запит іде лише там, де його
  // пропустила `invalidateSlices`. ⚠ Лише на перехід «приховано → видно».
  const wasHidden = useRef(hidden);
  const { refetch: refetchSlice } = slice;
  useEffect(() => {
    const shownNow = wasHidden.current && !hidden;
    wasHidden.current = hidden;
    if (!shownNow) return;
    // ⛔ X2-05: `isInvalidated` лишає й кожне власне збереження (`applyPatchLocally`), тож лише за ним
    // повернення до сітки коштувало б `GET` зрізу щоразу. Перечитуємо, якщо інвалідацію ПРОПУЩЕНО,
    // доки сітку було приховано (`invalidateSlices`).
    const missed = takeMissedInvalidation(tableInstanceId, periodKey);
    if (missed && queryClient.getQueryState(['table-slice', tableInstanceId, periodKey])?.isInvalidated === true) {
      void refetchSlice();
    }
  }, [hidden, queryClient, tableInstanceId, periodKey, refetchSlice]);

  /**
   * Конфлікт версії, який людина ще не розв'язала (`B-09`).
   *
   * ⛔ Не стан хука (`useCellPatch.conflicts`): той скидається на КОЖЕН
   * наступний патч, і правка сусідньої комірки гасила панель, хоча конфліктна
   * правка лишалась утриманою — з червоним кутом і без жодного пояснення, що
   * з нею робити. Тепер панель живе, доки конфліктні комірки незбережені.
   */
  const [openConflict, setOpenConflict] = useState<OpenConflict | null>(null);

  // ⚠ `BE-05`: стеження за перерахунком — ЛИШЕ читання стану задачі. Зріз
  // цей хук не чіпає взагалі (ні `invalidateQueries`, ні `refetch`): саме
  // перезапит зрізу на кожне збереження прибрали `CL-01…03`, і повертати його
  // під виглядом «оновити обчислені колонки» не можна.
  const recalc = useRecalculationStatus(recalculationJobId);

  // ⛔ `CL-01` (DoD): нуль `GET` зрізу до завершення задачі і рівно ОДИН після.
  // Без нього обчислені колонки лишалися старими до F9 (`D-1`), хоча рядок
  // казав «Recalculated»: локальне застосування відповіді обчислених значень
  // не знає. Один `jobId` — один перезапит.
  const refetchedFor = useRef<string | null>(null);
  useEffect(() => {
    if (recalc.outcome !== 'succeeded' || !recalculationJobId) return;
    if (refetchedFor.current === recalculationJobId) return;

    refetchedFor.current = recalculationJobId;
    // ⛔ N-1 (RC15): перерахунок міняє й ІНШІ таблиці документа (Rollup-цілі на «Contract», формули над ними),
    // а `staleTime` зрізів — 5 хв: перемикання вкладки показувало старе з кешу. Тому не лише власний зріз:
    // усі зрізи документа за період — змонтовані перезапитуються, решта позначається застарілою.
    // ⚠ AN-108 / P2-02: перерахунок, що нічого не записав (`writtenCount = 0`), зрізів не чіпає.
    settleRecalculation(
      queryClient,
      recalculationJobId,
      documentId,
      periodKey,
      recalc.writtenCount,
      recalc.writtenPeriods,
    );
  }, [recalc.outcome, recalculationJobId]);

  // Додавання рядка динамічної таблиці (`ФВ-3.2`) — `useAddRow.ts` (A7-39, Y7-03).
  const addRow = useAddRow(documentId, tableInstanceId, () => void slice.refetch(), periodKey);
  const history = useRef(new UndoStack(`${tableInstanceId}:${periodKey}`));
  const [rejected, setRejected] = useState<PasteRejection[]>([]);

  /**
   * Поточне виділення сітки (аудит §10.1).
   *
   * ⛔ `ref`, а не стан: значення читають лише обробники `onPaste`/`onCopy` у
   * момент натискання, і перемальовувати всю сітку на кожен рух виділення
   * мишею означало б перерахувати 500×60 колонок на кожен піксель
   * протягування.
   */
  const selection = useRef<GridSelection | null>(null);

  /**
   * Незбережені правки ЦЬОГО зрізу — вигляд над сховищем документа
   * (`pendingStore.ts`, `D14-12`).
   *
   * ⛔ Тут стояв `useState`, і саме він коштував даних (`W-02`): стан помирав
   * разом із сіткою, а сітки розмонтовує і перемикання аркуша, і прокрутка
   * (`SheetTables.tsx`). Правка молодша за 500 мс зникала МОВЧКИ. Тепер сітка
   * лише ПОКАЗУЄ те, що належить документу: `putPendingEdit` пише,
   * `discardPendingRows` підтверджує, а хто і коли надішле — рівень вище
   * (`autosave.ts`).
   *
   * ⚠ Перемальовуються не всі сітки на кожне натискання: `usePendingSlice`
   * віддає знімок ЗРІЗУ, а `useSyncExternalStore` порівнює його за посиланням
   * — сітки, чий зріз не змінився, бачать те саме посилання й не рендеряться.
   */
  const pending = usePendingSlice(tableInstanceId, periodKey);

  // ⚠ Значення, підтверджені оператором (`ФВ-2.16`, `#43`), яких сервер ще
  // не бачив: доки не прийде свіжий зріз, grid показує ЇХ, а не збережене
  // значення з `data`, — інакше підтверджений ввід зникав би з екрана до
  // першого успішного збереження.
  const [overrides, setOverrides] = useState<Map<string, unknown>>(new Map());

  // ⚠ Запит на підтвердження — окремий стан, а не частина `pending`: до кліку
  // «Продовжити» значення НЕ застосоване взагалі (`onBeforeEdit` блокує його
  // синхронно), і показувати його як незбережену правку означало б брехати
  // про те, що вже сталося.
  const [confirmRequest, setConfirmRequest] = useState<{
    rowKey: string;
    columnCode: string;
    value: unknown;
    hint: string;
  } | null>(null);

  // ⛔ `ФВ-2.16`: пакетна правка (вставка, протягування), у якій є комірки
  // `AllowWithConfirmation`, — ОДИН діалог на пакет. До кліку «Продовжити» пакет
  // не застосований НІЯК: ні сховище, ні історія, ні сітка (протягування
  // заблоковане в `onBeforeRangeEdit`), тож «Скасувати» не має чого відкочувати.
  // `apply` — те, що пакет зробив би без діалогу, плюс позначка підтвердження.
  const [batchConfirm, setBatchConfirm] = useState<{ count: number; apply: () => void } | null>(
    null,
  );

  // ✎ D-461: запит причини ручного значення замість формули. Як і підтвердження вище — до «Зберегти» значення НЕ
  // застосоване ніде (`onBeforeEdit`/`onBeforeRangeEdit` блокують його синхронно); `apply` робить решту з причиною.
  const [overrideRequest, setOverrideRequest] = useState<{
    count: number;
    initialReason: string;
    /** ✎ D-603: формула, PI чи обидва — формулювання діалогу. */
    kind: OverrideKind;
    apply: (reason: string) => void;
  } | null>(null);

  /**
   * Запити У ДОРОЗІ і чому другий запит у той самий рядок не шлеться (реєстр — `inFlightEdits.ts`).
   *
   * ⛔ `keyboardPath.spec.ts` (`ФВ-14.16`), крок 6: Ctrl+V шле патч НЕГАЙНО
   * (`saveThroughStore`), а рефлекторний Ctrl+S одразу за ним (`ФВ-4.1`) кличе
   * `save([...pending.values()])` — той самий `onKeyDown`, який навмисно НЕ
   * дивиться на `isPending` (`DocumentGrid.concurrentSave.test.tsx`, §10.2).
   * Обидва читають версію рядка з ОДНОГО й того самого кешу зрізу
   * (`withKnownVersions`), який підніме лише відповідь ПЕРШОГО запиту, — тобто
   * другий патч везе ті самі щойно вставлені комірки й ту саму, вже застарілу
   * версію. Перший доходить, рядок отримує нову версію; другий доходить услід
   * і застає чужу-собі стару — `409` на власних, щойно надісланих значеннях.
   *
   * ⚠ Гейт `isPending` на Ctrl+S зняв би це, але й зняв би сценарій §10.2:
   * там ДВА одночасні запити — навмисна й перевірена поведінка, лише рядки в
   * них різні. Тут інакше: та сама комірка з тим самим значенням. Тому фікс —
   * не заборона другого шляху, а дедуплікація САМЕ такого збігу: другий запит
   * не додає серверу нічого нового, і не слати його дешевше й безпечніше, ніж
   * ловити його ж таки `409`.
   *
   * ✎ AN-104 (`D1-01`): дедуплікації «та сама комірка, те саме значення» було
   * мало — ІНША комірка (або інше значення) того самого рядка, поки перший
   * запит летить, ішла з тією самою старою версією, і сховище відповідало
   * `409` на власну щойно збережену правку. Тепер реєстр «у дорозі» —
   * модульний (`inFlightEdits.ts`, його бачать і безхазяйний зріз, і маячок
   * закриття вкладки), а рядок, чий запит летить, вдруге не шлеться зовсім:
   * його правки чекають відповіді й ідуть уже з новою версією. Збіг «та сама
   * комірка, те саме значення» — окремий випадок цього правила.
   */

  const save = useCallback(
    async (requested: PendingEdit[], versionOverrides?: ReadonlyMap<string, string>) => {
      if (requested.length === 0) return;

      // ⛔ `B-09`: версія рядка — у мить НАДСИЛАННЯ, а не введення. Правка, що
      // чекала повтору, інакше їхала б зі старою версією й діставала `409` на
      // власних змінах — при кожному повторі, вічно (`withKnownVersions`).
      const cached = queryClient.getQueryData<TableSliceDto>(queryKeys.slices.one(tableInstanceId, periodKey));

      // ⛔ Живий прохід 10.11: правка обчислюваної комірки (формула, напр. `SHEETNAME()` свіжого динамічного рядка)
      // НЕ надсилається — сервер відхилив би весь пакет `403 deniedCells`. Вона лишається незбереженою з причиною, а
      // банер називає колонку, рядок і причину (`computedEditsOf`).
      const { send: guarded, blocked } = computedEditsOf(cached, requested);
      if (blocked.length > 0) {
        markPendingRejected(
          tableInstanceId,
          periodKey,
          blocked.map(({ edit, message }) => ({ edit, message, scope: 'cell' as const })),
        );
        setSaveError(t('grid.deniedCellsSummary', { count: blocked.length }));
        setSaveErrorReasons(
          blocked.map(({ edit, message }) => ({ rowKey: edit.rowKey, columnCode: edit.columnCode, message })),
        );
        setSplitRefusal(null);
      }

      const allEdits = withKnownVersions(guarded, cached, versionOverrides);

      // ⛔ AN-104 (`D1-01`): рядок, чий запит уже летить, — не шлемо вдруге зі
      // старою версією (див. коментар вище). Відкладені правки лишаються в
      // сховищі й повторюються автозбереженням, щойно звільниться запит у дорозі.
      // «Keep mine» (`versionOverrides`) несе версію сервера — його не відкладаємо.
      const { now: edits, deferred } = splitByInFlight(
        tableInstanceId,
        periodKey,
        allEdits,
        versionOverrides,
      );

      if (deferred.length > 0) deferUntilInFlightSettles(scheduleAutosave);

      if (edits.length === 0) return;

      const endInFlight = beginInFlight(tableInstanceId, periodKey, edits);

      /**
       * ОДНА частина пакета (PSS-17, `patchParts.ts`): відповідь чи відмова стосується рівно її рядків — так само,
       * як доти стосувалася рядків єдиного запиту.
       *
       * @returns Що сталося з частиною (`PartResult`); відмову вже показано тут (банер, маркери, конфлікт).
       */
      const savePart = async (part: PendingEdit[]): Promise<PartResult> => {
        // ⚠ Рядки ЦЬОГО патчу — саме їх обов'язкові-вхідні позначки заміняються
        // нижче. Позначки інших рядків (з попереднього, ще не повтореного
        // збереження) лишаються як є: цей виклик про них нічого не знає.
        const touchedRowKeys = new Set(part.map((edit) => edit.rowKey));

        // ⚠ Знімок ТОГО, ЩО ПІШЛО на сервер, — за ним `discardPendingRows`
        // відрізнить підтверджену правку від тієї, яку оператор зробив у ту саму
        // комірку, доки patch летів.
        const sent = new Map(part.map((edit) => [pendingCellKey(edit), edit]));

        try {
          const response = await patch(buildRequest(tableInstanceId, periodKey, part));

          // ⛔ Аудит 2026-09-16 §10.2 (High, тиха втрата даних): тут стояло
          // `setPending(new Map())` — безумовне очищення ВСІХ незбережених
          // правок, а не лише рядків ЦЬОГО патчу. `save()` кличуть чотири
          // незалежні, несеріалізовані шляхи (автозбереження, Ctrl+S, вставка,
          // undo/redo), і ніщо не забороняє двом запитам бути в дорозі
          // одночасно: повільний патч рядка A, завершившись, викидав правку
          // рядка C, яку ще НІХТО не надсилав. Той самий resolve інвалідує зріз,
          // тож значення зникало і з екрана — без помилки, без позначки
          // «незбережено», без відновлення.
          //
          // ⚠ Фільтр — той самий `touchedRowKeys`, за яким уже фільтруються
          // `requiredInputBlocked`/`requiredInputWarnings` нижче: успіх патчу
          // стосується РІВНО його рядків і нічиїх більше.
          //
          // ⚠ `D14-12`: підтвердження йде у СХОВИЩЕ документа, а не в стан
          // сітки. `sent` тут обов'язковий — без нього зникла б і правка, яку
          // оператор зробив у ту саму комірку, доки цей патч був у дорозі.
          discardPendingRows(tableInstanceId, periodKey, touchedRowKeys, sent);
          // ⚠ `G1-03`: збереження зрізу дійшло — закриття вкладки знову довіряє маячку.
          noteSaveSucceeded(tableInstanceId, periodKey);

          // ⚠ Той самий стан, що й `pending`: наступний зріз уже несе справжнє
          // значення, і локальна підстава більше не потрібна нікому — але так
          // само лише для рядків цього патчу. Ключ тут — `rowKey:columnCode`
          // (`cellKey`), тож рядок дістається з ключа, а не зі значення.
          setOverrides((prev) => discardRows(prev, touchedRowKeys, (key) => rowKeyOfCellKey(key)));

          // Успіх означає, що серед рядків цього патчу немає жодного Block:
          // інакше сервер відхилив би весь батч (ECR-CALC-0437), а не повернув
          // 200. Warn — навпаки, приходить САМЕ в успішній відповіді.
          setRequiredInputBlocked((prev) => prev.filter((c) => !touchedRowKeys.has(c.rowKey)));
          setRequiredInputWarnings((prev) => dedupeRequiredInputs([
            ...prev.filter((c) => !touchedRowKeys.has(c.rowKey)),
            ...response.validation
              .filter(
                (m): m is typeof m & { rowKey: string; columnCode: string } =>
                  m.ruleCode === 'ECR-CALC-0437' && m.rowKey !== null && m.columnCode !== null,
              )
              .map((m) => ({
                rowKey: m.rowKey,
                columnCode: m.columnCode,
                ruleCode: m.ruleCode,
                message: m.message,
                methodologies: m.methodologies ?? null,
              })),
          ]));
          setPatchNotices((prev) => mergePatchNotices(prev, touchedRowKeys, response.validation));

          // ⚠ Успіх ЦЬОГО патчу знімає банер. Маркери відхилених комірок живуть у
          // сховищі (`V-01`) і знімаються там же, рівно з тими комірками, які
          // сервер щойно прийняв (`discardPendingRows` вище): відхилена комірка
          // того самого рядка, якої в пакеті не було, лишається позначеною.
          // ⚠ Обчислювані комірки, відділені перед надсиланням (`blocked`), не збережено — їх банер лишається.
          if (blocked.length === 0) {
            setSaveError(null);
            setSaveErrorReasons([]);
          }
          // ⚠ AN-123: збереження пройшло — стан «чекає, доки дані звільняться» знято.
          // ⛔ Y8-04: лише для ЦЬОГО зрізу — повтор іншого зрізу не скасовується.
          noteBusyRetryResolved(tableInstanceId, periodKey);

          return 'saved';
        } catch (error) {
          // ⛔ `V-01`: відхилені правки ТРИМАЮТЬСЯ — лишаються незбереженими, з
          // маркером і причиною, але наступні пакети автозбереження їх уже не
          // везуть. Правильні правки, відхилені разом із ними, довозяться окремо.
          holdRejectedEdits(tableInstanceId, periodKey, error, part);

          if (error instanceof EcrApiError && error.isConflict) {
            // ⛔ `B-09`: конфлікт має ВИХІД, а не лише перелік — панель
            // («Keep mine» / «Discard mine») живе, доки його не розв'язали.
            setOpenConflict({
              conflicts: error.conflicts as CellConflictDto[],
              more: moreConflictsOf(error),
            });
          }

          if (error instanceof EcrApiError && error.isRequiredInputMissing) {
            setRequiredInputBlocked((prev) => [
              ...prev.filter((c) => !touchedRowKeys.has(c.rowKey)),
              ...error.requiredInputCells,
            ]);

            // ⚠ `ECR-CALC-0437` уже має власний, повніший `Alert` вище
            // (`requiredInputBlocked`) — другий банер із тим самим по суті
            // повідомленням розсіював би увагу, а не додавав інформацію.
            setSaveError(null);
            setSaveErrorReasons([]);
          } else if (error instanceof EcrApiError && error.isTransientBusy) {
            // ⛔ AN-123 (`R1-03`/`R2-01`): «дані зайняті» — не відмова, а очікування.
            // Червоного банера немає: правки не утримано, повтор заплановано
            // (`holdRejectedEdits` → `scheduleBusyRetry`), а людина бачить
            // нейтральний стан «чекає» (`busyWaiting`) у рядку кнопок.
            // ⛔ R7-Y8 / Y8-02: якщо повтор НЕ заплановано (`503 databaseBusy` вичерпав
            // `DatabaseBusyAutoRetries`), це вже відмова — причина в банері, поруч
            // «Retry save» і позначка (`noteSaveFailed` у `holdRejectedEdits`).
            if (!isBusyRetryWaiting()) setSaveError(refusalText(error));
            setSaveErrorReasons([]);
            setSplitRefusal(null);
          } else {
            // ⛔ Q-30x (High): ось сам фікс — реальний, локалізований текст
            // сервера («Колонка «C1» очікує число.» і подібні) показується як
            // є, а не губиться в необробленому знеструмленні проміса. Саме
            // цей рядок і мала на увазі заглушка «NOT SAVED — SEE THE ERROR
            // ABOVE», яка досі не мала на що вказувати.
            //
            // ✎ `ФВ-14.9a`: `refusalText`, а не `error.message` — подробиця без
            // `messageKey` написана українською, якої в продукті немає; замість
            // неї — назва проблеми з каталогу. Те саме для не нашої відмови
            // (мережа, `TypeError`): доти тут стояв `String(error)`.
            // ✎ Живий прохід 10.11: `403 deniedCells` не перелічує комірок — їх і причину (не технічну назву) називає
            // `deniedCellReasons`, а загальний текст — без «Reason for the first: CalculatedCell».
            const denied = deniedCellReasons(error, part, cached);
            setSaveError(
              denied.length > 0 ? t('grid.deniedCellsSummary', { count: deniedCountOf(error, denied.length) }) : refusalText(error),
            );
            setSaveErrorReasons(denied.length > 0 ? denied : rejectedCellReasons(error));
            setSplitRefusal(splitRefusalOf(error));
          }

          // ⚠ Рестрибок НЕ повторюється: жоден викликач (`onPaste`, кнопка
          // «Зберегти», `applyHistory`, автозбереження) не чекає цей проміс і
          // не обробляє відмову сам — усі викликають `void save(...)`. Стан
          // вище вже показує причину користувачеві; повторний `throw` тут
          // давав ЛИШЕ необроблене знеструмлення проміса в консолі (саме
          // симптом, який документує Stage 1), без жодного адресата.
          // ⚠ «Дані зайняті» з запланованим повтором — не відмова: людина бачить «чекає», а не банер (PSS-17, M1).
          return error instanceof EcrApiError && error.isTransientBusy && isBusyRetryWaiting() ? 'waiting' : 'refused';
        }
      };

      try {
        // ⛔ PSS-17: пакет понад стелю сервера (50 000 комірок) — послідовними частинами, а не одним `PATCH`,
        // який сервер відхилив би цілком. Пакет у межах стелі — одна частина, той самий запит, що й доти.
        // Наступна частина бере версії рядків із кешу, уже піднятого відповіддю попередньої; перша відмова
        // зупиняє решту (ненадіслане лишається незбереженим у сховищі) — `patchParts.ts`.
        await saveInParts(edits, savePart, {
          tableInstanceId,
          periodKey,
          slice: () => queryClient.getQueryData<TableSliceDto>(queryKeys.slices.one(tableInstanceId, periodKey)),
          versionOverrides,
        });
      } finally {
        // ⚠ Знімається ЛИШЕ свій запис (`beginInFlight`), і це будить відкладені
        // правки рядків цього запиту — тепер версія в кеші вже нова. Рядки ВСІХ частин лишаються «у дорозі» до
        // кінця пакета: правка такого рядка, зроблена між частинами, чекає й іде вже з версією з відповіді.
        endInFlight();
      }
    },
    [patch, periodKey, tableInstanceId, queryClient],
  );

  /**
   * Надсилає правки, що НЕ пройшли через `applyEditedValue` (вставка, undo/redo),
   * — але спершу кладе їх у сховище документа.
   *
   * ⛔ Доти вставка й undo/redo будували патч повз сховище: відхилена вставка
   * показувала причину, але без маркера комірки й «Retry save», і зникала з
   * перезавантаженням; а незбережена клавіатурна правка тієї самої комірки
   * лишалась у сховищі й наступним автозбереженням ПЕРЕЗАПИСУВАЛА щойно
   * скасоване. Тепер це той самий шлях, що й у звичайної правки: успіх знімає
   * правку зі сховища (`discardPendingRows`), відмова тримає її (`V-01`) — з
   * маркером, Retry і не блокуючи інших.
   *
   * ⚠ Надсилання НЕГАЙНЕ, як і було: вставка з Excel — одна свідома дія, і
   * чекати дебаунсу для неї нема чого.
   */
  const saveThroughStore = useCallback(
    (edits: PendingEdit[]) => {
      // ⛔ Пакетом, не циклом `putPendingEdit`: поштучно кожна комірка копіювала
      // весь зріз і сповіщала підписників — вставка 30 000 комірок ставала
      // квадратичною в синхронному `onPaste`.
      putPendingEdits(tableInstanceId, periodKey, edits);

      void save(edits);
    },
    [save, tableInstanceId, periodKey],
  );

  // ⚠ `save` читають ззовні React-рендера (автозбереження документа), тож
  // потрібне ОСТАННЄ його втілення, а не те, що було на момент підписки.
  const saveRef = useRef(save);
  useEffect(() => {
    saveRef.current = save;
  }, [save]);

  /*
   * ⛔ `D14-12`, крок 2. Тут стояло скасування дебаунсу при розмонтуванні —
   * і це був свідомий обмін «краще втратити правку, ніж надіслати `PATCH` від
   * мертвого компонента» (`W-02`). Обміну більше немає: правка живе в сховищі
   * документа, а план збереження — в одному дебаунсері на документ
   * (`autosave.ts`). Сітка лише оголошує себе зберігачем СВОГО зрізу на час,
   * доки вона на екрані: поки вона тут — результат патчу видно їй (банер,
   * конфлікти, маркери комірок); щойно її немає — зріз бере документ.
   *
   * ⚠ Реєструється стабільна обгортка над `saveRef`, а не сам `save`:
   * інакше кожна зміна `save` (а він залежить від `patch`) перереєстровувала б
   * зберігача, і між зняттям та встановленням існувало б вікно, у якому зріз
   * виглядав би безхазяйним.
   */
  useEffect(
    () =>
      registerSliceSaver(tableInstanceId, periodKey, (edits) => {
        void saveRef.current([...edits]);
      }),
    [tableInstanceId, periodKey],
  );

  // ⛔ Округлені комірки (D-116, ФВ-9.16c) — перелік із «було → стало», а не
  // прапорець на весь зріз. Позначка ставиться лише на ЗМІНЕНІ комірки: інакше
  // лічильник «округлено N значень» показував би всі числа з дробовою частиною
  // і на нього перестали б дивитися. Оригінал зберігається тому, що
  // повідомлення без переліку — це «щось змінилося, розбирайся сам».
  const [rounded, setRounded] = useState<readonly RoundedCell[]>([]);
  const [showRounded, setShowRounded] = useState(false);
  // ✎ DOCUX L1 (BUG-8): «Rounded N value(s)» закривається хрестиком; позначки комірок лишаються до наступної вставки.
  const [roundedNoticeOpen, setRoundedNoticeOpen] = useState(false);
  // ⛔ Бюджет чанка сітки: `GridDialogs` (лінивий) монтується з першим відкриттям будь-якого діалогу і лишається
  // змонтованим — закриття йде анімацією Mantine, як і до винесення.
  const [dialogsMounted, setDialogsMounted] = useState(false);
  if (!dialogsMounted && (showRounded || rejected.length > 0 || confirmRequest !== null || batchConfirm !== null)) {
    setDialogsMounted(true);
  }

  // ⛔ Директива «обов'язкові вхідні колонки методології»: два різних
  // повідомлення сервера про той самий факт («у рядка вже визначена
  // методологія, і в неї є незаповнений вхід») — Block ВІДХИЛЯЄ батч
  // (`ECR-CALC-0437` з `EcrApiError`), Warn ПРОХОДИТЬ і повертається в
  // `PatchCellsResponse.validation`. Обидва зберігаються по РЯДКАХ, а не
  // цілим зрізом: інша таблиця чи інший рядок не повинні гаснути тут.
  const [requiredInputBlocked, setRequiredInputBlocked] = useState<
    readonly RequiredInputCell[]
  >([]);
  const [requiredInputWarnings, setRequiredInputWarnings] = useState<
    readonly RequiredInputCell[]
  >([]);
  // Решта `Warning`/`Info` успішного патчу (`patchNotices.tsx`).
  const [patchNotices, setPatchNotices] = useState<readonly PatchNotice[]>([]);

  // ⛔ Q-30x (High): раніше справжня причина відмови збереження (наприклад,
  // `Колонка «C1» очікує число.`, ECR-CELL-0422) доїжджала до клієнта
  // коректно, але ніде не показувалась — тулбар малював тільки заглушку
  // «NOT SAVED — SEE THE ERROR ABOVE», а сам текст губився в необробленому
  // знеструмленні проміса, яке бачить лише консоль розробника. `saveError` —
  // ТЕКСТ сервера як є (ФВ-14.24), `rejections` — комірки, яких він
  // стосується (`cellsOfSaveError`, `saveErrors.ts`), для маркера поверх
  // клітинки за тим самим взірцем, що й обов'язкові вхідні колонки (Q-306).
  //
  // ⚠ НЕ для `ECR-CALC-0437`: та відмова вже має власний, повніший `Alert`
  // (`requiredInputBlocked` нижче) — дублювати той самий текст у двох
  // банерах означало б розсіювати увагу там, де причина вже названа.
  const [saveError, setSaveError] = useState<string | null>(null);
  // ✎ D2: причини з тіла 422 (`cells[].message`) — банер називає правило, а не лише кількість.
  const [saveErrorReasons, setSaveErrorReasons] = useState<readonly RejectedCellReason[]>([]);
  // ✎ (j) j3: «not saved — the month is split between two permits»: the banner offers «Split <month>».
  const [splitRefusal, setSplitRefusal] = useState<SplitRefusal | null>(null);

  // ⛔ `V-01`: комірки, які сервер відхилив, — зі СХОВИЩА документа, а не зі
  // стану сітки. Там їх бачить автозбереження (щоб не везти), там вони
  // переживають розмонтування сітки і там знімаються, щойно комірку прийнято
  // або виправлено.
  const rejections = usePendingRejections(tableInstanceId, periodKey);

  // ⛔ AN-123 (`R1-03`/`R2-01`): документ чекає повтору після «дані зайняті».
  // Це не відмова: правки не утримано, автозбереження повторить їх саме, тож
  // червона позначка й «Retry save» в цей час лише лякали б і кликали до ручної роботи.
  const busyWaiting = useBusyRetryWaiting();
  // ⚠ `G1-04`: останнє збереження ЦЬОГО зрізу не дійшло (мережа, `5xx`) —
  // знання документа, а не сітки: сітка, змонтована наново після повернення на
  // аркуш, має `saveStatus` `idle`, і без цього «Retry save» не з'являвся.
  const failedSave = useFailedSave(tableInstanceId, periodKey);

  // ⚠ `ФВ-2.16`: комірки, які сервер записав за `Warn` поза вікном доступу
  // (`PatchCellsResponse.outOfWindow`, `outOfWindowMarks.ts`), і ті, що сервер
  // пам'ятає з журналу (`TableSliceDto.outOfWindowCells`) — після F5 теж.
  const outOfWindow = useOutOfWindowMarks(
    tableInstanceId,
    periodKey,
    slice.data?.outOfWindowCells,
  );

  // ⚠ Лічильник змін історії. Стек живе в `ref` — інакше кожна правка
  // перестворювала б його і губила глибину; але тоді React не знає, що
  // «можна скасувати» змінилося, і кнопки лишалися б назавжди сірими.
  // ⚠ Ширини — на користувача і ВИЗНАЧЕННЯ таблиці (`ФВ-14.29`, `D-201`):
  // ключ `tableDefId`, а не `tableInstanceId`, інакше ширини губилися б на
  // кожному новому періоді. Хук сам скидає стан при зміні таблиці.
  const { widths, onResize: saveColumnWidths, reset: resetColumnWidths } = useColumnWidths(tableDefId);
  useEffect(() => {
    void loadCellColorMenu();
  }, []);
  // ✎ Закріплені ключові колонки: вибір користувача на таблицю (`frozenColumnsSync.ts`); `undefined` - типове правило.
  const { count: frozenOverride, setCount: setFrozenOverride } = useFrozenColumns(tableDefId);

  const [historyRevision, setHistoryRevision] = useState(0);
  const touchHistory = useCallback(() => setHistoryRevision((value) => value + 1), []);

  // ⛔ Історія скидається при переході на іншу таблицю: крок, застосований до
  // чужого зрізу, писав би значення в комірки з тими самими кодами, але
  // іншого документа.
  useEffect(() => {
    history.current.rescope(`${tableInstanceId}:${periodKey}`);

    // ⚠ `pending` тут більше НЕ скидається, і це не недогляд: правки лежать у
    // сховищі за ключем `tableInstanceId:periodKey`, тож зміна зрізу просто
    // переводить погляд на інший ключ. Скидати означало б стерти чуже —
    // правки зрізу, з якого оператор щойно пішов і куди може повернутися.
    setOverrides(new Map());
    setConfirmRequest(null);
    setBatchConfirm(null);
    setOverrideRequest(null);
    setManualOnly(false);

    // ⚠ Виділення теж належить ЦЬОМУ зрізу: індекси рядка 50 в іншій таблиці
    // вказують на інші дані, і вставка пішла б від чужого якоря.
    selection.current = null;

    // ⚠ І фокус — з тієї самої причини (`UI-08`): рядок формули показував би
    // вираз колонки з тим самим номером, але з іншої таблиці.
    publishFocus(tableInstanceId, periodKey, null);
    publishSelection(tableInstanceId, periodKey, null);

    touchHistory();

    // ⚠ І дебаунс тут більше не скасовується. Раніше це було обов'язкове
    // прибирання за собою: таймер ніс `tableInstanceId`/`periodKey` у
    // замиканні й після переходу зберіг би правку в ЧУЖИЙ зріз. Тепер
    // запланований пакет будується з самого сховища, де кожна правка вже
    // лежить під ключем свого зрізу, — переплутати їх нічим.
  }, [tableInstanceId, periodKey, touchHistory]);

  /**
   * Зміна ширини колонки.
   *
   * ⚠ Кеш (`localStorage`) пишеться одразу, сервер (`BE-20`,
   * `grid.columnWidths.{tableDefId}`) — з дебаунсом і при розмонтуванні:
   * серію подій перетягування межі хук зводить до одного запиту.
   */
  const onColumnResize = useCallback(
    (event: { detail: unknown }) => {
      const changed = widthsFromEvent(event.detail);
      if (Object.keys(changed).length === 0) return;

      saveColumnWidths(changed);
    },
    [saveColumnWidths],
  );

  const data = view;

  /**
   * Підсвічена ціль переходу від зауваження (`ФВ-5.6`).
   *
   * ⚠ Разом із номером запиту: повторний перехід до ТІЄЇ САМОЇ комірки має
   * наново запустити і підсвітку, і її таймер — інакше другий клік гасив би
   * підсвітку за залишком першого.
   */
  const [navigated, setNavigated] = useState<{ key: string; seq: number } | null>(null);
  const navigatedCell = navigated?.key ?? null;

  // ⚠ Позначки клієнта — окремо від зрізу: сервер не знає ні про незбережені
  // правки, ні про те, що значення округлилося при вставці саме тут.
  const flags = useMemo<LocalCellFlags>(
    () => ({
      dirty: new Set(pending.keys()),
      rounded: new Set(rounded.map((cell) => cellKey(cell.rowKey, cell.columnCode))),
    }),
    [pending, rounded],
  );


  // ⛔ Q-30x (High): той самий взірець, що й обов'язкові вхідні колонки вище
  // — маркер ЗА КЛЮЧЕМ комірки, що ДОДАЄТЬСЯ поверх будь-якого стану
  // `cellStateOf`, а не змагається з ним. Заповнюється РЕАЛЬНИМИ даними з
  // відповіді сервера (`cellsOfSaveError`, `saveErrors.ts`), не здогадом.
  const saveErrorByCell = useMemo(() => {
    const byCell = new Map<string, string>();
    for (const rejection of rejections.values()) {
      byCell.set(cellKey(rejection.edit.rowKey, rejection.edit.columnCode), rejection.message);
    }

    return byCell;
  }, [rejections]);

  // ⚠ Банер пояснює ВІДХИЛЕНІ комірки, доки вони є, навіть коли останній пакет
  // (інших комірок) пройшов: «Saved» поруч із червоним кутом без причини
  // читалося б як «усе збережено». Відмови рівня рядка (`ECR-CALC-0437`) сюди
  // не йдуть — у них власний, повніший банер (`requiredInputBlocked`).
  const saveErrorText = useMemo(() => {
    if (saveError !== null) return saveError;

    const reasons = new Set(
      [...rejections.values()].filter((r) => r.scope === 'cell').map((r) => r.message),
    );

    return reasons.size === 0 ? null : [...reasons].join(' ');
  }, [saveError, rejections]);

  // ⛔ Директива registry-lookup, PR A4: `ColumnDto.lookupRegistryDefId` — це
  // ID довідника, а ендпоінт записів адресується КОДОМ
  // (`GET /api/v1/registries/{code}/entries`) — те саме розходження, що вже
  // розв'язала `ColumnEditor.tsx` (A3). Резолв іде у два кроки: перелік
  // довідників (ID → код) один раз для будь-якої кількості `Lookup`-колонок,
  // потім по одному запиту записів НА ДОВІДНИК (не на колонку — кілька
  // колонок можуть ділити той самий довідник, `gridColumns` вище).
  // ✎ debts-1216 (#2): колонки — зі зрізу цілком, а до нього з першого екрана (ті самі колонки): записи довідників
  // питаються паралельно зі зрізом, а не після нього.
  const lookupSourceColumns = data?.columns ?? head.data?.slice.columns;
  const lookupRegistryDefIds = useMemo(
    () => [
      ...new Set(
        (lookupSourceColumns ?? [])
          .filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null)
          .map((column) => column.lookupRegistryDefId as number),
      ),
    ],
    [lookupSourceColumns],
  );

  // ✎ Permits: колонка Lookup може вказувати на шапку типу дозволу (`PRM_<TYPE>`) — звичайний перелік довідників
  // її ховає, тож id → код резолвиться через цілі Lookup (`includePermitHeaders`). Записи читає той самий
  // `GET …/entries?asOf=` на кінець періоду: сервер віддає лише активні й чинні на цю дату дозволи.
  const { query: lookupTargets, accessDocumentId } = useLookupTargetsSource(documentId);

  // ✎ perf-doc93: перелік цілей Lookup не чекає зрізу цілком — його запит іде з першим екраном, паралельно зі зрізом
  // (HSE401, 6 430 рядків: перелік чекав зріз, і його прихід ще раз перебудовував усю сітку перед першою коміркою).
  // `prefetchQuery` помилки не кидає й банера не дає: банер і далі лише в `registriesList`, коли Lookup-колонки є.
  // ✎ огляд #1079: лише коли в таблиці Є Lookup-колонки — відомі з першого екрана (динамічні таблиці, ~0,6 с) раніше за
  // зріз цілком; таблиця без Lookup переліку не питає взагалі.
  const hasLookupColumns = (head.data?.slice.columns ?? data?.columns ?? []).some(
    (column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null,
  );
  useEffect(() => {
    if (!hasLookupColumns) {
      return;
    }

    const source = accessDocumentId === null ? lookupTargetsQuery() : documentLookupTargetsQuery(accessDocumentId);
    void queryClient.prefetchQuery({ ...source, staleTime: LookupEntriesStaleTimeMs });
  }, [queryClient, accessDocumentId, hasLookupColumns]);
  const registriesList = useQuery({
    ...lookupTargets,
    enabled: lookupRegistryDefIds.length > 0,
    // ✎ perf-doc93: та сама свіжість, що в попереднього запиту, — інакше сітка питала б перелік удруге одразу по ньому.
    staleTime: LookupEntriesStaleTimeMs,

    // ⚠ Перелік довідників міняється рідко (адміністративна дія, не робота
    // оператора) — довший `staleTime`, ніж дефолтний `App.tsx` (30 с), тут
    // не потрібен: дефолт і так рідко перезапитується в межах одного сеансу
    // роботи з документом.
  });
  // ✎ perf-doc93: кеш переліку наповнює й попередній запит (вище) — до того, як відомо, чи є Lookup-колонки; читаємо його
  // лише як масив (відповідь не-масивом — порожньо, а не збій сітки).
  const registryTargets = useMemo(
    () => (Array.isArray(registriesList.data) ? registriesList.data : []),
    [registriesList.data],
  );

  const lookupRegistryCodes = useMemo(() => {
    const byId = new Map(
      registryTargets.map((registry) => [registry.id, registry] as const),
    );
    return lookupRegistryDefIds
      .map((id) => {
        const registry = byId.get(id);
        return { id, code: registry?.code, isTemporal: registry?.isTemporal ?? false };
      })
      .filter(
        (entry): entry is { id: number; code: string; isTemporal: boolean } =>
          entry.code !== undefined,
      );
  }, [lookupRegistryDefIds, registryTargets]);

  /*
   * ⛔ Дефект живого прогону: `GET …/entries` вимагав `asOf` БЕЗУМОВНО, і
   * жоден Lookup-піцкер комірки сітки його не надсилав — сервер (фікс у
   * `GetRegistryEntriesHandler.cs`, той самий PR) відмовляв `422` для
   * КОЖНОГО довідника, включно з нетемпоральним. Тепер `asOf` іде лише для
   * ТЕМПОРАЛЬНОГО довідника — і це дата КІНЦЯ ПЕРІОДУ документа
   * (`periodEnd` із календаря проєкту, D1-02), а не «сьогодні»: комірка
   * березневого документа має пропонувати записи, чинні в березні (ФВ-8.5),
   * навіть якщо сьогодні жовтень.
   */
  const lookupAsOf = periodEnd;

  // ⛔ D1-06: довідник-ЧАСТИНА композиції з темпоральним батьком сам нетемпоральний (`isTemporal: false`), але
  // перелік його записів залежить від дати — сервер вимагає `asOf` і для нього (`422 asOfRequired`), а клієнт слав
  // його лише за `isTemporal`, тож пікер лишався порожнім. Ланцюг композиції в переліку довідників не описано, тож
  // дізнаємось із відмови: запам'ятовуємо код і далі шлемо дату кінця періоду (як для темпорального).
  const [, bumpAsOfRequired] = useState(0);

  const lookupEntriesQueries = useQueries({
    queries: lookupRegistryCodes.map(({ id, code, isTemporal }) => {
      const needsAsOf = isTemporal || asOfRequiredCodes.has(code);
      const asOf = needsAsOf ? lookupAsOf : null;

      // HSE401: усі Lookup-колонки довідника мають один фільтр `level=X` - звужуємо перелік на сервері (`?level=`);
      // інакше перелік спільний, а кожна колонка звужує його сама (`entriesOfLevel`).
      const level = sharedLookupLevel(lookupSourceColumns ?? [], id);

      // ⛔ Темпоральний довідник без дати не питається взагалі: запит без
      // `asOf` сервер відхиляє (`422`), а будь-яка «здогадана» дата показала б
      // записи, які PATCH потім відхилить (D1-02). Календар приходить за мить.
      const enabled = !needsAsOf || asOf !== null;

      // ⚠ Базовий шлях — ОКРЕМИЙ шаблонний рядок, без `?asOf=` усередині:
      // `EndpointCoverageTests.Кожна_адреса_яку_викликає_клієнт_існує_на_сервері`
      // бере ВЕСЬ вміст МІЖ парою лапок як адресу — рядок запиту в тому
      // самому літералі виглядав би для неї окремим неіснуючим маршрутом.
      const baseUrl = `/api/v1/registries/${encodeURIComponent(code)}/entries`;

      return {
        queryKey: [
          ...queryKeys.registries.entries(code),
          asOf,
          ...(level === null ? [] : [level]),
          // Право з ролі на проєкт — перелік лише цього документа, а не спільний.
          ...(accessDocumentId === null ? [] : ['access', accessDocumentId]),
        ],
        queryFn: async () => {
          try {
            const params = new URLSearchParams();
            if (asOf !== null) params.set('asOf', asOf);
            if (level !== null) params.set('level', level);
            if (accessDocumentId !== null) params.set('accessDocumentId', String(accessDocumentId));
            const query = params.toString();

            return await apiFetch<RegistryEntryDto[]>(query === '' ? baseUrl : `${baseUrl}?${query}`);
          } catch (error) {
            // D1-06: «asOf обов'язковий» для довідника, якого ми вважали нетемпоральним, — запам'ятати й
            // перебудувати запит уже з датою (ключ запиту міняється разом із нею).
            if (asOf === null && isAsOfRequired(error) && !asOfRequiredCodes.has(code)) {
              asOfRequiredCodes.add(code);
              bumpAsOfRequired((value) => value + 1);
            }

            throw error;
          }
        },
        enabled,

        // ⚠ Перф: довідник — до 50 тис. записів, а міняє його адміністратор,
        // не оператор сітки. Дефолт застосунку (`staleTime` 30 с + рефетч на
        // фокус) перекачував УСІ Lookup-довідники на кожне повернення у
        // вкладку. Обмежена застарілість (`LookupEntriesStaleTimeMs`), а не
        // `Infinity`: фокус-рефетч лишається, але лише для застарілого кешу —
        // правка довідника в іншій вкладці/іншим користувачем доходить до
        // сітки не пізніше ніж за 5 хв. Правку в цій вкладці доносить
        // інвалідація `queryKeys.registries.entries(code)` (редактор/імпорт
        // записів) незалежно від `staleTime`. Ревізії довідника в
        // `RegistryEntryDto`/`RegistryDefDto` немає, тож у ключ її не додано.
        staleTime: LookupEntriesStaleTimeMs,
      };
    }),

    // ⚠ Без `combine` `useQueries` віддає НОВИЙ масив на кожен рендер — за ним
    // нова `Map` нижче і перебудова `columns` сітки на кожен рендер.
    // `combine` (модульна, тож стабільна функція) + структурне спільне
    // використання TanStack лишають ці масиви тими самими, поки дані не змінились.
    combine: combineLookupEntries,
  });

  const lookupEntriesByRegistryId = useMemo(() => {
    const map = new Map<number, readonly RegistryEntryDto[]>();
    lookupRegistryCodes.forEach(({ id }, index) => {
      const entries = lookupEntriesQueries.data[index];
      if (entries !== undefined) map.set(id, entries);
    });

    return map;
  }, [lookupRegistryCodes, lookupEntriesQueries.data]);

  // ✎ PS-P2 (D-PS-6): id закритих записів, яких немає в переліку на дату, —
  // їхня назва добирається окремо, замість сирого id в комірці.
  const unlistedRequests = useMemo(() => {
    if (data === undefined) return [];

    return lookupRegistryCodes.flatMap(({ id, code }) => {
      const columnCodes = data.columns
        .filter((column) => column.dataType === 'Lookup' && column.lookupRegistryDefId === id)
        .map((column) => column.code);
      if (columnCodes.length === 0) return [];

      const ids = unlistedIdsOf(
        data.rows.flatMap((row) => columnCodes.map((columnCode) => row.cells[columnCode])),
        lookupEntriesByRegistryId.get(id),
      );

      return ids.length === 0 ? [] : [{ registryId: id, code, ids }];
    });
  }, [data, lookupRegistryCodes, lookupEntriesByRegistryId]);

  const unlistedDetailsByRegistryId = useUnlistedLookupDetails(unlistedRequests, accessDocumentId);
  const unlistedLabelsByRegistryId = useMemo(
    () => unlistedLabelsOf(unlistedDetailsByRegistryId),
    [unlistedDetailsByRegistryId],
  );

  // ✎ DOCUX (живий прохід 27.11): рядок формули й інспектор показують довідникову комірку ТАК САМО, як вона сама
  // («Diesel»), а не збережений id запису («Value: 7»). Те саме правило, що `cellTemplate` колонки нижче.
  const displayOf = useCallback(
    (columnCode: string, value: unknown): string | null => {
      const column = data?.columns.find((candidate) => candidate.code === columnCode);
      if (column === undefined || column.dataType !== 'Lookup' || column.lookupRegistryDefId === null) return null;

      return lookupCellDisplay(
        value,
        entriesOfLevel(lookupEntriesByRegistryId.get(column.lookupRegistryDefId) ?? [], column.lookupFilter),
        unlistedLabelsByRegistryId.get(column.lookupRegistryDefId),
      );
    },
    [data, lookupEntriesByRegistryId, unlistedLabelsByRegistryId],
  );

  // ✎ UAT 08.11 (F13-p209 P2-2): рядок з утраченим посиланням — ЯКЕ значення й чому («дозвіл KZ…, чинний
  // 01.03.2026 – …, не покриває January 2026»). Дані вже на клієнті: перелік на дату і добрані закриті записи.
  const rowLookupProblems = useMemo(() => {
    if (fullSlice === undefined) return new Map<string, RowLookupProblem>();
    const permitRegistries = new Set(
      registryTargets.filter((registry) => isPermitTarget(registry)).map((registry) => registry.id),
    );

    return rowLookupProblemsOf(
      fullSlice,
      (registryId, id) => {
        const listed = lookupEntriesByRegistryId.get(registryId)?.find((entry) => entry.id === id);
        if (listed !== undefined) return { label: listed.display || listed.code, validFrom: listed.validFrom, validTo: listed.validTo };
        const detail = unlistedDetailsByRegistryId.get(registryId)?.get(id);

        return detail === undefined
          ? undefined
          : { label: localized(detail.displayL10n) || detail.code, validFrom: detail.validFrom, validTo: detail.validTo };
      },
      (registryId) => permitRegistries.has(registryId),
    );
  }, [fullSlice, registryTargets, lookupEntriesByRegistryId, unlistedDetailsByRegistryId]);

  // ✎ UAT 08.11 (Water Report): рядки з утраченим посиланням і закриті місяці — у спільне сховище, з якого
  // читають Issues (пункт і пояснення) і рядок стану збереження. Зріз той самий, що в сітці (`rowAttention.ts`).
  // ✎ F13-p210: попередження перевірки (дозвіл не покриває місяці лише з обчисленими значеннями) — на самому рядку,
  // з результату перевірки, який уже читає Issues (`DocumentPage` → `publishRowFindings`).
  const rowFindings = useRowFindings();
  const rowWarnings = useMemo(
    () => (fullSlice === undefined ? new Map<string, string>() : rowWarningsOf(fullSlice, tableDefId, rowFindings)),
    [fullSlice, tableDefId, rowFindings],
  );

  // ✎ 12.11 (людина): місяць кожної місячної колонки — Issues називає закриті місяці рядка назвами.
  const columnMonths = useMonthColumnMonths(documentId, sheetDefId, periodKey, tableDefId, sheetCopyId);

  // ✎ B51 (3): назва запису довідника — для назви рядка без підпису (динамічна таблиця: «Type of equipment»).
  const lookupLabel = useCallback(
    (registryId: number, id: number): string | undefined => {
      const listed = lookupEntriesByRegistryId.get(registryId)?.find((entry) => entry.id === id);
      if (listed !== undefined) return listed.display || listed.code;
      const detail = unlistedDetailsByRegistryId.get(registryId)?.get(id);

      return detail === undefined ? undefined : localized(detail.displayL10n) || detail.code;
    },
    [lookupEntriesByRegistryId, unlistedDetailsByRegistryId],
  );

  useEffect(() => {
    if (fullSlice === undefined) return undefined;
    publishTableAttention(
      tableInstanceId,
      tableAttentionOf(fullSlice, rowLookupProblems, rowWarnings, tableDefId, columnMonths, lookupLabel),
    );

    return () => publishTableAttention(tableInstanceId, null);
  }, [fullSlice, tableInstanceId, rowLookupProblems, rowWarnings, tableDefId, columnMonths, lookupLabel]);

  /*
   * ⚠ `X-13`: довідники, що ЩЕ ЇДУТЬ. Редактор такої колонки показує
   * «завантаження», а не порожній перелік: порожній список оператор читає як
   * «довідник не наповнили» (коментар над `lookupError` нижче).
   */
  const lookupPending = useMemo(() => {
    const pendingIds = new Set<number>();
    if (registriesList.isPending) {
      for (const id of lookupRegistryDefIds) pendingIds.add(id);
    }

    lookupRegistryCodes.forEach(({ id }, index) => {
      if (lookupEntriesQueries.isPending[index] === true) pendingIds.add(id);
    });

    return pendingIds;
  }, [lookupRegistryDefIds, lookupRegistryCodes, lookupEntriesQueries.isPending, registriesList.isPending]);

  /*
   * ⛔ `R-01`: одиниці — для колонок `Unit`. Доти комірка одиниці була
   * текстовим полем, у яке `kg` набрати можна, а зберегти — ні: сервер чекає
   * ідентифікатор. Запит той самий, що й у решти екранів (`['units']`), тож
   * кеш спільний, і лише там, де колонка `Unit` справді є.
   */
  const hasUnitColumns = (data?.columns ?? []).some((column) => column.dataType === 'Unit');
  const units = useQuery({
    queryKey: queryKeys.units.all(),
    queryFn: () => apiFetch<UnitRef[]>('/api/v1/units'),
    enabled: hasUnitColumns,
    staleTime: 60 * 60 * 1000,
  });

  /*
   * ⛔ Відмова довідника — НЕ те саме, що «довідник ще їде» і не те саме, що
   * «колонку налаштовано без довідника». Коментар нижче (`gridColumns`) каже
   * правильну річ: редактор деградує до порожнього переліку, а не падає — і це
   * лишається. Але третій випадок — сервер ВІДМОВИВ — потрапляв у ту саму
   * гілку мовчки, і саме він коштує найдорожче.
   *
   * ⚠ Чому дорожче за решту цього класу: це єдине місце, яке щодня бачить
   * ОПЕРАТОР, а не адміністратор. Порожній список у комірці `Lookup` він читає
   * як «довідник не наповнили» — і або зупиняє заповнення й пише
   * конфігураторові неправдиву скаргу, або (комірка ж деградувала до тексту)
   * вписує значення руками, і в документ їде рядок, якого в довіднику немає.
   *
   * ⚠ Банер, а не тост: тост зникає за кілька секунд, а заповнення аркуша йде
   * годинами. Комірки при цьому лишаються робочими — відмова довідника не
   * привід забрати в оператора решту таблиці.
   */
  const lookupError =
    registriesList.error ?? lookupEntriesQueries.error;

  const refetchLookups = (): void => {
    void registriesList.refetch();
    lookupEntriesQueries.refetch.forEach((refetch) => void refetch());
  };

  /**
   * Підсумки колонок — `UI-08`.
   *
   * ⛔ Залежить і від `pending`: сума має відповідати тому, що ВИДНО, а
   * незбережена правка видна одразу. `pending` і так змінюється на кожну
   * правку (від нього залежить `flags` вище), тож жодного зайвого
   * перемальовування це не додає — саме тому підсумок і не живе в окремому
   * стані з власним оновленням.
   *
   * ⚠ Від `data` він теж залежить, а `data` після `CL-01…03` не
   * перезапитується на збереження — тобто лічильник рендерів на `PATCH` цей
   * рядок не рухає.
   */
  // ⛔ `P2`: підсумки рахуються від ВІДКЛАДЕНОГО `data` — перший малюнок сітки (перша
  // видима комірка) не чекає на суму 232 колонок; рядок підсумків дозаповнюється
  // наступним рендером, ще до першої прокрутки.
  // ✎ integ-table-filter-sort Q1: рядок підсумків — за ВСІМА рядками таблиці (значення документа), а не за показаними.
  const totalsData = useDeferredValue(baseView);
  const totals = useMemo(
    () =>
      totalsData === undefined ? new Map<string, ColumnTotal>() : columnTotals(totalsData, { pending, overrides }),
    [totalsData, pending, overrides],
  );

  // ⛔ `P2`: колонки НЕ залежать від мапи підсумків напряму. Вона потрібна лише підказці
  // комірки підсумків, а нова мапа (відкладений розрахунок, кожна правка) перебудовувала б
  // 232 визначення колонок і змушувала RevoGrid обробити їх знову. Підказку читаємо в момент
  // малювання з `ref`; сама комірка підсумків перемальовується зі зміною `pinnedTotals`.
  // ✎ integ-table-filter-sort: клік по заголовку — сортування, Shift — наступний рівень (лише колонки зрізу).
  const headerShift = useRef(false);
  const onHeaderSort = useCallback(
    (event: { detail?: { prop?: unknown } }) => {
      const prop = event.detail?.prop;
      if (typeof prop !== 'string' || fullSlice?.columns.some((column) => column.code === prop) !== true) return;
      setTableQuery({ ...tableQuery, sort: nextSort(tableQuery.sort, prop, headerShift.current) });
    },
    [fullSlice, tableQuery, setTableQuery],
  );
  const focusGrid = useCallback(() => {
    document.activeElement?.closest('[data-table-query-bar]')?.parentElement?.querySelector<HTMLElement>('revo-grid')?.focus();
  }, []);
  // Скільки показаних рядків після правок більше не відповідають умовам (лише при активних фільтрах).
  const deferredPending = useDeferredValue(pending);
  const staleCount = useMemo(
    () =>
      baseView === undefined || tableQuery.filters.length === 0 || view === undefined
        ? 0
        : countNonMatching(baseView, view.rows.map((row) => row.rowKey), tableQuery, { ...queryContextRef.current, pending: deferredPending }),
    [baseView, view, tableQuery, deferredPending],
  );
  const shownSum = useMemo(() => {
    if (view === undefined || queryView.result === null) return null;
    const code = [...tableQuery.filters.map((f) => f.col), ...tableQuery.sort.map((x) => x.col)].find((c) =>
      view.columns.some((column) => column.code === c && isTotalableColumn(column)),
    );
    const column = view.columns.find((item) => item.code === code);
    if (column === undefined) return null;
    const total = totalOfColumn(view, column, { pending: deferredPending, overrides });

    return { header: column.header, sum: total?.sum ?? '0', shown: queryView.result.matched, total: queryView.result.total };
  }, [view, queryView.result, tableQuery, deferredPending, overrides]);
  queryContextRef.current = {
    pending,
    overrides,
    labelOf: (column, value) =>
      column.lookupRegistryDefId === null ? value : (lookupLabel(column.lookupRegistryDefId, Number(value)) ?? value),
  };
  const totalsRef = useRef(totals);
  totalsRef.current = totals;
  const totalsView = useMemo<Pick<ReadonlyMap<string, ColumnTotal>, 'get'>>(
    () => ({ get: (code) => totalsRef.current.get(code) }),
    [],
  );

  // ✎ D-441: колонка місяця k таблиці `MonthsInColumns` позначається станом аркуша за період k.
  const monthStatus = useMonthColumnStatuses(documentId, sheetDefId, periodKey, tableDefId, sheetCopyId);

  // ✎ D-6: ціль рішень над місяцем (публікує рядок дій): колонка-ціль підсвічується, позначка стану доступного місяця — кнопка.
  const decisionView = useDecisionView(documentId, sheetDefId);
  const monthDecision = useMemo<MonthDecision | undefined>(
    () =>
      sheetDefId === undefined || decisionView.eligible.size === 0
        ? decisionView.targets.Submitted === null && decisionView.targets.Approved === null
          ? undefined
          : { view: decisionView, periodOf: columnMonths, choose: () => undefined }
        : {
            view: decisionView,
            periodOf: columnMonths,
            choose: (month, kind) => pickDecisionMonth(documentId, sheetDefId, month, kind),
          },
    [decisionView, columnMonths, documentId, sheetDefId],
  );

  const shownOverrides = useMemo(() => {
    if (rejections.size === 0 && pending.size === 0) return overrides;

    const merged = new Map(overrides);
    // ⛔ X2-02: незбережена правка — НОВІША за підтверджену підставу: підстава ставиться
    // лише при підтвердженні одиничної правки/протягування, а вставка й Undo/Redo
    // пишуть у сховище повз неї. Тут стояло `if (!merged.has(key))`, і після
    // «підтвердив 5 → вставив 7» екран показував 5, хоча піде 7 (суми колонок
    // — `gridTotals` — вже віддавали перевагу правці, тож екран і підсумок розходились).
    for (const edit of pending.values()) {
      const key = cellKey(edit.rowKey, edit.columnCode);
      merged.set(key, edit.isEmpty || edit.value === null ? '' : edit.value);
    }
    for (const rejection of rejections.values()) {
      const key = cellKey(rejection.edit.rowKey, rejection.edit.columnCode);
      if (!merged.has(key)) merged.set(key, rejection.edit.value);
    }

    return merged;
  }, [overrides, rejections, pending]);

  // ⛔ PSS-18: модель рядка — з кешу на рядок (`gridRowModels.ts`): правка однієї комірки перебудовує лише свій
  // рядок, а не 30 000 комірок таблиці 500×60 на кожне натискання.
  const [rowsCache] = useState(() => createGridRowsCache());
  const rows = useMemo(
    () => (data === undefined ? [] : rowsCache(data, shownOverrides)),
    [data, shownOverrides],
  );

  /*
   * ✎ DOCUX L2: «тут потрібне значення» — колонки шаблону `isRequired`, входи методологій із відповіді збереження
   * (`ECR-CALC-0437`) і «Missing input» з переліку проблем розрахунку — з ПОТОЧНИХ значень (`needsInput.ts`). Перелік
   * проблем читається з кешу сторінки (той самий ключ), без власного запиту сітки (`enabled: false`).
   */
  const issuesMonth = useQuery({
    queryKey: calculationIssuesKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId),
    enabled: false,
  });
  const issuesYear = useQuery({
    queryKey: calculationIssuesYearKey(documentId, periodKey, sheetCopyId),
    queryFn: () => getCalculationIssues(documentId, periodKey, sheetCopyId, true),
    enabled: false,
  });
  // ✎ Контракт doc-ux-server: перелік сервера по всіх рядках таблиці — читає `SheetTables` (той самий ключ), тут — кеш.
  const requiredServer = useQuery({
    queryKey: requiredInputsKey(documentId, tableInstanceId),
    queryFn: () => getRequiredInputs(documentId, tableInstanceId),
    enabled: false,
  });
  const needsSources = useMemo<NeedsInputSources | null>(() => {
    if (data === undefined || readOnly) return null;
    const byCode = new Map(data.columns.map((column) => [column.code, column]));
    const ownCopy = (issue: { readonly sheetCopyId?: number | null }): boolean => (issue.sheetCopyId ?? null) === sheetCopyId;

    return {
      columns: data.columns,
      rows: data.rows,
      shown: rows,
      blocked: requiredInputBlocked,
      warnings: requiredInputWarnings,
      issues: [...(issuesMonth.data?.items ?? []), ...(issuesYear.data?.items ?? [])].filter(ownCopy),
      server: Array.isArray(requiredServer.data?.cells) ? requiredServer.data.cells : [],
      lockedColumns: new Set(monthStatus.keys()),
      editable: (rowKey, code) => {
        const column = byCode.get(code);
        if (column === undefined || !decide(data, rowKey, column).editable) return false;
        const state = cellStateOf(data, rowKey, column, flags, readOnly);
        return state !== 'calculated' && state !== 'readOnly';
      },
    };
  }, [data, readOnly, rows, requiredInputBlocked, requiredInputWarnings, issuesMonth.data, issuesYear.data, requiredServer.data, sheetCopyId, flags, monthStatus]);
  const needsCells = useMemo<readonly NeedsInputCell[]>(() => (needsSources === null ? [] : needsInputCells(needsSources)), [needsSources]);
  // ✎ integ-missing-inputs-optional: нейтральна підказка «Required» (info) - окремо від вимог: не лічиться, не блокує.
  const needsInfo = useMemo(() => (needsSources === null ? new Map<string, string>() : needsInputInfoMap(needsInputInfoCells(needsSources))), [needsSources]);
  // ✎ DOCUX L9: рамка 2 px — після спроби подати (усі порожні обов'язкові) і на комірках, через які збереження відхилено.
  const emphasized = useNeedsInputEmphasis();
  const rejectedKeys = useMemo(
    () => new Set(requiredInputBlocked.map((cell) => cellKey(cell.rowKey, cell.columnCode))),
    [requiredInputBlocked],
  );
  const needsMaps = useMemo(() => {
    const keys = needsCells.map((cell) => cellKey(cell.rowKey, cell.columnCode));
    return { ...needsInputMaps(needsCells), info: needsInfo, strong: new Set(keys.filter((key) => emphasized || rejectedKeys.has(key))) };
  }, [needsCells, needsInfo, emphasized, rejectedKeys]);
  // ✎ DOCUX L7/L9 (замість банера №24 «Cannot save: N required column(s) missing»): рядок повідомлень — «Not saved: N
  // required cells empty · Go to next (F8)»; знімається, щойно ці комірки заповнено.
  const blockedLive = needsCells.filter((cell) => rejectedKeys.has(cellKey(cell.rowKey, cell.columnCode))).length;
  const blockedHosted = useNoticeHost(
    `required-blocked:${String(tableInstanceId)}:${String(periodKey)}`,
    blockedLive === 0
      ? null
      : {
          priority: 4,
          render: () => (
            <NoticeRow
              tone="error"
              text={t('document.notices.notSavedRequired', { count: blockedLive })}
              testId="notice-required-blocked"
              actions={[{ label: t('document.notices.goToNext'), keys: 'F8', run: () => void stepNeedsInput(1), testId: 'notice-required-next' }]}
            />
          ),
        },
  );
  const needsByColumn = useMemo(() => needsInputByColumn(needsCells), [needsCells]);
  const labeledForNeeds = data !== undefined && hasRowLabels(data);
  useEffect(() => {
    publishNeedsInput({
      tableInstanceId,
      tableDefId,
      periodKey,
      order: tableInstanceId,
      labelOffset: labeledForNeeds ? 1 : 0,
      // ✎ DOCUX L9: місяць колонки — щоб «Submit: квітень» рахував лише свої порожні комірки.
      cells: needsCells.map((cell) => ({ ...cell, ownerPeriodKey: columnMonths.get(cell.columnCode)?.periodKey ?? null })),
    });
  }, [needsCells, tableInstanceId, tableDefId, periodKey, labeledForNeeds, columnMonths]);
  useEffect(() => () => clearNeedsInput(tableInstanceId, periodKey), [tableInstanceId, periodKey]);
  useEffect(() => installNeedsInputKeys(), []);
  const needsHeader = useMemo(
    () => ({
      counts: needsByColumn,
      goTo: (columnCode: string) => {
        const first = needsCells.find((cell) => cell.columnCode === columnCode);
        if (first !== undefined) requestCellNavigation({ tableDefId, tableInstanceId, rowKey: first.rowKey, columnCode });
      },
    }),
    [needsByColumn, needsCells, tableDefId, tableInstanceId],
  );

  // ✎ D-603: тексти підказок PI — лінивим модулем, лише для зрізу з прив'язками (бюджет чанка сітки).
  const piText = usePiText(data?.sourceCells);

  // Лише при активних ФІЛЬТРАХ: «k з n» не потрібне, коли діє самo сортування.
  const groupCounts = useMemo(
    () => (tableQuery.filters.length === 0 || queryView.result === null ? undefined : queryView.result.groups),
    [tableQuery.filters.length, queryView.result],
  );
  const sortDirs = useMemo(
    () => new Map(tableQuery.sort.map((item) => [item.col, item.dir === 'asc' ? ('ascending' as const) : ('descending' as const)])),
    [tableQuery.sort],
  );
  const columns = useMemo(
    () =>
      data === undefined
        ? []
        : gridColumns(
            data,
            readOnly,
            flags,
            widths,
            needsMaps,
            saveErrorByCell,
            lookupEntriesByRegistryId,
            totalsView,
            lookupPending,
            units.data ?? null,
            navigatedCell,
            outOfWindow,
            unlistedLabelsByRegistryId,
            monthStatus,
            rowLookupProblems,
            rowWarnings,
            tableDefId,
            monthDecision,
            needsHeader,
            piText,
            sortDirs,
            groupCounts ?? NoGroupCounts,
          ),
    [
      data,
      readOnly,
      flags,
      widths,
      needsMaps,
      needsHeader,
      saveErrorByCell,
      lookupEntriesByRegistryId,
      totalsView,
      lookupPending,
      units.data,
      navigatedCell,
      outOfWindow,
      unlistedLabelsByRegistryId,
      monthStatus,
      rowLookupProblems,
      rowWarnings,
      tableDefId,
      monthDecision,
      piText,
      sortDirs,
      groupCounts,
    ],
  );

  // Групові заголовки (до 3 рівнів): сітці йде дерево `ColumnData`; панелі формул і стану
  // лишаються на плоскому `columns`. Без груп — той самий масив, шапка в один рядок.
  // ✎ Закріплення: типове правило залежить від ТИПІВ і шаблонних ширин колонок, не від ширин користувача
  // (перетягування межі не має перекидати закріплення); вибір користувача перекриває типове.
  const frozenDefault = useMemo(
    () =>
      data === undefined
        ? 0
        : defaultFrozenCount(
            hasRowLabels(data),
            frozenProbesOf(data.columns, data.headerGroups, (column) => columnWidth(undefined, column.widthPx)),
            RowLabelColumnWidth,
          ),
    [data],
  );
  const frozenCount = resolveFrozenCount(frozenOverride, frozenDefault, columns.length);
  // ⛔ Скільки колонок закріплено, читають слухачі подій сітки (ставляться один раз у `gridContainerRef`):
  // індекс у події RevoGrid відлічується від свого в'юпорту (`selection.ts: globalColumnOf`).
  const pinnedStartRef = useRef(0);
  pinnedStartRef.current = frozenCount;
  // ✎ (j) permit changes mid-month: the permit history (only tables with a permit column ask for it) marks the permit
  // cell of a row with history and the month cells shared by two permits (`withPermitMarks`).
  const hasPermitColumn = useMemo(() => {
    const permitRegistries = new Set(
      registryTargets.filter((registry) => isPermitTarget(registry)).map((registry) => registry.id),
    );

    return (data?.columns ?? []).some(
      (column) => column.dataType === 'Lookup' && column.lookupRegistryDefId !== null && permitRegistries.has(column.lookupRegistryDefId),
    );
  }, [data?.columns, registryTargets]);
  const permitHistory = usePermitHistory(documentId, periodKey, hasPermitColumn && tableDefId !== undefined);
  const permitMarks = useMemo(
    () => (tableDefId === undefined ? NoPermitMarks : permitGridMarksOf(permitHistory.data, tableDefId, sheetCopyId)),
    [permitHistory.data, tableDefId, sheetCopyId],
  );
  // ✎ B139 (B75): блокування рядків цієї таблиці — один запит на документ і період (спільний ключ усіх сіток).
  const lockTable = useMemo(
    () => (sheetCode === undefined || tableCode === undefined ? null : { sheetCode, tableCode, sheetCopyId }),
    [sheetCode, tableCode, sheetCopyId],
  );
  const rowLocks = useRowLocks(documentId, periodKey, lockTable !== null);
  const tableLocks = useMemo(
    () => (lockTable === null ? [] : (rowLocks.data ?? []).filter((lock) => belongsTo(lock, lockTable))),
    [rowLocks.data, lockTable],
  );
  const locksByRow = useMemo(
    () => (lockTable === null ? new Map<string, never>() : activeLocksByRow(tableLocks, lockTable)),
    [tableLocks, lockTable],
  );
  const frozenColumns = useMemo(() => {
    const frozen = applyFrozenColumns(columns, frozenCount);
    const marked = data === undefined ? frozen : withPermitMarks(frozen, data, permitMarks, rowKeyOf);

    return withRowLockMarks(marked, locksByRow, rowKeyOf);
  }, [columns, frozenCount, data, permitMarks, locksByRow]);

  // ✎ (j) j2: Enter/F2/double-click/typing on a month cell shared by two permits opens the split dialog, not the editor.
  const onBeforeEditStart = useCallback(
    (event: CustomEvent<{ prop?: unknown; model?: unknown }>) => {
      if (tableDefId === undefined) return;
      const target = splitTargetOfEditStart(
        permitMarks,
        event.detail,
        { documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId },
        rowKeyOf,
      );
      if (target === null) return;

      event.preventDefault();
      requestCellSplit(target);
    },
    [permitMarks, documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId],
  );

  const gridColumnData = useMemo(
    () => withHeaderGroups(frozenColumns, data?.headerGroups, data?.columns ?? []),
    [frozenColumns, data?.headerGroups, data?.columns],
  );

  // Зміна закріплення перебудовує в'юпорти: старе виділення/фокус (глобальні індекси) вказували б не туди.
  const lastFrozenCount = useRef(frozenCount);
  useEffect(() => {
    if (lastFrozenCount.current === frozenCount) return;
    lastFrozenCount.current = frozenCount;
    selection.current = null;
    publishFocus(tableInstanceId, periodKey, null);
    publishSelection(tableInstanceId, periodKey, null);
  }, [frozenCount, tableInstanceId, periodKey]);

  // ⚠ `overrides` перекриває значення зі зрізу лише для комірок, підтверджених
  // ЩОЙНО (`ФВ-2.16`, `#43`): сервер про них ще не знає, і без цього шару
  // підтверджений ввід зникав би з екрана до першого успішного збереження.
  //
  // ⛔ `V-01`: і ВІДХИЛЕНЕ значення лежить поверх зрізу. Без цього перший же
  // успішний патч іншої комірки перебудовував рядки зі зрізу, і в комірці з
  // червоним кутом показувалось старе збережене число замість `abc`, яке сервер
  // відхилив, — тобто маркер пояснював значення, якого на екрані немає.
  //
  // ⛔ `G1-04`: і ВСІ незбережені значення сховища, а не лише відхилені. Доти
  // тут стояло «лише відхилені — перебудова на кожну правку дорога», і екран
  // показував не те, що буде збережено: `source` замінює модель RevoGrid
  // цілком на кожну зміну `data`, тож після відповіді на збереження сусіднього
  // рядка чи перерахунку в комірці з позначкою «незбережено» стояло старе
  // число; вставка й Undo (у модель сітки вони не пишуть) були невидимі до
  // успіху, а після «зайнято»/мережі — взагалі; після повернення на аркуш
  // незбережене зникало з екрана. Людина бачила старе й вводила/вставляла
  // вдруге. Ціна — та сама, що вже платять `flags`/`columns`/`totals`: усі
  // вони й так перебудовуються на кожну зміну `pending`.
  // ✎ DOCUX L2: `shownOverrides` і `rows` перенесено вище — модель «потрібне значення» читає поточні значення до `columns`.


  /**
   * Закріплений рядок підсумків — `UI-08`.
   *
   * ⛔ `pinnedBottomSource` бібліотеки, а не власний `<div>` під сіткою.
   * Сітка горизонтально прокручується (до 60 колонок), і намальований поруч
   * рядок лишався б на місці, доки дані їдуть убік, — тобто підписував би
   * суми не тим колонкам. RevoGrid 4.11 закріплення знизу підтримує
   * (`pinnedBottomSource` у `@revolist/revogrid/dist/types/components.d.ts`),
   * і рядок прокручується разом із колонками.
   *
   * ⚠ Порожній масив, доки зрізу немає: `undefined` бібліотека читає як
   * «властивість не задано» і в частині шляхів падає на `.length`.
   */
  const pinnedTotals = useMemo<GridTotalsRow[]>(
    () =>
      data === undefined || totals.size === 0
        ? []
        : [
            totalsRow(
              data,
              totals,
              t('grid.totalsRowLabel'),
              hasRowLabels(data) ? RowLabelProp : null,
            ),
          ],
    [data, totals],
  );

  /**
   * Код одиниці чи запису довідника з буфера → ідентифікатор (`R-01`).
   *
   * ⛔ У аркуші Excel у колонці одиниці стоїть `kg`, а в колонці довідника —
   * `KZ` чи «Казахстан», а не внутрішні номери, яких людина не знає. Без цього
   * кожна така вставка діставала б `422` «expects the identifier». Збіг —
   * лише ТОЧНИЙ; інакше текст їде як є і відхиляється з поясненням.
   */
  const pastedIdentifierOf = useCallback(
    (text: string, column: ColumnDto | undefined): string => {
      if (column === undefined || text.trim().length === 0 || Number.isFinite(Number(text.trim()))) {
        return text;
      }

      if (column.dataType === 'Unit') {
        const id = unitIdOfCode(text, units.data ?? []);

        return id === null ? text : String(id);
      }

      if (column.dataType === 'Lookup' && column.lookupRegistryDefId !== null) {
        const id = lookupIdOfText(text, lookupEntriesByRegistryId.get(column.lookupRegistryDefId) ?? []);

        return id === null ? text : String(id);
      }

      return text;
    },
    [units.data, lookupEntriesByRegistryId],
  );

  /** Ctrl+V: розкладає буфер по сітці і відхиляє батч цілком, якщо є заборонені. */
  const onPaste = useCallback(
    (event: React.ClipboardEvent<HTMLDivElement>) => {
      // AN-28/L8-03: paste з поля відкритого редактора належить полю, не сітці.
      if (data === undefined || readOnly || isInCellEditor(event.target)) return;

      const text = event.clipboardData.getData('text/plain');
      if (text.length === 0) return;

      event.preventDefault();

      // ⛔ Аудит 2026-09-16 §10.1: тут стояв жорсткий якір
      // `{ rowIndex: 0, columnIndex: 0 }`. Оператор клацав рядок 50, колонку
      // «C3», вставляв блок з Excel — і значення лягали з рядка 1, колонки 1,
      // тихо перезаписуючи чужі, уже коректні дані; вставка при цьому
      // виглядала «успішною». Тепер якір — той, що його справді обрала людина
      // (`selection.ts`), а кут таблиці лишається лише як стан «нічого не
      // обрано»: Ctrl+V одразу після завантаження не має падати в нікуди.
      const anchor = selection.current?.anchor ?? TableCornerAnchor;

      // ⛔ `anchor.columnIndex` — індекс у сітці (див. `dataColumnIndexOf`):
      // на таблиці з підписами рядків без цієї поправки вставка лягала на
      // одну колонку правіше від тієї, куди справді клацнув оператор.
      const dataAnchor = {
        rowIndex: anchor.rowIndex,
        columnIndex: dataColumnIndexOf(anchor.columnIndex, data),
      };

      // ⛔ U1: неоднозначне число (`1,234` в en) відхиляється лише в числових
      // колонках (`clipboard.ts`, `readNumber`); у текстовій це просто текст.
      const numericCodes = new Set(
        data.columns
          .filter((column) => column.dataType === 'Decimal' || column.dataType === 'Int')
          .map((column) => column.code),
      );

      const plan = planPaste(
        parseClipboard(text),
        data.rows.map((row) => row.rowKey),
        data.columns.map((column) => column.code),
        dataAnchor,
        guardOf(data),
        (code) => numericCodes.has(code),
      );

      if (plan.rejected.length > 0) {
        setRejected(plan.rejected);
        return;
      }

      const versions = new Map(data.rows.map((row) => [row.rowKey, row.rowVersion]));
      const byCode = new Map(data.columns.map((column) => [column.code, column]));

      // ⛔ Округлення робиться ТУТ, до надсилання (ФВ-9.16c, D-116). Сервер
      // нічого не округлює: зайвий знак у ручному введенні — помилка автора, а
      // в аркуші Excel — норма джерела. Позначка ставиться лише на комірки, у
      // яких значення справді змінилося.
      const roundedNow: RoundedCell[] = [];

      const plannedEdits: PendingEdit[] = plan.targets.map((target) => {
        const column = byCode.get(target.columnCode);
        const value = coerce(pastedIdentifierOf(target.value, column), column?.dataType);

        if (column !== undefined) {
          // ⛔ Сюди йде СИРИЙ текст буфера, а не `coerce`-нуте число:
          // `Number(text)` уже втратив би знаки, яких у `decimal(25,16)`
          // рівно шістнадцять (`rounding.ts`).
          const fixed = roundToScale(target.value, column);

          if (fixed !== null) {
            // ✎ 2026-09-21: борг закрито. Тут стояло `const applied =
            // Number(fixed)` з поясненням «сервер десяткове рядком ще не
            // приймає» — тобто весь рядковий шлях округлення закінчувався
            // поверненням у `double` за один крок до мережі, і шістнадцятий
            // знак зникав саме на головному шляху введення. Після `e470777a`
            // сервер приймає `decimal` рядком, а `PatchCell.value` — `unknown`,
            // тож рядок їде як є: те, що показано оператору в переліку
            // «округлено», і те, що лежить у тілі запиту, — один і той самий
            // текст.
            roundedNow.push({
              rowKey: target.rowKey,
              columnCode: target.columnCode,
              original: target.value,
              applied: fixed,
            });

            return {
              rowKey: target.rowKey,
              columnCode: target.columnCode,
              value: fixed,
              isEmpty: false,
              baseVersion: versions.get(target.rowKey) ?? null,
              // ⚠ `G1-05`, L8-20: що людина бачила в кеші — за цим упізнається чужа правка.
              before: valueOf(data, target.rowKey, target.columnCode),
              // ⛔ X2-03: як і в `captureEdit` — текстову колонку звіряти дослівно (`G1-06`).
              ...(isTextColumnType(column.dataType) ? { text: true } : {}),
            };
          }
        }

        return {
          rowKey: target.rowKey,
          columnCode: target.columnCode,
          value,
          isEmpty: false,
          baseVersion: versions.get(target.rowKey) ?? null,
          before: valueOf(data, target.rowKey, target.columnCode),
          // ⛔ X2-03: без позначки `0012` і `12` для підтвердження «надіслано» — те саме число.
          ...(isTextColumnType(column?.dataType) ? { text: true } : {}),
        };
      });

      // ✎ D-461: комірки формул. Видалення там, де й так рахує формула, і нове значення в ручній комірці, формула
      // якої вже не дозволяє ручного, — не надсилаються; нові ручні значення — з однією причиною на вставку.
      const overrideSplit = splitOverrideEdits(data, plannedEdits);
      const edits = overrideSplit.kept;
      if (overrideSplit.restoreOnly.length > 0) showWarning(t('grid.formulaOverride.restoreOnly'));
      if (edits.length === 0) return;

      const needing = cellsNeedingConfirmation(data, edits);

      const commit = (): void => {
        // ⚠ Позначка підтвердження — ДО `saveThroughStore`: той одразу будує
        // запит, і прапорець `confirmed` читається саме в ту мить.
        markConfirmed(tableInstanceId, periodKey, needing);

        // ⚠ Позначки попередньої вставки знімаються: інакше через десять вставок
        // половина таблиці була б помічена, і лічильник перестав би щось значити.
        setRounded(roundedNow);
        setRoundedNoticeOpen(roundedNow.length > 0);

        // ⚠ Уся вставка — ОДИН крок історії: інакше одне Ctrl+V з'їдало б усю
        // глибину, а Ctrl+Z відкочував би її по комірці.
        history.current.push(withOverrideHistory(data, tableInstanceId, periodKey, {
          label: t('grid.paste', { count: edits.length }),
          // ⚠ `G1-05`: «було» — те, що людина БАЧИЛА: незбережене поверх кешу.
          // Інакше Undo вставки поверх незбереженої правки відновлював би
          // збережене, а не те, що стояло на екрані.
          edits: edits.map<CellEdit>((edit) => {
            const held = pendingSlice(tableInstanceId, periodKey).get(pendingCellKey(edit));

            return {
              rowKey: edit.rowKey,
              columnCode: edit.columnCode,
              before: held === undefined ? valueOf(data, edit.rowKey, edit.columnCode) : held.isEmpty ? null : held.value,
              after: edit.value,
            };
          }),
        }));

        touchHistory();
        saveThroughStore(edits);

        // ⛔ F6-03: що не вмістилося в таблицю, не вставлено — і людині це сказано.
        if (plan.clipped.rows > 0 || plan.clipped.columns > 0) {
          showWarning(t('grid.pasteClipped', { rows: plan.clipped.rows, columns: plan.clipped.columns }));
        }
      };

      // ⛔ `ФВ-2.16`: вставка в комірки `AllowWithConfirmation` ішла повз діалог
      // одиничної правки (`onBeforeEdit` бачить лише введення в комірку).
      // Один діалог на весь пакет; «Скасувати» — пакет не застосовано ЦІЛКОМ.
      const proceed = (): void => {
        if (needing.length > 0) {
          setBatchConfirm({ count: needing.length, apply: commit });
          return;
        }

        commit();
      };

      // ✎ D-461: спершу причина ручного значення (одна на вставку); «Скасувати» — вставку не застосовано.
      if (overrideSplit.reasonCells.length > 0) {
        setOverrideRequest({
          count: overrideSplit.reasonCells.length,
          initialReason: '',
          kind: overrideKindOf(data, overrideSplit.reasonCells),
          apply: (reason) => {
            markOverrideReason(tableInstanceId, periodKey, overrideSplit.reasonCells, reason);
            proceed();
          },
        });
        return;
      }

      proceed();
    },
    [data, readOnly, saveThroughStore, touchHistory, pastedIdentifierOf, tableInstanceId, periodKey],
  );

  /**
   * Захоплює правку в `pending`/історію і планує автозбереження.
   *
   * ⛔ Спільна для двох джерел правки: клавіатура (`onAfterEdit`, нижче) і
   * підтверджена комірка `AllowWithConfirmation` (`onConfirmEdit`, `#43`).
   * Друга копія цієї логіки розійшлася б із першою на першій же зміні
   * правила історії чи дебаунсу.
   */
  // AN-39/L8-15: чи людина щось вводила в поточному редакторі (див. `editorTouched.ts`).
  const editorTouched = useRef<EditorTouched | null>(null);
  const untouchedEditor = (): boolean => editorTouched.current?.isTouched() === false;

  const applyEditedValue = useCallback(
    (signal: { columnCode: string; rowKey: string; raw: string; untouched?: boolean }) => {
      if (data === undefined) return null;

      // ⛔ `G1-02`: повернення до збереженого, поки летить інше значення комірки, —
      // нова правка, а не скасування (`captureOverInFlight`).
      const captured =
        captureEdit(data, signal) ??
        captureOverInFlight(data, signal, inFlightEdit(tableInstanceId, periodKey, signal));
      // ⚠ `X2-01`: незбережене значення комірки — те, що людина зараз бачить.
      const held = pendingSlice(tableInstanceId, periodKey).get(pendingCellKey(signal));
      if (captured === null) {
        // ⛔ `V-01`: повернення збереженого значення в комірку з незбереженою
        // (зокрема відхиленою) правкою — це скасування правки, а не «нічого».
        // ⛔ `X2-01`: і це КРОК історії `{показане → збережене}` — без нього
        // Ctrl+Z попереднього кроку бачив збережене замість свого `after` і
        // хибно казав «змінено після кроку».
        if (held !== undefined && revertsToSaved(data, signal)) {
          const step = revertStep(data, signal, held);
          if (step !== null) {
            history.current.push(
              withOverrideHistory(
                data,
                tableInstanceId,
                periodKey,
                {
                  label: t('grid.edit', {
                    column: columnIndexOf(data).get(signal.columnCode)?.header ?? signal.columnCode,
                  }),
                  edits: [step],
                },
                true,
              ),
            );
            touchHistory();
          }

          discardPendingEdit(tableInstanceId, periodKey, signal);
        }

        return null;
      }

      // ⛔ `X2-01`: «було» кроку — показане (незбережене поверх кешу), як у
      // вставки (`G1-05`); `captureEdit` бачить лише кеш. Повторне введення того
      // самого незбереженого значення кроку не пише.
      const step = asShownStep(data, captured.step, held);
      if (step !== null) {
        history.current.push(
          withOverrideHistory(data, tableInstanceId, periodKey, {
            label: t('grid.edit', { column: captured.columnHeader }),
            edits: [step],
          }),
        );

        touchHistory();
      }

      // ⚠ `D14-12`: правка потрапляє у сховище ДОКУМЕНТА одразу, ще до
      // будь-якого надсилання. Саме тому вона переживає і розмонтування
      // сітки, і перемикання аркуша — компонент більше не єдине місце, де
      // вона існує.
      putPendingEdit(tableInstanceId, periodKey, captured.pending);

      // ⚠ Кожна правка ПЕРЕЗАПУСКАЄ дебаунс (`B-35`, `#38`): збереження йде
      // через 500 мс тиші ПІСЛЯ ОСТАННЬОЇ правки, а не після першої — інакше
      // швидкий ряд натисків Tab відсилав би окремий запит на кожну клітину.
      // Дебаунсер один на документ (`autosave.ts`), і він переживе цю сітку.
      scheduleAutosave();

      return captured;
    },
    [data, touchHistory, tableInstanceId, periodKey],
  );

  /**
   * ✎ D-461: «Повернути формулу» — ручні комірки виділення (кнопка тулбара; Delete на комірці робить те саме).
   * ⚠ Лише ті, що сервер дає писати (`decide`): інакше кнопка обіцяла б те, що `captureEdit` відкине.
   */
  const restorableCells = useMemo(() => {
    if (view === undefined || readOnly) return [];
    const current = view;
    const columns = columnIndexOf(current);

    return restorableCellsIn(current, styleSelection, styleOffset).filter((cell) => {
      const column = columns.get(cell.columnCode);
      return column !== undefined && decide(current, cell.rowKey, column).editable;
    });
  }, [view, readOnly, styleSelection, styleOffset]);

  const restoreFormula = useCallback(() => {
    for (const cell of restorableCells) {
      const captured = applyEditedValue({ rowKey: cell.rowKey, columnCode: cell.columnCode, raw: '' });
      if (captured !== null) {
        setOverrides((current) => new Map(current).set(cellKey(cell.rowKey, cell.columnCode), null));
      }
    }
  }, [restorableCells, applyEditedValue]);

  /*
   * ✎ D-603: «Прив'язати до PI…» для ОДНІЄЇ виділеної місячної комірки без прив'язки — право `Integration.Manage`
   * (як у вкладці «PI» конструктора). Діалог — лінивим чанком (`GridBindingHost` → `useBindingModal`); після запису
   * зріз перечитується, і на комірці з'являється позначка «PI».
   */
  // ⚠ Профіль — лише з кешу (`enabled: false`): його вже читає оболонка застосунку; сітка не шле зайвого `GET /me`.
  const me = useQuery<MeDto>({ queryKey: MeQueryKey, enabled: false }).data;
  const canBindPi = Array.isArray(me?.permissions) && can(me, PiBindPermission);
  const [piBindRequest, setPiBindRequest] = useState<GridBindingRequest | null>(null);
  const piBindTarget = useMemo(
    () =>
      !canBindPi || view === undefined
        ? null
        : gridBindingTargetOf({
            slice: view,
            tableDefId,
            columnMonths,
            range: styleSelection,
            labelOffset: styleOffset,
            rowLabel: (rowKey) => rowDisplayName(view, rowKey),
          }),
    [canBindPi, view, tableDefId, columnMonths, styleSelection, styleOffset],
  );

  /**
   * Протягування маркером заповнення — тим самим шляхом, що й вставка.
   *
   * ⚠ Правила комірки ті самі, що в ручного введення (`captureEdit`: право,
   * read-only, приведення типу, «нічого не змінилось»); збереження — як у
   * вставки: ОДИН крок історії і ОДИН пакет у сховище (`saveThroughStore`,
   * `putPendingEdits`) — поштучний цикл повернув би квадратичну вартість
   * (`D16-02`).
   */
  const applyRangeEdit = useCallback(
    (
      detail: RangeEditDetail,
      confirmed = false,
      // ✎ D-461: комірки формул, які пакет пропускає (`splitOverrideEdits`), і чи сітка значень НЕ намалювала
      // (`onBeforeRangeEdit` заблокував діапазон) — тоді значення кладуться поверх зрізу тут, як і в підтвердженого.
      override: { skip: ReadonlySet<string>; blocked: boolean } | null = null,
    ) => {
      if (data === undefined) return;

      const range = captureRange(data, detail, rowKeyOf);

      // ⛔ `G1-02`: як і в ручного введення — повернення до збереженого, поки
      // летить інше значення комірки, їде слідом, а не знімає правку.
      const captured =
        override === null
          ? [...range.captured]
          : range.captured.filter((edit) => !override.skip.has(cellKey(edit.pending.rowKey, edit.pending.columnCode)));
      const reverted: typeof range.reverted = [];
      for (const signal of range.reverted) {
        const over = captureOverInFlight(data, signal, inFlightEdit(tableInstanceId, periodKey, signal));
        if (over === null) reverted.push(signal);
        else captured.push(over);
      }

      if (confirmed || override?.blocked === true) {
        // ⛔ Підтверджене протягування (`ФВ-2.16`) сітка НЕ намалювала:
        // `onBeforeRangeEdit` заблокував його до діалогу. Тож значення кладуться
        // поверх зрізу тут — як і в підтвердженої одиничної правки
        // (`onConfirmEdit`), — інакше вони з'явилися б лише після збереження.
        if (confirmed) {
          markConfirmed(
            tableInstanceId,
            periodKey,
            cellsNeedingConfirmation(data, captured.map((edit) => edit.pending)),
          );
        }
        setOverrides((current) => {
          const next = new Map(current);
          for (const edit of captured) {
            next.set(cellKey(edit.pending.rowKey, edit.pending.columnCode), edit.pending.value);
          }

          return next;
        });
      }

      // ⛔ `V-01`: повернення до збереженого значення в комірці з незбереженою
      // правкою — скасування цієї правки, як і в ручного введення.
      // ⛔ `X2-01`: кроки історії будуються ДО зняття правок і `saveThroughStore`:
      // «було» — показане (незбережене поверх кешу), як у вставки (`G1-05`), а
      // повернення до збереженого — теж крок `{показане → збережене}`.
      const slice = pendingSlice(tableInstanceId, periodKey);
      const columns = columnIndexOf(data);
      const steps: CellEdit[] = [];
      const stepHeaders: string[] = [];
      for (const edit of captured) {
        const step = asShownStep(data, edit.step, slice.get(pendingCellKey(edit.step)));
        if (step === null) continue;
        steps.push(step);
        stepHeaders.push(edit.columnHeader);
      }
      const capturedSteps = steps.length;
      for (const signal of reverted) {
        const step = revertStep(data, signal, slice.get(pendingCellKey(signal)));
        if (step === null) continue;
        steps.push(step);
        stepHeaders.push(columns.get(signal.columnCode)?.header ?? signal.columnCode);
      }

      // ✎ D-461: стан «ручне / формула» кроків — ДО зняття правок (його «до» читає незбережене зі сховища).
      const historySteps = [
        ...withOverrideHistory(data, tableInstanceId, periodKey, { edits: steps.slice(0, capturedSteps) }).edits,
        ...withOverrideHistory(data, tableInstanceId, periodKey, { edits: steps.slice(capturedSteps) }, true).edits,
      ];

      for (const signal of reverted) {
        if (slice.has(pendingCellKey(signal))) discardPendingEdit(tableInstanceId, periodKey, signal);
      }

      if (steps.length > 0) {
        // ⚠ Окремого ключа каталогу для протягування немає — підпис кроку
        // `grid.edit` з переліком колонок (новий ключ = рядок сіду).
        history.current.push({
          label: t('grid.edit', { column: [...new Set(stepHeaders)].join(', ') }),
          edits: historySteps,
        });

        touchHistory();
      }

      if (captured.length === 0) return;

      saveThroughStore(captured.map((edit) => edit.pending));
    },
    [data, saveThroughStore, touchHistory, tableInstanceId, periodKey],
  );

  /**
   * Правка з клавіатури.
   *
   * ⛔ Без цього обробника grid показував би введене значення і **не зберігав
   * його**: RevoGrid тримає правку у власній моделі й не знає ні про наш
   * batch-PATCH, ні про історію. Дефект без жодної ознаки збою — таблиця
   * виглядає заповненою, доки її не перевідкриють.
   */
  const onAfterEdit = useCallback(
    (event: { detail: unknown }) => {
      if (data === undefined || readOnly) return;

      // ⛔ Протягування маркером заповнення приходить ДІАПАЗОННОЮ формою
      // (`rangeEdit.ts`) — без `prop`/`val`. Доти воно малювалось у сітці й не
      // доходило ні до сховища, ні до PATCH.
      if (isRangeEdit(event.detail)) {
        applyRangeEdit(event.detail);
        return;
      }

      const detail = event.detail as
        | { prop?: string | number; model?: unknown; val?: unknown }
        | undefined;

      // L8-07: значення не обрано (див. `onBeforeEdit`) - нічого не застосовуємо.
      if (detail !== undefined && 'val' in detail && detail.val === undefined) return;

      const untouched = untouchedEditor();
      editorTouched.current?.reset();

      applyEditedValue({
        columnCode: detail?.prop === undefined ? '' : String(detail.prop),
        rowKey: rowKeyOf(detail?.model),
        raw: String(detail?.val ?? ''),
        untouched,
      });
    },
    [data, readOnly, applyEditedValue, applyRangeEdit],
  );

  /**
   * `beforeedit`: гейт підтвердження для `AllowWithConfirmation` (`ФВ-2.16`,
   * `#43`).
   *
   * ⛔ Значення блокується СИНХРОННО — `event.preventDefault()` до того, як
   * RevoGrid встигне застосувати його до комірки (`onCellEdit` бібліотеки
   * читає `defaultPrevented` одразу після `emit`). Показ модалки й клік
   * оператора — АСИНХРОННІ, а `beforeedit` ні: єдиний спосіб встигнути
   * запитати підтвердження — не дати grid застосувати значення самому, а
   * застосувати його самим, ПІСЛЯ відповіді, через `applyEditedValue`.
   *
   * ⚠ Комірку без вимоги підтвердження обробник не чіпає взагалі: звичайна
   * правка йде далі своїм шляхом, `afteredit` спрацьовує як завжди.
   */
  const onBeforeEdit = useCallback(
    (event: { detail: unknown; preventDefault: () => void }) => {
      if (data === undefined || readOnly) return;

      const detail = event.detail as
        | { prop?: string | number; model?: unknown; val?: unknown }
        | undefined;

      // AN-39/L8-07 (Q10=A): редактор без `getValue` (список, довідник, одиниця, Bool)
      // при кліку повз (`applyOnClose`) віддає `val === undefined` - значення не обрано.
      // Це не «очистити комірку» і не «записати default»: правка скасовується, сітка
      // не застосовує `undefined` у свою модель.
      if (detail !== undefined && 'val' in detail && detail.val === undefined) {
        event.preventDefault();
        return;
      }

      const columnCode = detail?.prop === undefined ? '' : String(detail.prop);
      const column = data.columns.find((candidate) => candidate.code === columnCode);
      if (column === undefined) return;

      const rowKey = rowKeyOf(detail?.model);

      // ✎ D-461: комірка формули. Delete там, де й так рахує формула, — нічого (сітка не має показати порожнечу);
      // нове значення в ручній комірці, формула якої вже не дозволяє ручного, — відмова з поясненням; нове ручне
      // значення — лише з причиною (діалог). Видалення в ручній комірці (повернення формули) іде звичайним шляхом.
      const raw = String(detail?.val ?? '');
      // ✎ fx-doc-workflow-ux AC-2 (A-07): нечислове в числовій комірці не доходить до сервера — правка не застосовується,
      // людина бачить причину (комірка лишається зі збереженим значенням), а не вічний «Retry save».
      if (NumericTypes.has(column.dataType)) {
        const problem = numericInputProblem(raw);
        if (problem !== null) {
          event.preventDefault();
          showNumericProblem(problem, column.header);
          return;
        }
      }

      const intent = overrideIntentOf(data, rowKey, columnCode, coerce(raw, column.dataType));
      if (intent === 'noop') {
        event.preventDefault();
        return;
      }

      if (intent === 'restoreOnly') {
        event.preventDefault();
        showWarning(t('grid.formulaOverride.restoreOnly'));
        return;
      }

      if (intent === 'reason') {
        if (captureEdit(data, { columnCode, rowKey, raw, untouched: untouchedEditor() }) === null) return;

        event.preventDefault();
        const confirmHint = confirmationOf(data, rowKey, column);
        setOverrideRequest({
          count: 1,
          initialReason: manualCellOf(data, rowKey, columnCode)?.reason ?? '',
          kind: overrideKindOf(data, [{ rowKey, columnCode }]),
          apply: (reason) => {
            markOverrideReason(tableInstanceId, periodKey, [{ rowKey, columnCode }], reason);

            // Комірка ще й `AllowWithConfirmation` (`ФВ-2.16`) — далі звичайне підтвердження.
            if (confirmHint !== null) {
              setConfirmRequest({ rowKey, columnCode, value: detail?.val, hint: confirmHint });
              return;
            }

            const captured = applyEditedValue({ rowKey, columnCode, raw });
            if (captured !== null) {
              setOverrides((current) => new Map(current).set(cellKey(rowKey, columnCode), captured.pending.value));
            }
          },
        });
        return;
      }

      const hint = confirmationOf(data, rowKey, column);
      if (hint === null) return;

      // AN-39/L8-15: незмінене значення (зокрема показаний default) - не правка (`captureEdit`
      // поверне null), тож і модалки підтвердження немає.
      if (
        captureEdit(data, { columnCode, rowKey, raw: String(detail?.val ?? ''), untouched: untouchedEditor() }) ===
        null
      ) {
        return;
      }

      event.preventDefault();
      setConfirmRequest({ rowKey, columnCode, value: detail?.val, hint });
    },
    [data, readOnly, applyEditedValue, tableInstanceId, periodKey],
  );

  /** Оператор підтвердив правку поза вікном доступу (`ФВ-2.16`, `#43`). */
  const onConfirmEdit = useCallback(() => {
    if (confirmRequest === null) return;

    // ⛔ Сервер відхиляє правку такої комірки без прапорця `confirmed`
    // (`ФВ-2.16`); позначка — ДО захоплення, бо автозбереження може будувати
    // запит будь-коли після нього.
    markConfirmed(tableInstanceId, periodKey, [confirmRequest]);

    const captured = applyEditedValue({
      rowKey: confirmRequest.rowKey,
      columnCode: confirmRequest.columnCode,
      raw: String(confirmRequest.value ?? ''),
    });

    // ⚠ Підстава ставиться ЛИШЕ якщо правка справді захоплена: відмова
    // `applyEditedValue` (право забрали між показом діалогу й кліком) не
    // повинна намалювати значення, якого сервер не отримає ніколи.
    if (captured !== null) {
      setOverrides((current) => {
        const next = new Map(current);
        next.set(cellKey(confirmRequest.rowKey, confirmRequest.columnCode), captured.pending.value);

        return next;
      });
    }

    setConfirmRequest(null);
  }, [confirmRequest, applyEditedValue, tableInstanceId, periodKey]);

  /**
   * `beforerangeedit`: протягування маркером заповнення через комірки
   * `AllowWithConfirmation` (`ФВ-2.16`).
   *
   * ⛔ Той самий прийом, що й `onBeforeEdit`: RevoGrid застосовує діапазон
   * (`setRangeData`) одразу після цієї події, а діалог — асинхронний. Тому
   * діапазон блокується СИНХРОННО (`preventDefault`), а застосовуємо його самі
   * після «Продовжити» (`applyRangeEdit(…, true)`). «Скасувати» не має чого
   * відкочувати: сітка значень так і не намалювала.
   *
   * ⚠ Протягування без таких комірок обробник не чіпає — воно йде звичайним
   * шляхом `afteredit` → `applyRangeEdit`.
   */
  const onBeforeRangeEdit = useCallback(
    (event: { detail: unknown; preventDefault: () => void }) => {
      if (data === undefined || readOnly || !isRangeEdit(event.detail)) return;

      const detail = event.detail;
      const { captured } = captureRange(data, detail, rowKeyOf);

      // ✎ D-461: комірки формул у діапазоні (протягування, Delete на кількох комірках).
      const split = splitOverrideEdits(
        data,
        captured.map((edit) => edit.pending),
      );
      const skipped = [...split.noop, ...split.restoreOnly];
      const touchesFormulas = skipped.length > 0 || split.reasonCells.length > 0;

      const needing = cellsNeedingConfirmation(data, split.kept);
      if (needing.length === 0 && !touchesFormulas) return;

      event.preventDefault();
      if (split.restoreOnly.length > 0) showWarning(t('grid.formulaOverride.restoreOnly'));

      const override = touchesFormulas
        ? { skip: new Set(skipped.map((edit) => cellKey(edit.rowKey, edit.columnCode))), blocked: true }
        : null;
      const proceed = (): void => {
        if (needing.length > 0) {
          setBatchConfirm({ count: needing.length, apply: () => applyRangeEdit(detail, true, override) });
          return;
        }

        applyRangeEdit(detail, false, override);
      };

      if (split.reasonCells.length > 0) {
        setOverrideRequest({
          count: split.reasonCells.length,
          initialReason: '',
          kind: overrideKindOf(data, split.reasonCells),
          apply: (reason) => {
            markOverrideReason(tableInstanceId, periodKey, split.reasonCells, reason);
            proceed();
          },
        });
        return;
      }

      proceed();
    },
    [data, readOnly, applyRangeEdit, tableInstanceId, periodKey],
  );

  const onConfirmBatch = useCallback(() => {
    const request = batchConfirm;
    setBatchConfirm(null);
    request?.apply();
  }, [batchConfirm]);

  /**
   * Ctrl+C: віддає ВИДІЛЕНЕ у форматі, який приймає Excel.
   *
   * ⛔ Аудит 2026-09-16 §10.1: тут стояло `data.rows.map(...)` — уся таблиця,
   * незалежно від виділення. Ctrl+C після виділення двох комірок кладе в буфер
   * тисячі, і вставлене далі в Excel не має нічого спільного з тим, що людина
   * позначила.
   *
   * ⚠ Виділення читається з `ref`, а не питається в сітки: `getSelectedRange()`
   * кореневого елемента віддає ОБІЦЯНКУ, а після завершення цього обробника
   * `event.clipboardData` більше не приймає запис — чекати тут неможливо
   * фізично (`selection.ts`).
   *
   * ⚠ «Нічого не виділено» лишається «уся таблиця» — свідома деградація:
   * порожній буфер на Ctrl+C виглядав би як несправність, а в Excel Ctrl+C без
   * виділення так само працює по всьому, що є під фокусом.
   */
  // T4-08: текст буфера - окремо від події, бо відкладене копіювання (після вікна коміту)
  // події вже не має й пише через `navigator.clipboard`.
  const copyText = useCallback((): string | null => {
    if (data === undefined) return null;

    // ⛔ `selection.current.range.from/toColumn` — індекси в сітці (див.
    // `dataColumnIndexOf`): без поправки Ctrl+C на таблиці з підписами
    // рядків копіював вікно, зсунуте на одну колонку, і за межею вибраного
    // діапазону міг прихопити зайву колонку.
    const range =
      selection.current === null
        ? null
        : clampSelection(
            {
              ...selection.current.range,
              fromColumn: dataColumnIndexOf(selection.current.range.fromColumn, data),
              toColumn: dataColumnIndexOf(selection.current.range.toColumn, data),
            },
            data.rows.length,
            data.columns.length,
          );

    const rows = range === null ? data.rows : data.rows.slice(range.fromRow, range.toRow + 1);
    const columns =
      range === null ? data.columns : data.columns.slice(range.fromColumn, range.toColumn + 1);

    // ⛔ `cellText`, а не `String(...)`: після `e470777a` десяткове приходить
    // рядком у масштабі колонки, і `String()` клав би в буфер
    // `5.0000000000` замість `5` — у КОЖНУ комірку аркуша, який оператор
    // потім вставляє в Excel. Число те саме, аркуш — нечитабельний.
    return toClipboard(rows.map((row) => columns.map((column) => cellText(row.cells[column.code]))));
  }, [data]);

  const onCopy = useCallback(
    (event: React.ClipboardEvent<HTMLDivElement>) => {
      const text = copyText();
      if (text === null) return;

      event.preventDefault();
      event.clipboardData.setData('text/plain', text);
    },
    [copyText],
  );

  const applyHistory = useCallback(
    (edits: CellEdit[] | null) => {
      // ⛔ F6-04: у режимі лише для читання (подано, закритий період, вузький
      // екран) крок не пишеться — як і решта шляхів запису (`onPaste`, правки
      // діапазону). Інакше екран показував «скасоване» значення в поданому
      // аркуші, а відмовлений сервером пакет висів «не збережено» й блокував вихід.
      if (edits === null || data === undefined || readOnly) return;

      const rowsByKey = rowIndexOf(data);
      const columnsByCode = columnIndexOf(data);
      const unsaved = pendingSlice(tableInstanceId, periodKey);

      // ⛔ `G1-05`: Undo/Redo скасовує СВІЙ крок, а не те, що відтоді записав
      // хтось інший (колега, імпорт, перерахунок після Recall). Доти крок ішов
      // наосліп зі свіжою версією рядка й без `before` — сторож L8-20 мовчав, і
      // сервер приймав запис поверх чужого значення. Тепер комірка, у якій
      // зараз НЕ те значення, яке крок мав там лишити (`edit.before` — для
      // Undo це його `after`, `UndoStack.undo` міняє їх місцями), не чіпається,
      // а людині сказано, скільки таких. Обрано найбезпечніше для даних: чуже
      // значення не затирається мовчки; перезаписати його можна звичайним
      // введенням. «Показане» — незбережене зі сховища, якщо воно є, інакше кеш.
      // Перевіряється ПЕРША зміна кожної комірки в порядку застосування: крок із
      // двома правками однієї комірки інакше впирався б у проміжне значення.
      const decided = new Map<string, boolean>();
      const applicable: CellEdit[] = [];
      for (const edit of edits) {
        const key = cellKey(edit.rowKey, edit.columnCode);
        let ok = decided.get(key);
        if (ok === undefined) {
          const held = unsaved.get(pendingCellKey(edit));
          const shown =
            held === undefined
              ? valueOf(data, edit.rowKey, edit.columnCode, rowsByKey)
              : held.isEmpty
                ? null
                : held.value;
          // ✎ D-461: крок чекає, що комірку рахує ФОРМУЛА (`manualBefore === null`), — число там могло змінитися
          // перерахунком, і це не «чужа правка»: звіряється стан (немає ручного значення ні в зрізі, ні в
          // незбереженому), а не число.
          ok =
            edit.manualBefore === null
              ? (held === undefined
                  ? manualCellOf(data, edit.rowKey, edit.columnCode) === null
                  : held.isEmpty || held.value === null || held.value === undefined)
              : sameColumnValue(columnsByCode.get(edit.columnCode)?.dataType, shown, edit.before);
          decided.set(key, ok);
        }
        if (ok) applicable.push(edit);
      }

      const skipped = [...decided.values()].filter((ok) => !ok).length;
      if (skipped > 0) showWarning(t('grid.undoChangedSince', { count: skipped }));

      touchHistory();

      if (applicable.length === 0) return;

      // ✎ D-461: стан «після» — ручне значення з ТІЄЮ САМОЮ причиною (позначка до запиту: її читає `buildRequest`)
      // або повернення формули (значення `null`, причина не потрібна).
      for (const edit of applicable) {
        const write = historyWriteOf(edit);
        if (write.reason !== null) markOverrideReason(tableInstanceId, periodKey, [edit], write.reason);
      }

      saveThroughStore(
        applicable.map((edit) => ({
          rowKey: edit.rowKey,
          columnCode: edit.columnCode,
          value: historyWriteOf(edit).value,
          isEmpty: false,
          baseVersion: rowsByKey.get(edit.rowKey)?.rowVersion ?? null,
          // ⚠ L8-20: значення кешу в мить кроку — за ним `withKnownVersions`
          // упізнає чужу правку, якщо крок чекатиме повтору.
          before: valueOf(data, edit.rowKey, edit.columnCode, rowsByKey),
          // ⛔ X2-03: текстова колонка — звіряти дослівно (`G1-06`), як у `captureEdit`.
          ...(isTextColumnType(columnsByCode.get(edit.columnCode)?.dataType) ? { text: true } : {}),
        })),
      );
    },
    [data, readOnly, saveThroughStore, touchHistory, tableInstanceId, periodKey],
  );

  /** ✎ fx-doc-workflow-ux AC-2: «Відкинути» — усі незбережені правки повертаються до збереженого значення. */
  const discardUnsaved = useCallback(() => {
    for (const edit of [...pending.values()]) discardPendingEdit(tableInstanceId, periodKey, edit);
  }, [pending, tableInstanceId, periodKey]);

  // ✎ fx-doc-workflow-ux AC-2 (A-22): ввід у комірку лише для читання не мовчить — коротке пояснення (раз на комірку).
  const readOnlyHinted = useRef<string | null>(null);
  const explainReadOnlyKey = useCallback(
    (event: React.KeyboardEvent<HTMLDivElement>) => {
      if (data === undefined || readOnly || event.key.length !== 1) return;
      if (isInCellEditor(event.target)) return;
      if (event.target instanceof Element && event.target.closest('input,textarea,select,[contenteditable="true"]') !== null) return;

      const anchor = selection.current?.anchor;
      if (anchor === undefined) return;

      const row = data.rows[anchor.rowIndex];
      const column = data.columns[dataColumnIndexOf(anchor.columnIndex, data)];
      if (row === undefined || column === undefined) return;

      const decision = decide(data, row.rowKey, column);
      const place = `${row.rowKey}:${column.code}`;
      if (decision.editable) {
        readOnlyHinted.current = null;
        return;
      }

      if (readOnlyHinted.current === place) return;
      readOnlyHinted.current = place;
      showWarning(decision.hint);
    },
    [data, readOnly],
  );

  const onKeyDown = useCallback(
    (event: React.KeyboardEvent<HTMLDivElement>) => {
      const modifier = event.ctrlKey || event.metaKey;
      if (!modifier) {
        explainReadOnlyKey(event);
        return;
      }

      const shortcut = gridShortcut(event);

      if (shortcut === 'save') {
        event.preventDefault();
        void save([...pending.values()]);
        return;
      }

      // AN-28/L8-03: undo/redo у відкритому редакторі - над текстом поля, не над сіткою.
      // (Ctrl+S лишається: зберегти все.)
      if (isInCellEditor(event.target)) return;

      // ⛔ F6-04: перевірка ДО `history.current.undo()` — інакше крок знімався б
      // зі стека й губився, хоча нічого не застосовано.
      if (readOnly && (shortcut === 'undo' || shortcut === 'redo')) {
        event.preventDefault();
        return;
      }

      if (shortcut === 'undo') {
        event.preventDefault();
        applyHistory(history.current.undo());
        return;
      }

      if (shortcut === 'redo') {
        event.preventDefault();
        applyHistory(history.current.redo());
      }
    },
    // ⛔ `V-15`: `applyHistory` у залежностях ОБОВ'ЯЗКОВИЙ. Тут стояло лише
    // `[pending, save]`, і обробник тримав `applyHistory` того рендера, де його
    // створили, — зі старим `data`. Undo/redo зберігають повз сховище
    // (`pending` не змінюється), тож обробник не оновлювався: Ctrl+Y брав
    // крок зі стека, а зберігав зі старими версіями рядків або не зберігав
    // зовсім (`data === undefined` першого рендера) — кнопки ж працювали.
    [pending, save, applyHistory, readOnly, explainReadOnlyKey],
  );

  /**
   * Конфлікт, що ще стосується незбереженого (`B-09`).
   *
   * ⚠ Комірка, яку людина вже виправила іншим шляхом (нова правка, скасування
   * до збереженого), з панелі зникає: розв'язувати там більше нічого. Немає
   * жодної — немає й панелі.
   */
  const shownConflict = useMemo<OpenConflict | null>(() => {
    if (openConflict === null) return null;

    const open = openConflict.conflicts.filter(
      (conflict) =>
        conflict.columnCode === '*'
          ? [...pending.values()].some((edit) => edit.rowKey === conflict.rowKey)
          : pending.has(pendingCellKey(conflict)),
    );

    return open.length === 0 ? null : { conflicts: open, more: openConflict.more };
  }, [openConflict, pending]);

  /**
   * «Keep mine»: мої значення конфліктних рядків — ще раз, із ЧИННОЮ версією,
   * яку назвав сервер (`conflicts[].currentVersion`).
   *
   * ⚠ Після відповіді зріз перечитується: успіх підняв версію рядка, але
   * чужі значення інших комірок того самого рядка кеш так і не бачив — без
   * перечитування сітка показувала б їх старими.
   */
  const keepMine = useCallback(async () => {
    if (shownConflict === null) return;

    const versions = new Map(
      shownConflict.conflicts
        .filter(hasCurrentVersion)
        .map((conflict) => [conflict.rowKey, conflict.currentVersion] as const),
    );

    const edits = [...pending.values()].filter((edit) => versions.has(edit.rowKey));

    setOpenConflict(null);
    await save(edits, versions);
    void slice.refetch();
  }, [shownConflict, pending, save, slice]);

  /**
   * «Discard mine»: мої значення конфліктних комірок викидаються, сітка
   * показує чинні.
   *
   * ⚠ Лише КОНФЛІКТНІ комірки: інші незбережені правки того самого рядка —
   * не предмет цього рішення, і вони поїдуть звичайним шляхом уже з версією,
   * яку принесе перечитаний зріз.
   */
  const discardMine = useCallback(() => {
    if (shownConflict === null) return;

    for (const conflict of shownConflict.conflicts) {
      if (conflict.columnCode === '*') {
        for (const edit of pending.values()) {
          if (edit.rowKey === conflict.rowKey) discardPendingEdit(tableInstanceId, periodKey, edit);
        }
      } else {
        discardPendingEdit(tableInstanceId, periodKey, conflict);
      }
    }

    setOpenConflict(null);
    // ✎ AC-2 (doc-flow-ui-polish): відмова конфлікту поставила банер «не збережено»; правку відкинуто — банер більше ні до чого.
    setSaveError(null);
    setSaveErrorReasons([]);
    void slice.refetch();
  }, [shownConflict, pending, tableInstanceId, periodKey, slice]);

  // ⚠ Правило порожнечі — у чистому модулі `emptiness.ts`, а не тут: воно
  // різне для фіксованої і динамічної таблиці (`S-13`), і саме тому має бути
  // перевіреним окремо від сітки, яку в jsdom не рендерять.
  const sliceEmpty = useCallback(
    (loaded: TableSliceDto) => isSliceEmpty(loaded, allowsDynamicRows),
    [allowsDynamicRows],
  );

  /** Чи справа саме в колонках — від цього залежить, що написано в порожньому стані. */
  const noColumns = isMissingColumns(data);

  // ⛔ Q-30x (Critical): нормалізація Enter для клавіатур без сучасного
  // `KeyboardEvent.key` (`keyboardCompat.ts`) — сама причина Finding 1.
  // Слухач на КОНТЕЙНЕРІ з `capture: true` спрацьовує РАНІШЕ за bubble-
  // обробник RevoGrid на `<input>` редактора, тож дописує `key`, ще до
  // того, як бібліотека встигне його прочитати і мовчки нічого не зробити.
  //
  // ⚠ Callback-ref, а не `useRef` + `useEffect([])`: контейнер рендериться
  // лише в дочірній функції `AsyncBoundary`, ПІСЛЯ завантаження зрізу — ефект
  // із порожніми залежностями спрацював би раз, до монтування вузла, і ніколи
  // більше. Callback-ref натомість викликається рівно тоді, коли вузол
  // з'являється чи зникає, незалежно від умовного рендеру.
  //
  // ⛔ Аудит §10.1: тим самим callback-ref підписуємось і на події ВИДІЛЕННЯ
  // (`selection.ts`). Причина та сама, що вище: контейнер існує лише після
  // завантаження зрізу, тож ефект із порожніми залежностями його не побачив би
  // — а `focuscell`/`setrange` треба слухати на вузлі, до якого вони
  // піднімаються з тіньового дерева `revo-grid`.
  /**
   * Висота рядка сітки — `UI-03`.
   *
   * ⛔ Числом, а не CSS-ом, і це не вибір: RevoGrid віртуалізує подання —
   * рахує, скільки рядків помістилося і на скільки пікселів зсунути полотно.
   * Висота, задана стилем повз `rowSize`, посунула б намальоване відносно
   * того, що бібліотека вважає видимим: комірка під курсором виявилася б не
   * тією, у яку йде введення.
   *
   * ⚠ Значення — з тієї самої змінної `--ecr-row-height`, що її читають усі
   * таблиці (`tokens.css`), а не з окремого числа: інакше сітка документа
   * жила б у власній щільності, розходячись із рештою екрана на кожну зміну
   * макета.
   *
   * ⚠ `theme` лишається `compact` НЕЗАЛЕЖНО від щільності, і це свідомо.
   * «Тема» RevoGrid — це шкура (шрифт `Nunito`, шапка капслоком, зашиті
   * `#000`/`#f8f9fa` у `theme=default`), а не щільність; міняти її разом із
   * висотою рядка означало б міняти шрифт і кольори шапки — і вийти
   * з-під сторожа контрасту, зведеного саме для `[theme=compact]`
   * (`gridCellContrast.test.ts`).
   */
  const rowSize = useRowHeight();

  // T4-02: слухач `paste` на `document` живе в колбеку ref-а, що не
  // перестворюється на кожну правку, — тож бере актуальний `onPaste` з ref.
  const onPasteRef = useRef(onPaste);

  // ✎ integ-fx-grid-freshness AC-4: розмір сітки для Home/End/PageDown (слухач ставиться один раз — читає ref).
  const keyNavExtent = useRef((): GridExtent | null => null);
  keyNavExtent.current = () => {
    const node = gridContainer.current;
    return data === undefined || node === null
      ? null
      : { rows: data.rows.length, columns: columns.length, pageRows: pageRowsOf(node, rowSize) };
  };

  const gridListenersCleanup = useRef<(() => void)[]>([]);
  const gridContainer = useRef<HTMLDivElement | null>(null);

  // AN-39/L8-16: вставка за 70-250 мс після Enter (макрос, сканер) лягала в ПОПЕРЕДНЮ комірку -
  // фокус ще не перейшов. Тут її відкладено до кінця вікна коміту (`keyCommitGate`); текст
  // буфера читається синхронно (потім `clipboardData` уже недоступний).
  const onPasteGated = useCallback(
    (event: React.ClipboardEvent<HTMLDivElement>) => {
      const container = gridContainer.current;
      const text = event.clipboardData.getData('text/plain');

      if (container !== null && text.length > 0 && !isInCellEditor(event.target)) {
        const target = event.target;
        const deferred = deferWhileCommitting(container, () =>
          onPasteRef.current({
            target,
            clipboardData: { getData: () => text },
            preventDefault: () => undefined,
          } as unknown as React.ClipboardEvent<HTMLDivElement>),
        );

        if (deferred) {
          event.preventDefault();
          return;
        }
      }

      onPaste(event);
    },
    [onPaste],
  );
  onPasteRef.current = onPasteGated;

  // T4-08 (копія L8-16 для Ctrl+C): Ctrl+C одразу після Enter копіював ПОПЕРЕДНЄ виділення -
  // фокус і виділення ще не перейшли. У вікні коміту копіювання відкладається до його кінця
  // і пише текст НОВОГО виділення через `navigator.clipboard` (`clipboardData` події тоді
  // вже недоступний). ⚠ Без перевірки `isInCellEditor`: вікно коміту - це редактор, що
  // ЗАКРИВАЄТЬСЯ, і копіювати з нього нічого.
  const copyTextRef = useRef(copyText);
  copyTextRef.current = copyText;
  const writeDeferredCopyRef = useRef((): void => undefined);
  writeDeferredCopyRef.current = (): void => {
    const text = copyTextRef.current();
    if (text !== null) void navigator.clipboard?.writeText(text).catch(() => undefined);
  };
  const onCopyGated = useCallback(
    (event: React.ClipboardEvent<HTMLDivElement>) => {
      const container = gridContainer.current;
      const deferred =
        container !== null && deferWhileCommitting(container, () => writeDeferredCopyRef.current());

      if (deferred) {
        event.preventDefault();
        return;
      }

      onCopy(event);
    },
    [onCopy],
  );
  const gridContainerRef = useCallback(
    (node: HTMLDivElement | null) => {
      for (const cleanup of gridListenersCleanup.current) cleanup();
      gridListenersCleanup.current = [];
      gridContainer.current = node;

      if (node === null) return;

      gridListenersCleanup.current = [
        installEnterKeyCompat(node),
        // A2: F2 відкриває редактор поточної комірки тим самим шляхом, що й Enter.
        installF2Edit(node),
        // ⛔ T3-01: швидкий ввід (сканер, макрос) не мусить склеювати значення —
        // клавіші після Enter/Tab стають у чергу до кінця переходу фокуса.
        installKeyCommitGate(node),
        // ⛔ T5-02: Ctrl+C у вікні коміту, коли `copy` летить у `<body>`.
        installCopyDefer(node, () => writeDeferredCopyRef.current()),
        // Групові заголовки: мітка групи центрується над видимою частиною клітинки при прокрутці.
        attachStickyGroupLabels(node),
        // Повний текст обрізаного заголовка, групи чи комірки: делеговані слухачі на корені, одна підказка.
        // ✎ doc-header-1366-4 (бюджет PSS-20): підказка потрібна лише при наведенні - модуль вантажиться окремо одразу після монтування.
        (() => {
          let uninstall: (() => void) | undefined;
          let disposed = false;
          void import('./truncationTooltip').then((module) => {
            if (!disposed) uninstall = module.installTruncationTooltip(node);
          });

          return () => {
            disposed = true;
            uninstall?.();
          };
        })(),
        (() => {
          const tracker = trackEditorTouched(node);
          editorTouched.current = tracker;

          // ⛔ F6-02: набране, але не зафіксоване значення є лише в полі
          // відкритого редактора — у сховищі його немає, тож `registerUnloadFlush`
          // (дивиться на сховище) про нього не знає, а маячку нічого везти.
          // Закриття вкладки чи F5 губили його мовчки. Єдиний чесний захист —
          // рідне питання браузера, і лише коли людина справді щось увела
          // (`editorTouched`): відкритий без введення редактор не питає.
          // Сеанс закрито (вихід, зміна в іншій вкладці) — без питання, як і в
          // `useDocumentPending`: зберегти вже нема чим.
          const onUnload = (event: BeforeUnloadEvent): void => {
            if (isSessionClosed() || !tracker.isTouched() || node.querySelector('.edit-input-wrapper') === null) return;

            event.preventDefault();
            event.returnValue = '';
          };
          window.addEventListener('beforeunload', onUnload);

          return () => {
            window.removeEventListener('beforeunload', onUnload);
            tracker.dispose();
            if (editorTouched.current === tracker) editorTouched.current = null;
          };
        })(),
        blockNativePaste(node),
        // ⛔ T4-02: Ctrl+V після закриття редактора, коли фокус на `<body>`.
        // Лише озброєна сітка й лише з реальним виділенням (без кута (0,0)).
        installBodyPasteRedirect(
          node,
          (event) => onPasteRef.current(event as unknown as React.ClipboardEvent<HTMLDivElement>),
          () => selection.current !== null,
        ),
        trackSelection(node, (next) => {
          selection.current = next;
          // ✎ UI-23: рядок стану під сіткою читає виділення зі сховища.
          publishSelection(tableInstanceId, periodKey, next.range);
        }, () => pinnedStartRef.current),

        // ⛔ `UI-08`: фокус публікується у СХОВИЩЕ, а не в стан компонента.
        // Стан тут коштував би перебудови всього опису колонок (`gridColumns`,
        // до 60 замикань) на кожну стрілку клавіатури; сховище будить рівно
        // `GridFormulaBar` (`focusStore.ts`).
        trackFocusedCell(node, (cell) => {
          publishFocus(tableInstanceId, periodKey, cell);
        }, () => pinnedStartRef.current),
        // ✎ integ-fx-grid-freshness AC-4 (тестер A-15): Home/End/Ctrl+Home/Ctrl+End/PageUp/PageDown — у межах сітки.
        installGridKeyNav(node, {
          extent: () => keyNavExtent.current(),
          pinnedStart: () => pinnedStartRef.current,
          go: (cell) => {
            const range = { fromRow: cell.rowIndex, toRow: cell.rowIndex, fromColumn: cell.columnIndex, toColumn: cell.columnIndex };
            selection.current = { anchor: cell, range };
            publishSelection(tableInstanceId, periodKey, range);
            void revealGridCell(node, { x: cell.columnIndex, y: cell.rowIndex }, pinnedStartRef.current, false).then((revealed) => {
              if (revealed) publishFocus(tableInstanceId, periodKey, cell);
            });
          },
        }),
      ];
    },
    [tableInstanceId, periodKey],
  );

  // ⛔ integ-fx-grid-freshness AC-3 (тестер A-03: «100» збережено як «10»): нові рядки зрізу не доходять до RevoGrid посеред вводу.
  const gridContainerOf = useCallback(() => gridContainer.current, []);
  const sourceRows = useHeldWhileEditing(rows, gridContainerOf);

  /*
   * ⛔ `ФВ-5.6`: перехід від зауваження перевірки до комірки. Чекає ЗРІЗУ, а не
   * лише монтування: до його приходу немає ні рядків, щоб знайти `rowKey`, ні
   * самої `revo-grid` (вона рендериться всередині `AsyncBoundary`).
   *
   * ⚠ Рядка в зрізі немає (видалений динамічний рядок, зауваження старішої
   * перевірки) — перехід завершується тим, що вже зроблено: `SheetTables`
   * прокрутив до таблиці. Вигадувати «найближчий» рядок — гірше, ніж чесно
   * лишитися на таблиці.
   */
  useEffect(() => {
    if (navigateTo === null || navigateTo.rowKey === null || data === undefined) return;

    const node = gridContainer.current;
    if (node === null) return;

    const request = navigateTo;
    const labeled = hasRowLabels(data);
    const coordinate = cellCoordinateOf(data, labeled, navigateTo.rowKey, navigateTo.columnCode);

    if (coordinate === null) {
      completeCellNavigation(request.seq);
      return;
    }

    const column = data.columns[dataColumnIndexOf(coordinate.x, data)];
    // ✎ Огляд M4 (4): `FirstRowKey` — ключ підсвітки за справжнім рядком, на який перейшли.
    const rowKey = data.rows[coordinate.y]?.rowKey ?? navigateTo.rowKey;
    if (column !== undefined) {
      setNavigated({ key: cellKey(rowKey, column.code), seq: request.seq });
    }

    void revealGridCell(node, coordinate, pinnedStartRef.current, navigateTo.keepPage !== true, navigateTo.keepPage === true)
      .then((revealed) => {
        // ⛔ Програмний `setCellsFocus` НЕ шле DOM-подію `focuscell` (її шле лише курсор людини), тож без цього
        // рядок формули й інспектор (History «This cell», Info) не бачили б комірки, до якої перейшли від
        // зауваження чи з журналу аркуша, хоч підсвітка й фокус стоять на ній.
        if (revealed) publishFocus(tableInstanceId, periodKey, { rowIndex: coordinate.y, columnIndex: coordinate.x });
      })
      .finally(() => completeCellNavigation(request.seq));
  }, [navigateTo, data, tableInstanceId, periodKey]);

  // ⚠ Таймер окремо від переходу: запит завершується одразу після фокуса, і
  // прибирання ефекту переходу гасило б підсвітку ще до того, як її побачать.
  useEffect(() => {
    if (navigated === null) return;

    const timer = setTimeout(() => setNavigated(null), NavigationHighlightMs);

    return () => clearTimeout(timer);
  }, [navigated]);

  // ✎ D-461: перехід до попередньої/наступної ручної комірки (по колу, у порядку сітки) — тим самим шляхом, що й
  // перехід від зауваження: прокрутка, фокус, підсвітка.
  const manualCursor = useRef(-1);
  const goToManual = useCallback(
    (step: 1 | -1) => {
      const cells = manualIndex.cells;
      const node = gridContainer.current;
      if (cells.length === 0 || data === undefined || node === null) return;

      const from = manualCursor.current < 0 && step < 0 ? 0 : manualCursor.current;
      const next = (((from + step) % cells.length) + cells.length) % cells.length;
      const cell = cells[next];
      if (cell === undefined) return;

      const coordinate = cellCoordinateOf(data, hasRowLabels(data), cell.rowKey, cell.columnCode);
      if (coordinate === null) return;

      manualCursor.current = next;
      setNavigated({ key: cellKey(cell.rowKey, cell.columnCode), seq: -1 - next });
      void revealGridCell(node, coordinate, pinnedStartRef.current)
        .then((revealed) => {
          if (revealed) publishFocus(tableInstanceId, periodKey, { rowIndex: coordinate.y, columnIndex: coordinate.x });
        })
        .catch(() => undefined);
    },
    [manualIndex, data, tableInstanceId, periodKey],
  );

  // ⚠ `ФВ-14.26`: спінер на кнопці — лише після 100 мс дії, не з першого кадру.
  const saveLoading = usePendingLoading(isPending);
  const addRowLoading = usePendingLoading(addRow.isPending);
  // ✎ D9: грант не дозволяє правити жодну вхідну комірку — «Add row» вимкнена з причиною.
  // ✎ AC-5 п.4: вузьке вікно — рідкісні дії з рядками в «⋯» (порядок кнопок не змінюється).
  // ✎ fx-grid-toolbar-gap: з відкритим інспектором/Discussion (1181–1800 px) робоча область ~560 px — дії з рядками теж у «⋯»,
  // і панель лишається ОДНИМ рядком (раніше резервували висоту двох рядків: порожня смуга ~32 px над підказкою).
  const narrowMedia = useMediaQuery(NarrowToolbarQuery, false, { getInitialValueInEffect: false }) === true;
  const midWidth = useMediaQuery(PanelNarrowQuery, false, { getInitialValueInEffect: false }) === true;
  const sidePanelOpen = useSidePanelOpen();
  const narrowToolbar = narrowMedia || (midWidth && sidePanelOpen);
  const [moreOpened, setMoreOpened] = useState(false);
  const addRowDenial = useMemo(() => (data === undefined ? null : addRowDenialOf(data)), [data]);

  /*
   * ✎ DOCUX L7: повідомлення сітки — у рядку повідомлень сторінки (один рядок над сітками) і повністю — у вкладці Status
   * інспектора. Збій збереження й конфлікт зупиняють наступну дію — `blocking` (у рядку завжди видимі) + позначки комірок.
   * Без рядка (сітка поза сторінкою документа) — блоки на місці, як і раніше.
   */
  const openStatus = useOpenStatus();
  const tableKey = `${String(tableInstanceId)}:${String(periodKey)}`;
  const saveErrorBlock = saveErrorText !== null ? (
    <Suspense fallback={null}>
      <SaveErrorAlert
        text={saveErrorText}
        data={data}
        splitRefusal={saveError !== null ? splitRefusal : null}
        splitTarget={tableDefId === undefined ? null : { documentId, periodKey, tableInstanceId, tableDefId, sheetCopyId }}
        reasons={saveError !== null ? saveErrorReasons : NoReasons}
      />
    </Suspense>
  ) : null;
  const saveErrorHosted = useNoticeHost(
    `save-error:${tableKey}`,
    saveErrorBlock === null
      ? null
      : {
          priority: 2,
          blocking: true,
          render: () => (
            <NoticeRow
              tone="error"
              text={`${t('grid.saveError')}: ${saveErrorText ?? ''}`}
              testId="notice-save-error"
              actions={[
                ...(pending.size > 0 ? [{ label: t('grid.retrySave', { count: pending.size }), run: () => void save([...pending.values()]) }] : []),
                ...(pending.size > 0 ? [{ label: t('grid.discardUnsaved', { count: pending.size }), run: discardUnsaved }] : []),
                { label: t('document.notices.details'), run: openStatus },
              ]}
            />
          ),
          renderFull: () => saveErrorBlock,
        },
  );
  const roundedBlock = rounded.length > 0 && roundedNoticeOpen ? (
    <Suspense fallback={null}>
      <RoundedNotice count={rounded.length} onClose={() => setRoundedNoticeOpen(false)} onShow={() => setShowRounded(true)} />
    </Suspense>
  ) : null;
  const roundedHosted = useNoticeHost(
    `rounded:${tableKey}`,
    roundedBlock === null
      ? null
      : {
          priority: 8,
          render: () => (
            <NoticeRow
              tone="info"
              text={t('grid.roundedTitle', { count: rounded.length })}
              testId="notice-rounded"
              actions={[{ label: t('grid.roundedShow'), run: () => setShowRounded(true) }]}
              onDismiss={() => setRoundedNoticeOpen(false)}
            />
          ),
        },
  );
  const conflictBlock = shownConflict !== null && data !== undefined ? (
        // ⛔ «Перезаписати мовчки» не є опцією: людина бачить своє і чуже
        // значення поруч, чия правка і коли, — і вирішує сама (`B-09`).
        <Suspense fallback={null}>
        <ConflictPanel
          conflict={shownConflict}
          rowLabel={(rowKey) => {
            const row = data.rows.find((candidate) => candidate.rowKey === rowKey);

            return row === undefined ? rowKey : rowLabelOf(row);
          }}
          rowOrdinal={(rowKey) => {
            const index = data.rows.findIndex((candidate) => candidate.rowKey === rowKey);

            return index < 0 ? null : index + 1;
          }}
          columnHeader={(code) => data.columns.find((column) => column.code === code)?.header ?? code}
          busy={isPending}
          onKeepMine={() => void keepMine()}
          onDiscardMine={discardMine}
        />
        </Suspense>
  ) : null;
  const conflictHosted = useNoticeHost(
    `conflict:${tableKey}`,
    conflictBlock === null
      ? null
      : {
          priority: 3,
          blocking: true,
          render: () => (
            <NoticeRow
              tone="error"
              text={t('document.notices.conflict')}
              testId="notice-conflict"
              actions={[{ label: t('document.notices.review'), run: openStatus, testId: 'notice-conflict-review' }]}
            />
          ),
          renderFull: () => conflictBlock,
        },
  );
  const patchBlock = (
    <Suspense fallback={null}>
      {patchNotices.length > 0 && <PatchNoticesAlert notices={patchNotices} onDismiss={() => setPatchNotices([])} />}
    </Suspense>
  );
  const patchHosted = useNoticeHost(
    `patch-notices:${tableKey}`,
    patchNotices.length === 0
      ? null
      : {
          priority: 8,
          render: () => (
            <NoticeRow
              tone={patchNotices.some((notice) => notice.severity === 'Warning') ? 'warning' : 'info'}
              text={t('grid.patchNoticesTitle', { count: patchNotices.length })}
              testId="notice-patch"
              actions={[{ label: t('document.notices.details'), run: openStatus }]}
              onDismiss={() => setPatchNotices([])}
            />
          ),
          renderFull: () => patchBlock,
        },
  );

  // ✎ perf-doc93: зрізу ще немає, перший екран є і він — не вся таблиця: показ перших рядків (лише читання).
  if (data === undefined && slice.isPending && head.data !== undefined && head.data.totalRows > head.data.slice.rows.length) {
    return <SliceHeadPreview slice={head.data.slice} totalRows={head.data.totalRows} />;
  }

  return (
    /*
     * ⛔ Чотири стани і тут (`ФВ-14.21`). Раніше зріз мав два: «вантажиться» і
     * «не вдалося», а таблиця без жодного рядка малювалася як звичайна порожня
     * сітка — тобто «даних немає» замість «шаблон не має рядків для цього
     * періоду». Це найдорожчий екран системи, і саме на ньому різниця
     * коштує найбільше.
     */
    <AsyncBoundary<TableSliceDto>
      isPending={slice.isPending}
      // AN-39 / L8-11: збій ФОНОВОГО перезапиту зрізу (дані вже є) не підміняє сітку на
      // помилку - це розмонтувало б редактор, Undo і панель конфлікту; він іде банером.
      error={data === undefined ? slice.error : null}
      data={data}
      isEmpty={sliceEmpty}
      emptyTitle={noColumns ? t('grid.emptyTable') : t('grid.emptyFixedTable')}
      emptyHint={noColumns ? t('grid.emptyTableHint') : t('grid.emptyFixedTableHint')}
      skeleton="table"
      onRetry={() => void slice.refetch()}
    >
      {() => (
    <Stack gap="xs" onPaste={onPasteGated} onCopy={onCopyGated} onKeyDown={onKeyDown}>
      {/*
       * ⛔ Перше, що видно: довідник не завантажився. Раніше тут не було
       * НІЧОГО — випадний список у комірці просто ставав порожнім, і оператор
       * читав це як «довідник не наповнили».
       */}
      {lookupError !== null && <ErrorAlert error={lookupError} onRetry={refetchLookups} />}
      {slice.error !== null && <ErrorAlert error={slice.error} onRetry={() => void slice.refetch()} />}

      {/*
       * ✎ integ-ux-inspector-textsize-required AC-5 (людина 29.11, панель 9.07: «кнопки бігають по горизонталі то вліво, то
       * вправо»): статуси («Saved», «Recalculating…», «N required cells empty ‹ ›») стояли МІЖ кнопками, і зміна тексту
       * зсувала «Add row / Delete row / Lock rows». Тепер — дві зони з постійним порядком: ліворуч редагування (Undo, Redo,
       * колір, закріплення; умовні кнопки — у кінці зони), праворуч дії з рядками; статуси — окремим рядком стану під
       * панеллю (постійна висота: сітка теж не стрибає).
       */}
      <div className="ecr-grid-toolbar" data-grid-toolbar="" key={historyRevision}>
      <Group gap="xs" className="ecr-grid-toolbar-zone" data-grid-toolbar-zone="edit">
        {/* ✎ AC-5 (doc-flow-ui-polish): кнопка вимкнена — коротке пояснення чому (лист лише для читання / нема що скасовувати). */}
        <Button
          variant="default"
          disabled={readOnly || !history.current.canUndo}
          title={readOnly ? t('grid.undoRedo.readOnly') : history.current.canUndo ? undefined : t('grid.undo.empty')}
          onClick={() => applyHistory(history.current.undo())}
        >
          {t('grid.undo')}
        </Button>
        <Button
          variant="default"
          disabled={readOnly || !history.current.canRedo}
          title={readOnly ? t('grid.undoRedo.readOnly') : history.current.canRedo ? undefined : t('grid.redo.empty')}
          onClick={() => applyHistory(history.current.redo())}
        >
          {t('grid.redo')}
        </Button>
        <Suspense fallback={<CellColorMenuPlaceholder scope={styleScope} />}>
        <CellColorMenu
          onApply={applyColour}
          disabled={!canColour}
          disabledHint={styleDenied?.hint ?? t(readOnly ? 'grid.cellColor.readOnly' : 'grid.cellColor.noSelection')}
          disabledReason={styleDenied?.reason ?? (readOnly ? 'readOnly' : 'noSelection')}
          scope={styleScope}
          onScopeChange={setStyleScope}
          pending={cellStyles.isPending}
        />
        </Suspense>
        {/* ✎ AC-5 п.3: рідкісні дії й фільтри (закріплення колонок, «лише ручні значення», скинути ширини) — у меню
            «View ▾»: панель коротка, і їхня поява/зникнення не зсуває кнопок. */}
        <Popover position="bottom-start" shadow="md" withinPortal>
          <Popover.Target>
            <Button variant="default" rightSection={<span aria-hidden="true">▾</span>} data-grid-view-menu="">
              {t('grid.toolbar.view')}
            </Button>
          </Popover.Target>
          <Popover.Dropdown data-grid-view-dropdown="">
            <Suspense fallback={null}>
              <GridViewMenu
                columnNames={columns.map((column) => String(column.name ?? ''))}
                frozenOverride={frozenOverride}
                onFrozenChange={setFrozenOverride}
                manualFilter={fullSlice?.formulaOverride !== null && fullSlice?.formulaOverride !== undefined}
                filteringManual={filteringManual}
                manualOnly={manualOnly}
                manualCount={manualIndex.cells.length}
                onToggleManual={() => setManualOnly((on) => !on)}
                onStepManual={goToManual}
                canResetWidths={Object.keys(widths).length > 0}
                onResetWidths={resetColumnWidths}
              />
            </Suspense>
          </Popover.Dropdown>
        </Popover>
        {/* ✎ D-461: повернути формулу у виділених ручних комірках (те саме робить Delete).
            ✎ D-603: ручні замість PI — «Повернути значення з PI» (той самий PATCH `null`). */}
        {restorableCells.length > 0 && view !== undefined && (
          <Button variant="default" onClick={restoreFormula} data-restore-formula>
            {restoreLabelOf(overrideKindOf(view, restorableCells), restorableCells.length)}
          </Button>
        )}
        {piBindTarget !== null && (
          <Button
            variant="default"
            onClick={() => setPiBindRequest((previous) => ({ target: piBindTarget, seq: (previous?.seq ?? 0) + 1 }))}
            data-pi-bind-cell=""
          >
            {t('piBinding.bindRow')}
          </Button>
        )}
        {piBindRequest !== null && (
          <Suspense fallback={null}>
            <GridBindingHost request={piBindRequest} onSaved={() => void refetchSlice()} />
          </Suspense>
        )}
        {/*
         * ⛔ `U-16`. Тут стояла ГОЛОВНА кнопка панелі — «Save (N)», завжди
         * видима й майже завжди вимкнена, — і вона суперечила моделі
         * роботи. Модель — АВТОЗБЕРЕЖЕННЯ (`autosave.ts`, дебаунс на
         * документ): правильна правка після Enter доїжджає сама, `pending`
         * порожніє, і кнопка лишається «Save (0)» вимкненою. Лічильник у неї
         * з'являвся рівно тоді, коли сервер правку ВІДХИЛИВ, — тобто підпис
         * обіцяв «стільки змін чекає збереження», а показував «стільки змін
         * збереження не пройшли».
         *
         * ⛔ Обрана модель: автозбереження лишається ЄДИНИМ способом
         * зберегти, а кнопка перестає вдавати, що зберігає саме вона. Вона
         * з'являється ТІЛЬКИ тоді, коли є що робити руками — коли останнє
         * збереження відхилено, а правки досі не прийняті, — і називає те,
         * що справді робить: «Retry save (N)».
         *
         * ⚠ Саме `saveStatus === 'error'`, а не сам лише `pending.size > 0`:
         * між натисканням Enter і спрацюванням дебаунсу правки теж лежать у
         * `pending`, і кнопка «повторити» в те вікно означала б «повтори
         * те, чого ще не пробували». Про це вікно каже індикатор
         * «зберігається» поруч, а не кнопка.
         *
         * ⚠ Поведінка збереження НЕ змінена: автозбереження навмисне, і
         * жодного його виклику тут не прибрано — змінено лише підпис і
         * видимість кнопки.
         */}
        {/*
         * ⚠ `V-01`: і тоді, коли останній пакет пройшов, а відхилені комірки
         * лишились: автозбереження їх більше не везе, тож повтор — лише руками.
         */}
        {(((saveStatus === 'error' || failedSave) && !busyWaiting) || rejections.size > 0) && pending.size > 0 && (
          <Button
            loading={saveLoading}
            onClick={() => {
              if (isPending) return;
              void save([...pending.values()]);
            }}
            data-testid="grid-retry-save"
          >
            {t('grid.retrySave', { count: pending.size })}
          </Button>
        )}
        {/* ✎ fx-doc-workflow-ux AC-2 (A-07): відхилену правку не повторити — її можна лише повернути до збереженого. */}
        {(((saveStatus === 'error' || failedSave) && !busyWaiting) || rejections.size > 0) && pending.size > 0 && (
          <Button variant="default" onClick={discardUnsaved} data-testid="grid-discard-unsaved">
            {t('grid.discardUnsaved', { count: pending.size })}
          </Button>
        )}

      </Group>
      <Group gap="xs" className="ecr-grid-toolbar-zone ecr-grid-toolbar-zone--rows" data-grid-toolbar-zone="rows">
        {/* ⛔ Кнопка є лише там, де рядки додає користувач, і зникає при
            досягненні стелі. Показана в `Fixed` таблиці, вона обіцяла б те,
            що сервер відхилить: склад рядків там заданий шаблоном, і «зайвий»
            рядок зламав би і формули з діапазонами, і звірку з еталоном. */}
        {allowsDynamicRows && !rowsReadOnly && (
          <Button
            variant="default"
            loading={addRowLoading}
            disabled={
              addRowDenial !== null || (maxDynamicRows !== null && (data?.rows.length ?? 0) >= maxDynamicRows)
            }
            // ✎ D9: причина — підказкою кнопки (у вимкненої кнопки немає власного `title`-тексту).
            title={addRowDenial?.hint}
            aria-describedby={addRowDenial === null ? undefined : 'ecr-add-row-denial'}
            data-add-row-denied={addRowDenial?.reason}
            onClick={() => {
              if (addRow.isPending) return;
              addRow.mutate();
            }}
          >
            {t('grid.addRow')}
          </Button>
        )}

        {(() => {
          /* ✎ AC-5 п.4: вузьке вікно — «Delete row» і «Lock rows» ховаються в «⋯» (той самий порядок); компоненти лишаються
             змонтованими, поки меню відкрите (закривається лише кнопкою «⋯»): клік у діалозі підтвердження «Delete row» не має
             його закрити й розмонтувати разом із діалогом. Прихованих `role=dialog` у DOM немає (вставка Ctrl+V поза сіткою, Esc). */
          const rowActions = (
            <>
              {/* ✎ D3-A: видалення рядка, доданого користувачем (діє на рядок фокусної комірки); підтвердження в
                  самому компоненті. Той самий предикат видимості, що й «Додати рядок». */}
              {allowsDynamicRows && !rowsReadOnly && data !== undefined && (
                <DeleteRowControl
                  documentId={documentId}
                  tableInstanceId={tableInstanceId}
                  periodKey={periodKey}
                  slice={data}
                  onDeleted={() => void slice.refetch()}
                />
              )}

              {/* ✎ B139 (B75): «Заблокувати рядки…» (право `Document.RowLock`) і перелік блокувань таблиці. Не залежить
                  від стану аркуша: блокування — окремий від погодження механізм (шаблони «без подання»). */}
              {lockTable !== null && data !== undefined && (
                <RowLockControl
                  documentId={documentId}
                  periodKey={periodKey}
                  tableInstanceId={tableInstanceId}
                  table={lockTable}
                  slice={data}
                  locks={tableLocks}
                />
              )}
            </>
          );
          const hasRowActions = (allowsDynamicRows && !rowsReadOnly && data !== undefined) || (lockTable !== null && data !== undefined);
          if (!narrowToolbar || !hasRowActions) return rowActions;
          return (
            <Popover position="bottom-end" shadow="md" withinPortal opened={moreOpened} onChange={setMoreOpened} closeOnClickOutside={false}>
              <Popover.Target>
                <ActionIcon variant="default" aria-label={t('grid.toolbar.more')} title={t('grid.toolbar.more')} aria-expanded={moreOpened} onClick={() => setMoreOpened((value) => !value)} data-grid-more-menu="">
                  ⋯
                </ActionIcon>
              </Popover.Target>
              <Popover.Dropdown data-grid-more-dropdown="">
                <Stack gap="xs" align="flex-start">
                  {rowActions}
                </Stack>
              </Popover.Dropdown>
            </Popover>
          );
        })()}
        {addRowDenial !== null && (
          <span id="ecr-add-row-denial" hidden>
            {addRowDenial.hint}
          </span>
        )}
      </Group>
      </div>


      {!saveErrorHosted && saveErrorBlock}

      {!roundedHosted && roundedBlock}

      {!conflictHosted && conflictBlock}

      {/* ⛔ Директива «обов'язкові вхідні колонки методології»: Block — батч ВІДХИЛЕНО (ECR-CALC-0437),
          комірки лишаються dirty, перелік розгорнуто. Warn (запис ПРОЙШОВ) — кнопкою в рядку інструментів вище
          (`RequiredInputsSummary`, ✎ 25.11: не штовхає сітку під час введення). */}
      {/* ✎ DOCUX L7: Block (запис відхилено) — у рядку повідомлень над сіткою (`required-blocked`), комірки — з рамкою 2 px. */}
      {!blockedHosted && (
        <Suspense fallback={null}>
          <RequiredInputsBlockedAlert cells={requiredInputBlocked} columns={data?.columns ?? []} rows={data?.rows ?? []} />
        </Suspense>
      )}

      {!patchHosted && patchBlock}

      {/* ⛔ `UI-08`: рядок формули НАД сіткою — там, де він стоїть в Excel і
          де око шукає «що в комірці, на якій я стою». Під сіткою його
          закривав би закріплений рядок підсумків. */}
      {/* ✎ fx-live-b64-meds AC-3: підказка й рядок стану — в ОДНОМУ ряду (стан праворуч), без окремої смуги 28 px між підказкою й заголовками колонок. */}
      {baseView !== undefined && (
        <TableQueryBar
          slice={baseView}
          query={tableQuery}
          onChange={setTableQuery}
          shown={queryView.result?.matched ?? 0}
          total={queryView.result?.total ?? 0}
          staleCount={staleCount}
          onRefresh={queryView.refresh}
          onEscape={focusGrid}
          context={queryContextRef.current}
        />
      )}
      <div className="ecr-grid-hintrow">
      {data !== undefined && (
        <GridFormulaBar
          tableInstanceId={tableInstanceId}
          periodKey={periodKey}
          slice={data}
          columns={columns}
          rows={rows}
          labelProp={RowLabelProp}
          pending={pending}
          columnMonths={columnMonths}
          displayOf={displayOf}
        />
      )}

      {/* ✎ fx-grid-toolbar-gap: рядок стану — ПІД підказкою «Select a cell…» (постійна висота, кнопки й сітка не рухаються), а не між панеллю й підказкою: там він лишав порожню смугу ~60 px. */}
      <Group gap="xs" className="ecr-grid-statusline" data-grid-statusline="">
        {/*
         * ⚠ Видимий індикатор (`B-35`, `#38`): оператор має бачити, чи
         * дійшла правка до сервера, а не здогадуватися з мовчання. `idle` не
         * показується: порожнє місце в панелі інструментів не привертає
         * уваги там, де нічого не відбувається.
         *
         * ⛔ «Збережено» і «зберігається» — НЕЙТРАЛЬНИЙ текст, не новий
         * колірний токен: обидва статусні кольори теми (`statusError`,
         * `statusWarning`) пройшли перебір контрасту під `primaryShade`
         * цього застосунку (`theme.ts`), а невіряний третій колір саме тут
         * дав би контраст ~2.2–2.8:1 — те, що вже раз ламало а11y-гейт
         * (`W4.2`) для нечіпаних кольорів Mantine.
         */}
        {(saveStatus === 'saving' || saveStatus === 'saved') && !busyWaiting && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-save-status={saveStatus}>
            {t(saveStatus === 'saving' ? 'grid.saving' : 'grid.saved')}
          </Text>
        )}
        {/* ✎ 25.11: незаповнені обов'язкові колонки (Warn) — одна кнопка тут, перелік у спливаючому вікні. */}
        {/* ✎ DOCUX L2: «N required cells empty ‹ ›» — лічить комірки (шаблон, методології, проблеми розрахунку); F8 / Shift+F8. */}
        <NeedsInputCounter
          cells={needsCells}
          tableDefId={tableDefId}
          tableInstanceId={tableInstanceId}
          periodKey={periodKey}
          columnHeader={(code) => data?.columns.find((column) => column.code === code)?.header ?? code}
          rowLabel={(rowKey) => (data === undefined ? rowKey : rowDisplayName(data, rowKey))}
        />
        {/* ⚠ AN-123: нейтральний, як «зберігається», — не колір відмови. */}
        {busyWaiting && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-save-status="waiting">
            {t('grid.saveWaitingBusy')}
          </Text>
        )}
        {/*
         * ⛔ `U-17`. Тут стояв ключ `grid.saveError` — ТОЙ САМИЙ, що й у
         * заголовку банера нижче. На екрані це давало ту саму відмову
         * надрукованою двічі поруч: «NOT SAVED — SEE THE ERROR ABOVE»
         * великими червоними, а прямо ПІД цим написом — рамка «Not saved —
         * see the error above» і вже сама причина. Тобто перший напис
         * відсилав «вище» до того, що насправді нижче.
         *
         * ⚠ Позначка лишається — але як ПОЗНАЧКА, а не як друге
         * повідомлення: два слова, свій ключ, жодного «див. вище». Що саме
         * пішло не так, каже рівно одне місце — банер із текстом сервера.
         * Прибрати позначку зовсім було б гірше: у рядку кнопок зник би
         * єдиний постійний слід відмови (банер може бути прокручений), а з
         * ним і `role="alert"`, на якому стоїть `DocumentGrid.a11y-status`.
         */}
        {/* ✎ fx-discard-chip: чип — лише поки є незбережені комірки; після «Discard mine» `saveStatus` лишається `error`, а правок уже немає. */}
        {(((saveStatus === 'error' || failedSave) && !busyWaiting) || rejections.size > 0) && pending.size > 0 && (
          <Badge color="statusError" variant="light" role="alert" data-save-status="error">
            {t('grid.saveFailedMark')}
          </Badge>
        )}

        {/*
         * ⛔ `BE-05`: статус-рядок перерахунку. До ідентифікатора задачі у
         * відповіді на `PATCH` клієнт міг лише вгадувати таймером, коли
         * обчислені колонки оновляться, — тобто не показував нічого, і
         * оператор не знав, чи перерахунок іще йде, чи вже впав.
         *
         * ⚠ Окремий індикатор, а не розширення `saveStatus`: «збережено» і
         * «перераховано» — різні факти й різні моменти. Записано вже тоді,
         * коли перерахунок тільки поставлено в чергу; злити їх в один напис
         * означало б або зарано сказати «готово», або тримати «зберігається»
         * на правці, яка давно в базі.
         *
         * ⚠ `unknown` (стан прочитати не вдалося) навмисно мовчить — той
         * самий вибір, що в `ExportButton`: причина в праві на читання задачі,
         * а не в перерахунку, і показ помилки звинуватив би його в тому, чого
         * він не робив.
         */}
        {recalc.outcome === 'running' && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="running">
            {t('grid.recalculating')}
          </Text>
        )}
        {recalc.outcome === 'succeeded' && recalc.finishedAt !== null && (
          <Text size="xs" c="dimmed" role="status" aria-live="polite" data-recalc-status="succeeded">
            {t('grid.recalculated', { time: recalc.finishedAt })}
          </Text>
        )}
        {recalc.outcome === 'failed' && (
          <Badge color="statusWarning" variant="light" role="alert" data-recalc-status="failed">
            {t('grid.recalcFailed')}
          </Badge>
        )}

      </Group>
      </div>

      {/* ✎ integ-sheet-open-table AC-4: таблиця без жодного рядка каже це словами (а не порожнім полем) і дає «Add row». */}
      {allowsDynamicRows && data !== undefined && data.rows.length === 0 && (
        <Group gap="xs" className="ecr-grid-no-rows" data-grid-no-rows="">
          <Text size="sm" c="dimmed">
            {t('grid.noRowsYet')}
          </Text>
          {!rowsReadOnly && (
            <>
              <Text size="sm" c="dimmed" aria-hidden="true">
                ·
              </Text>
              <Button
                variant="subtle"
                size="xs"
                loading={addRowLoading}
                disabled={addRowDenial !== null || (maxDynamicRows !== null && maxDynamicRows <= 0)}
                title={addRowDenial?.hint}
                data-grid-no-rows-add=""
                onClick={() => {
                  if (addRow.isPending) return;
                  addRow.mutate();
                }}
              >
                {t('grid.addRow')}
              </Button>
            </>
          )}
        </Group>
      )}

      {/* ✎ DOCUX L2: слово «Required» у порожній обов'язковій комірці — мовою інтерфейсу, змінною CSS (`content: var(…)`). */}
      <div
        ref={gridContainerRef}
        className={sheetLockClass(sheetState)}
        onKeyDownCapture={(event) => {
          const target = event.target as HTMLElement;
          if (data === undefined || !hasRowLabels(data) || target.closest?.('[data-rowlabel-grip]') == null) return;
          const direction = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
          if (direction === 0) return;
          event.preventDefault();
          event.stopPropagation();
          const grid = event.currentTarget.querySelector('revo-grid');
          saveColumnWidths({ [RowLabelProp]: stepRowLabelWidth(widths[RowLabelProp] ?? RowLabelColumnWidth, direction, grid?.clientWidth ?? 0) });
        }}
        onDoubleClickCapture={(event) => {
          const target = event.target as HTMLElement;
          if (data === undefined || !hasRowLabels(data)) return;
          // Подвійний клік по межі першої колонки (власна межа RevoGrid або захоплювач) - під найдовшу назву.
          const onEdge = target.closest?.('[data-rowlabel-grip]') != null || (target.classList?.contains('resizable') && target.closest('.rgHeaderCell')?.getAttribute('aria-colindex') === '1');
          if (!onEdge) return;
          event.preventDefault();
          event.stopPropagation();
          const sample = event.currentTarget.querySelector('.ecr-row-label');
          const context = document.createElement('canvas').getContext('2d');
          if (context === null) return;
          context.font = sample === null ? '13px sans-serif' : getComputedStyle(sample).font;
          let longest = 0;
          for (const model of sourceRows) longest = Math.max(longest, context.measureText(String((model as Record<string, unknown>)[RowLabelProp] ?? '')).width);
          saveColumnWidths({ [RowLabelProp]: fitRowLabelWidth(longest, event.currentTarget.querySelector('revo-grid')?.clientWidth ?? 0) });
        }}
        // ✎ AC-A12b: RevoGrid гасить mousedown, тож фокус лишався на кнопці поза сіткою (лічильник «required cells» після
        // Escape), і Enter після кліку по комірці відкривав перелік замість редактора. Клік по сітці знімає фокус з елемента поза нею.
        onPointerDownCapture={(event) => {
          headerShift.current = event.shiftKey;
          const active = document.activeElement;
          if (active instanceof HTMLElement && active !== document.body && !event.currentTarget.contains(active)) {
            active.blur();
          }
          // Перелік лічильника (Mantine Popover) закривається за mousedown на document, який сітка не пропускає, а Escape
          // не завжди його закриває: клік по сітці закриває відкритий перелік тією ж кнопкою (aria-expanded), що й користувач.
          document.querySelector<HTMLElement>('[data-needs-input-count][aria-expanded="true"]')?.click();
        }}
        style={{ display: 'contents', ['--ecr-required-label' as string]: JSON.stringify(t('grid.needsInput.label')) }}
      >
        <RevoGrid
          {...RevoGridDefaults}
          theme="compact"
          rowSize={rowSize}
          range
          resize
          columns={gridColumnData}
          source={sourceRows}
          pinnedBottomSource={pinnedTotals}
          readonly={readOnly}
          // ⛔ T4-03: клік на іншу комірку/кнопку закриває редактор БЕЗ Enter -
          // без цього набране мовчки зникало. Esc, як і раніше, скасовує
          // (`cancelChanges`); Enter/Tab фіксують, як і досі.
          applyOnClose
          plugins={GridPlugins}
          onBeforeeditstart={onBeforeEditStart}
          onBeforeedit={onBeforeEdit}
          onBeforerangeedit={onBeforeRangeEdit}
          onAfteredit={onAfterEdit}
          onAftercolumnresize={onColumnResize}
          onHeaderclick={onHeaderSort}
          style={{ height: GridHeight }}
        />
      </div>

      {/* ✎ UI-23: рядок стану під сіткою — Count/Sum/Average виділення. */}
      {data !== undefined && (
        <GridStatusBar
          tableInstanceId={tableInstanceId}
          periodKey={periodKey}
          slice={data}
          columns={columns}
          rows={rows}
          pending={pending}
          shownSum={shownSum}
        />
      )}

      {/* Рідкісні діалоги сітки — лінивим модулем (`GridDialogs.tsx`): змонтовані з першого відкриття і далі. */}
      {dialogsMounted && (
        <Suspense fallback={null}>
          <GridDialogs
            data={data}
            rounded={rounded}
            showRounded={showRounded}
            onCloseRounded={() => setShowRounded(false)}
            rejected={rejected}
            onCloseRejected={() => setRejected([])}
            confirmHint={confirmRequest?.hint ?? null}
            onCancelConfirm={() => setConfirmRequest(null)}
            onConfirmEdit={onConfirmEdit}
            batchCount={batchConfirm?.count ?? null}
            onCancelBatch={() => setBatchConfirm(null)}
            onConfirmBatch={onConfirmBatch}
          />
        </Suspense>
      )}

      {/* ✎ D-461: причина ручного значення замість формули; закриття без «Зберегти» — значення не застосовано. */}
      {overrideRequest !== null && (
        <Suspense fallback={null}>
          <FormulaOverrideReasonDialog
            count={overrideRequest.count}
            initialReason={overrideRequest.initialReason}
            kind={overrideRequest.kind}
            onCancel={() => setOverrideRequest(null)}
            onSave={(reason) => {
              const request = overrideRequest;
              setOverrideRequest(null);
              request.apply(reason);
            }}
          />
        </Suspense>
      )}
    </Stack>
      )}
    </AsyncBoundary>
  );
}

/** ✎ D-6: ціль рішень над місяцем для заголовків місячних колонок (див. `workflow/decisionTarget.ts`). */
export interface MonthDecision {
  readonly view: DecisionView;
  /** Код колонки → місяць (період) колонки. */
  readonly periodOf: ReadonlyMap<string, { readonly periodKey: number }>;
  /** Позначка стану доступного місяця натиснута: зробити його ціллю рішення. */
  readonly choose: (periodKey: number, kind: 'Submitted' | 'Approved') => void;
}

/**
 * Колонки grid із опису зрізу.
 *
 * ⚠ Стан комірки рахує спільна функція `cellStateOf`, а не цей колбек: п'ять
 * станів, розкладені по місцю використання, розійшлися б на другому ж екрані,
 * а перевірити їх можна було б лише через DOM веб-компонента.
 */
export function gridColumns(
  slice: TableSliceDto,
  readOnly: boolean,
  flags: LocalCellFlags,
  widths: Record<string, number>,
  requiredInput: {
    blocked: ReadonlyMap<string, string>;
    warning: ReadonlyMap<string, string>;
    /** ✎ integ-missing-inputs-optional: нейтральна підказка «Required» (не вимога). */
    info?: ReadonlyMap<string, string>;
    /** ✎ DOCUX L9: підсилена рамка (спроба подати / відхилене збереження). */
    strong?: ReadonlySet<string>;
  },
  saveErrorByCell: ReadonlyMap<string, string> = new Map(),

  // ⛔ Директива registry-lookup, PR A4: перелік записів на РЕЄСТР
  // (`ColumnDto.lookupRegistryDefId`), не на колонку — кілька `Lookup`-колонок
  // однієї таблиці можуть посилатись на той самий довідник, і дублювати запит
  // означало б потрапити в ту саму пастку, яку вже виправив пакетний
  // `StatesBatchAsync` (`Q-325`, коментар вище) — по одному запиту на кожну
  // з них замість одного на довідник.
  lookupEntriesByRegistryId: ReadonlyMap<number, readonly RegistryEntryDto[]> = new Map(),

  // ⛔ `UI-08`: підсумки потрібні САМІЙ колонці, а не лише рядку моделі —
  // кількість заповнених комірок їде підказкою на клітинці підсумку. Сума без
  // «скільки значень її склало» читається як підсумок по ВСІХ рядках колонки,
  // хоч би скільки з них були порожні.
  totals: Pick<ReadonlyMap<string, ColumnTotal>, 'get'> = new Map(),

  // ⚠ `X-13`: довідники, що ще їдуть, — редактор показує «завантаження».
  lookupPending: ReadonlySet<number> = new Set(),

  // ⛔ `R-01`: перелік одиниць для колонок `Unit`; `null` — ще не приїхав.
  units: readonly UnitRef[] | null = null,

  // ⛔ `ФВ-5.6`: комірка, до якої щойно перейшли від зауваження перевірки
  // (`cellNavigation.ts`); `null` — підсвічувати нічого.
  navigatedCell: string | null = null,

  // ⛔ `ФВ-2.16`, `D-239`: комірки, записані за `Warn` поза вікном доступу.
  outOfWindow: ReadonlySet<string> = new Set(),

  // ✎ PS-P2: підписи закритих записів довідників (`registryId → id → підпис`);
  // лише для показу — у переліку вибору їх немає.
  unlistedLabelsByRegistryId: ReadonlyMap<number, ReadonlyMap<number, string>> = new Map(),

  // ✎ D-441: код місячної колонки → стан аркуша за її період (`Submitted`/`Approved`); решта без позначки.
  monthStatus: ReadonlyMap<string, MarkedMonthStatus> = new Map(),

  // ✎ UAT 08.11 (F13-p209 P2-2): рядок з утраченим посиланням → ЯКЕ значення недійсне і його чинність.
  rowLookupProblems: ReadonlyMap<string, RowLookupProblem> = new Map(),

  // ✎ F13-p210: рядок → попередження перевірки (текст сервера), і таблиця, до якої ведуть знахідки.
  rowWarnings: ReadonlyMap<string, string> = new Map(),
  tableDefId?: number,

  // ✎ D-6: ціль рішень над місяцем (колонка-ціль підсвічується, позначка стану доступного місяця — кнопка).
  monthDecision?: MonthDecision,

  // ✎ DOCUX L2: скільки порожніх обов'язкових комірок у колонці (лічильник поруч із зірочкою) і перехід до першої.
  needsHeader?: { readonly counts: ReadonlyMap<string, number>; readonly goTo: (columnCode: string) => void },

  // ✎ D-603: лінивий модуль текстів PI (`usePiText`); `null` — ще не завантажено (позначка є, підказка загальна).
  piText: PiText | null = loadedPiText(),

  // ✎ integ-table-filter-sort: колонка → напрям сортування погляду (`aria-sort` заголовка); решта колонок — без ознаки.
  sortDirs: ReadonlyMap<string, 'ascending' | 'descending'> = new Map(),

  // ✎ integ-table-filter-sort AC-1: рядок-група → «k з n» показаних рядків (лише при активному фільтрі).
  groupCounts: ReadonlyMap<string, { readonly shown: number; readonly total: number }> = new Map(),
): ColumnRegular[] {
  // ⚠ Тип оголошений ЯВНО, а не виведений із `map`. Без нього лямбди
  // всередині (`readonly`, `cellProperties`, `cellTemplate`) втрачають
  // контекстний тип, який доти давав їм сам тип повернення функції, — і
  // `model` стає `any`. Те саме значення, але мовчки без перевірок.
  const dataColumns: ColumnRegular[] = slice.columns.map((column) => {
    // ⛔ Обов'язковість — НА СІТЦІ, ДО спроби зберегти, а не лише в момент
    // відхиленого PATCH. Дві незалежні осі зливаються в один сигнал
    // (`ColumnDto.IsRequiredByMethodology` навмисно документує це як «інша
    // вісь, той самий екран» — `02-contracts.md`): звичайна структурна
    // обов'язковість (`IsRequired`) і обов'язковий вхід чинної методології
    // — оператору однаково байдуже ЗВІДКИ вимога, важливо лише «заповни це
    // до подання».
    const isRequired = column.isRequired || column.isRequiredByMethodology;
    // ✎ DOCUX L2 (BUG-13): «This column is required.» — лише колонці шаблону; обов'язкова для ЧАСТИНИ рядків (методологія)
    // каже саме це.
    const requiredHint = column.isRequired
      ? t('grid.columnRequiredHint')
      : column.isRequiredByMethodology
        ? t('grid.columnRequiredSomeRows')
        : null;
    const needsCount = needsHeader?.counts.get(column.code) ?? 0;
    const monthState = monthStatus.get(column.code) ?? null;
    // ✎ D-6: період колонки й чи вона — ціль рішення / чи її можна зробити ціллю.
    const monthPeriod = monthDecision?.periodOf.get(column.code)?.periodKey ?? null;
    // ✎ D-6 (п. 7): ціль «Approve/Reject» (поданий місяць) і ціль «Return for edits» (затверджений) — різні цілі зі своїм
    // виглядом; позначка натиснута (`aria-pressed`), коли її місяць — ціль ЇЇ виду.
    const targetKind: 'Submitted' | 'Approved' | null =
      monthPeriod === null || monthDecision === undefined
        ? null
        : monthPeriod === monthDecision.view.targets.Submitted
          ? 'Submitted'
          : monthPeriod === monthDecision.view.targets.Approved
            ? 'Approved'
            : null;
    const decisionTarget = targetKind !== null;
    const decisionKind = monthPeriod === null ? undefined : monthDecision?.view.eligible.get(monthPeriod);

    /*
     * ⛔ `U-05`: вирівнювання числа вирішує ТИП КОЛОНКИ з сервера
     * (`ColumnDto.dataType`), а не вигляд значення. Здогад за виглядом
     * («схоже на число — вирівняти праворуч») хитався б від рядка до рядка:
     * порожня комірка, `'н/д'`, яке `coerce` лишає текстом до відповіді
     * `ECR-CELL-0422`, і число в тій самій колонці поїхали б у різні боки.
     *
     * ⚠ Той самий предикат, що й для показу (`isNumericColumn`), а не другий
     * перелік типів поруч: колонка, яка МАЛЮЄТЬСЯ числом, і колонка, яка
     * вирівнюється як число, — це одна колонка, і розійтися вони не мають
     * права.
     */
    const isNumeric = isNumericColumn(column);
    // `P2`: формат значення — з пам'яттю на колонку (двічі на комірку + кожна прокрутка).
    const display = cellDisplayMemo(column);
    const numericClass = isNumeric ? 'ecr-cell-numeric' : null;

    const headerStyled = headerStyleProps(slice.headerStyle);
    const headerProperties =
      requiredHint === null && !isNumeric && headerStyled === null && !decisionTarget && !sortDirs.has(column.code)
        ? null
        : {
            // ✎ fx-issues-counters-1215: `aria-required` — лише колонці шаблону (вся колонка обов'язкова); колонка методології
            // каже «для частини рядків» підказкою, без ознаки «обов'язкова вся колонка» для читалки.
            ...(requiredHint === null ? {} : column.isRequired ? { title: requiredHint, 'aria-required': 'true' } : { title: requiredHint }),
            ...(isNumeric || headerStyled !== null || decisionTarget
              ? {
                  class: [
                    isNumeric ? 'ecr-header-numeric' : null,
                    headerStyled?.class ?? null,
                    targetKind === 'Submitted' ? 'ecr-header-decision-target' : null,
                    targetKind === 'Approved' ? 'ecr-header-return-target' : null,
                  ]
                    .filter((c) => c !== null)
                    .join(' '),
                }
              : {}),
            ...(sortDirs.has(column.code) ? { 'aria-sort': sortDirs.get(column.code) } : {}),
            ...(targetKind === null ? {} : { 'data-decision-target': targetKind === 'Submitted' ? 'decide' : 'return' }),
            ...(headerStyled === null ? {} : { style: headerStyled.style }),
          };

    // ⛔ Директива registry-lookup, PR A4: перелік — за `lookupRegistryDefId`
    // ЦІЄЇ колонки. `null`/відсутній у мапі (запит ще вантажиться, або
    // колонку налаштовано без довідника) — редактор і показ деградують до
    // порожнього переліку, а не падають: комірка лишається текстовим
    // інпутом на секунду вантаження, не помилкою на екрані.
    const lookupEntries =
      column.dataType === 'Lookup' && column.lookupRegistryDefId !== null
        ? entriesOfLevel(lookupEntriesByRegistryId.get(column.lookupRegistryDefId) ?? [], column.lookupFilter)
        : null;

    // ⚠ Для РЕДАКТОРА «ще їде» і «порожньо» — різні стани (`X-13`); для
    // показу обидва дають сирий ідентифікатор, тож там розрізняти нічого.
    const lookupEditorEntries =
      lookupEntries !== null &&
      column.lookupRegistryDefId !== null &&
      lookupPending.has(column.lookupRegistryDefId) &&
      !lookupEntriesByRegistryId.has(column.lookupRegistryDefId)
        ? null
        : lookupEntries;

    return {
      prop: column.code,

      // ⛔ Одиниця — В ЗАГОЛОВКУ, а не в підказці. Оператор дивиться на
      // числа, а не на підказки, і «12» без одиниці — це або 12 кілограмів,
      // або 12 тонн. Різниця в тисячу разів, і помічає її регулятор.
      //
      // ⚠ Поле приходило порожнім завжди: обидва обробники сервера віддавали
      // `UnitSymbol: null` (`A7-47`). Тепер воно розв'язується з довідника.
      //
      // ⚠ Зірочка ДОДАЄТЬСЯ до вже сформованого заголовка (з одиницею чи
      // без), а не замінює його: обидва сигнали мають лишатися видимими
      // одночасно.
      name:
        (column.unitSymbol === null ? column.header : `${column.header}, ${column.unitSymbol}`) +
        (isRequired ? ' *' : ''),

      // ✎ UI-24 (макет: «Fuel gas / 10³ m³»): одиниця — ДРУГИМ приглушеним
      // рядком під назвою, а не через кому. `name` лишається повним текстом
      // («Назва, одиниця *») — його читають сортування, підказки й тести;
      // шаблон лише розкладає ту саму розмітку на два рядки, а кома для
      // читалки лишається прихованою, тож озвучується «Назва, одиниця».
      // ✎ D-441: стан періоду місячної колонки («Подано»/«Затверджено») — у рядку назви, після неї; читалка
      // чує «Назва, Подано». Колонка без позначки і без одиниці лишається звичайним заголовком.
      // ✎ DOCUX L2 (§4.3): зірочка — окремий знак кольору «потрібне значення» (`aria-hidden`: вимогу читалці каже
      // `aria-required` заголовка і підказка), поруч — кількість порожніх обов'язкових комірок колонки (кнопка — до першої).
      ...(column.unitSymbol === null && monthState === null && !isRequired
        ? {}
        : {
            columnTemplate: (h) =>
              h('span', { class: 'ecr-header-two-line' }, [
                monthState === null
                  ? h('span', { class: 'ecr-header-name', title: column.header, 'data-truncation-clamp': '' }, requiredHeaderParts(h, column.header, isRequired, needsCount, column.code, needsHeader))
                  : h('span', { class: 'ecr-header-name' }, [
                      h('span', {}, requiredHeaderParts(h, column.header, isRequired, needsCount, column.code, needsHeader)),
                      h('span', { class: 'ecr-header-sr' }, ', '),
                      decisionKind === undefined || monthPeriod === null || monthDecision === undefined
                        ? h(
                            'span',
                            {
                              class: `ecr-header-month-status ecr-header-month-status--${monthState.toLowerCase()}`,
                              'data-month-status': monthState,
                            },
                            monthState === 'Approved' ? t('status.sheet.Approved') : t('status.sheet.Submitted'),
                          )
                        : // ✎ D-6: справжня кнопка — Enter/Space її спрацьовують; клік не доходить до заголовка сітки (сортування, фокус).
                          h(
                            'button',
                            {
                              type: 'button',
                              class: `ecr-header-month-status ecr-header-month-status--${monthState.toLowerCase()} ecr-header-month-status--action`,
                              'data-month-status': monthState,
                              // ⛔ WCAG 2.5.3: доступна назва починається з видимого тексту позначки («Submitted — …»).
                              'aria-label':
                                decisionKind === 'Approved'
                                  ? t('grid.monthMakeReturn', {
                                      status: t('status.sheet.Approved'),
                                      period: formatPeriodKey(monthPeriod) || String(monthPeriod),
                                    })
                                  : t('grid.monthMakeDecision', {
                                      status: t('status.sheet.Submitted'),
                                      period: formatPeriodKey(monthPeriod) || String(monthPeriod),
                                    }),
                              'aria-pressed': targetKind === decisionKind ? 'true' : 'false',
                              onClick: (event: Event) => {
                                event.stopPropagation();
                                monthDecision.choose(monthPeriod, decisionKind);
                              },
                              onKeyDown: (event: Event) => event.stopPropagation(),
                              onMouseDown: (event: Event) => event.stopPropagation(),
                            },
                            monthState === 'Approved' ? t('status.sheet.Approved') : t('status.sheet.Submitted'),
                          ),
                    ]),
                ...(column.unitSymbol === null
                  ? []
                  : [
                      h('span', { class: 'ecr-header-sr' }, ', '),
                      h('span', { class: 'ecr-header-unit' }, column.unitSymbol),
                    ]),
              ]),
          }),

      // Збережена ширина цієї колонки для цього користувача (ФВ-14.29, D-201).
      size: columnWidth(widths[column.code], column.widthPx, column.header),

      // ⚠ Зірочка в заголовку — це ЗНАК, а не пояснення: читалка екрана й
      // наведення миші мають почути/побачити ПОВНИЙ текст вимоги, а не лише
      // символ (той самий принцип, що й `hint` у `cellProperties` нижче).
      //
      // ⛔ `U-05`: заголовок числової колонки вирівнюється ПРАВОРУЧ разом із
      // її даними. Над лівою кромкою чисел заголовок читається як підпис
      // сусідньої колонки, і саме так виглядала кожна з 91 таблиці.
      ...(headerProperties === null ? {} : { columnProperties: () => headerProperties }),

      // ⛔ Директива registry-lookup, PR A4: `Lookup`-колонка редагується
      // dropdown-ом записів довідника (`LookupCellEditor.ts`), не звичайним
      // текстовим інпутом RevoGrid, і показує `entry.Display`, а не сирий
      // `ValueRegistryEntryId`, поки комірка НЕ редагується.
      ...(lookupEntries === null
        ? {}
        : {
            editor: createLookupCellEditor(lookupEditorEntries),
            cellTemplate: (_h, props: { value?: unknown }) =>
              lookupCellDisplay(
                props.value,
                lookupEntries,
                column.lookupRegistryDefId === null
                  ? undefined
                  : unlistedLabelsByRegistryId.get(column.lookupRegistryDefId),
              ),
          }),

      /*
       * ⛔ Показ десяткового (`e470777a`). Доти числова комірка малювалася
       * тим, що RevoGrid зробить із значення моделі сама, — і це працювало
       * рівно доти, доки `decimal` був JSON-числом: `JSON.parse` мовчки
       * прибирав хвостові нулі, тож `5.0000000000` доїжджало як `5`. Тепер
       * значення приходить РЯДКОМ і малюється як є: оператор бачить
       * `5.0000000000` у кожній комірці, де ввів `5`.
       *
       * ⚠ Формат — `shared/format` і жодного власного правила: `en` →
       * `1,234.5`, `ru`/`kk` → `1 234,5`. І жодного `Number(...)` на шляху:
       * шістнадцятий знак має дійти до екрана, а `double` його не тримає.
       *
       * ⚠ Лише ПОКАЗ. Редактор RevoGrid бере значення з моделі рядка, а не з
       * шаблону, тож у полі введення лишається сам запис — і Ctrl+C віддає
       * його ж (`cellText`, вище), бо групування розрядів Excel прочитав би
       * як текст.
       *
       * ⚠ Колонка `Lookup` сюди не потрапляє: її шаблон уже заданий вище, і
       * порядок полів це гарантує — `dataType` у них різний.
       */
      ...(lookupEntries !== null || !isNumericColumn(column)
        ? {}
        : {
            cellTemplate: (_h, props: { value?: unknown }) => display(props.value),
          }),

      // ⛔ `V-07`: логічна комірка — перелік «так / ні / порожньо», а не
      // текстове поле, у якому `maybe` мовчки ставав `false`.
      ...(column.dataType === 'Bool'
        ? {
            editor: createBoolCellEditor(),
            cellTemplate: (_h, props: { value?: unknown }) => boolCellDisplay(props.value),
          }
        : {}),

      // ⚠ Дата — форматом продукту, без години опівночі сховища (`cellDisplay`).
      // ⛔ `R-02`: і поле дати з календарем, а не текст у форматі сховища.
      ...(column.dataType === 'Date'
        ? {
            editor: createDateCellEditor(),
            cellTemplate: (_h, props: { value?: unknown }) => display(props.value),
          }
        : {}),

      // ⛔ `R-01`: одиниця — перелік одиниць із кодом, а не номер у текстовому
      // полі, і показ коду (`kg`), а не ідентифікатора.
      ...(column.dataType === 'Unit'
        ? {
            editor: createUnitCellEditor(units),
            cellTemplate: (_h, props: { value?: unknown }) => unitCellDisplay(props.value, units ?? []),
          }
        : {}),

      // ⚠ Право читається з рішення, а не з типу колонки: сіра комірка і
      // «сюди не вставиться» мають відповідати одним правилом.
      //
      // ⛔ `UI-08`: рядок підсумків — ЗАВЖДИ лише для читання, і перевіряється
      // він ПЕРШИМ. Це не «про всяк випадок»: його `__rowKey` у зрізі
      // відсутній, а `decide()` на невідомому рядку звичайної колонки чесно
      // віддає «можна» (запис у `cellPermissions` немає — отже дозвіл). Без
      // цієї перевірки RevoGrid відкрив би редактор на сумі, а `captureEdit`
      // мовчки викинув би введене — правка, яка виглядає зробленою і нікуди
      // не доїжджає.
      readonly: ({ model }) =>
        isTotalsRow(model) || readOnly || !decide(slice, rowKeyOf(model), column).editable,

      cellProperties: ({ model }) => {
        // ⛔ `UI-08`: підсумок — не комірка документа. Ні станів
        // (`cellStateOf` рахує їх для рядка, якого в зрізі немає), ні
        // маркерів помилок, ні підказок про права: усе це стосувалося б
        // рядка, якого користувач не вводив.
        if (isTotalsRow(model)) {
          const total = totals.get(column.code);
          // ✎ UAT-p3 №2: комірка підсумків — лише для читання ВИДИМО (замок, як інші; штриховки з UAT 08.11 немає), і з причиною
          // текстом: раніше без підсумку в колонці (порожня комірка поруч із «Total») не було ні знака, ні
          // підказки, а набір мовчки нічого не робив.
          const readOnlyHint = t('grid.totalsReadOnlyHint');

          // ⚠ `U-05`: підсумок вирівнюється тим самим правилом, що й
          // колонка. Сума під стовпцем, вирівняним інакше, ніж вона сама,
          // читається як чужий рядок.
          const totalsClass = numericClass === null ? cellStateClass('readOnly') : `${cellStateClass('readOnly')} ${numericClass}`;
          const totalsTitle =
            total === undefined ? readOnlyHint : `${t('grid.totalsCellHint', { count: total.count })} ${readOnlyHint}`;

          // ⚠ Умовні розгортання — та сама форма об'єкта, що й у гілці комірки нижче (інакше TS не зводить
          // об'єднання типів повернення до `CellProps` за `exactOptionalPropertyTypes`).
          return {
            'data-grid-totals': 'cell',
            ...(totalsClass === '' ? {} : { class: totalsClass, 'data-cell-state': 'readOnly' as const }),
            ...(totalsTitle === '' ? {} : { title: totalsTitle }),
          };
        }

        const rowKey = rowKeyOf(model);
        const state = cellStateOf(slice, rowKey, column, flags, readOnly);
        const key = cellKey(rowKey, column.code);

        // ⛔ Директива «обов'язкові вхідні колонки методології»: маркер
        // ДОДАЄТЬСЯ до класу стану, а не замінює його — Block і Warn не
        // беруть участі в пріоритеті `cellStateOf` (`ФВ-14.18` рахує лише
        // п'ять виміряних станів; переробляти ту палітру заради двох нових —
        // окрема задача, не ця).
        // ✎ DOCUX L2 (§4.2): слово «Required» у самій порожній комірці + внутрішня рамка кольору рівня (`cell-states.css`,
        // `ecr-cell-needs-input--block|--warn`); старий «!» 10 px прибрано. Модель уже лишила лише порожні редаговні комірки.
        const requiredInputMessage = requiredInput.blocked.get(key) ?? requiredInput.warning.get(key) ?? requiredInput.info?.get(key);
        const needsLevel = requiredInput.blocked.has(key)
          ? 'block'
          : requiredInput.warning.has(key)
            ? 'warn'
            : requiredInput.info?.has(key) === true
              ? 'info'
              : null;
        const requiredInputClass =
          needsLevel === null
            ? null
            : `ecr-cell-needs-input ecr-cell-needs-input--${needsLevel}${requiredInput.strong?.has(key) === true ? ' ecr-cell-needs-input--strong' : ''}`;

        // ⛔ Q-30x (High): той самий взірець маркера, що й обов'язкові вхідні
        // колонки вище — ДОДАЄТЬСЯ до класу стану, а не змагається з ним за
        // пріоритет `cellStateOf`. На відміну від Block/Warn, тут завжди
        // РІВНО одна причина на комірку (остання відповідь сервера), тому й
        // маркер один, без варіанту blocked/warning.
        const saveErrorMessage = saveErrorByCell.get(key) ?? null;
        const saveErrorClass = saveErrorMessage === null ? null : 'ecr-cell-save-error';

        // ⛔ `ФВ-5.6`: підсвітка цілі переходу — ще один маркер ПОВЕРХ стану,
        // не заміна: комірка з помилкою збереження лишається такою і після
        // переходу до неї.
        const navigationClass = navigatedCell === key ? 'ecr-cell-nav-target' : null;

        // ⛔ `ФВ-2.16`: значок «правка поза вікном» — теж маркер ПОВЕРХ стану.
        // Причина продубльована текстом у `title`, не лише знаком.
        const isOutOfWindow = outOfWindow.has(key);
        const outOfWindowClass = isOutOfWindow ? 'ecr-cell-out-of-window' : null;
        const outOfWindowHint = isOutOfWindow ? t('grid.outOfWindowHint') : null;

        // ✎ D-461: ручне значення замість формули — маркер ПОВЕРХ стану (знак `✎` і лінія згори, `cell-states.css`);
        // причина, автор і час — текстом у `title`, не лише формою.
        const manual = manualCellOf(slice, rowKey, column.code);
        const manualClass = manual === null ? null : 'ecr-cell-formula-manual';

        // ✎ D-603: комірка з PI — позначка «PI» поверх стану (`cell-states.css`, `ecr-cell-pi`); значення PI, згортка,
        // проміжок і час — текстом у `title`. Ручне значення замість PI — та сама позначка ручного, але словами «замість PI».
        // ⚡ O(1): словник зрізу за ключем; таблиця без прив'язок (`sourceCells = null`) — одне порівняння.
        const piSource = piSourceOf(slice, rowKey, column.code);
        const isPi = piSource !== null || isPiManual(manual);
        const piClass = isPi ? 'ecr-cell-pi' : null;
        const piHint = piSource === null || piText === null ? null : piText.piSourceHint(piSource);
        const manualHint =
          manual === null ? null : isPi && piText !== null ? piText.piManualHint(manual) : manualCellHint(manual);

        // ✎ C-1 (D-475): помилка формули / «не оновлено через помилку» — маркер ПОВЕРХ стану (ліва лінія,
        // `cell-states.css`); причина й час — текстом у `title`, не лише формою.
        const calcError = calcErrorOf(slice, rowKey, column.code);
        const calcErrorClass =
          calcError === null ? null : calcError.kind === 'Blocked' ? 'ecr-cell-calc-stale' : 'ecr-cell-calc-error';
        const calcErrorHintText = calcError === null ? null : calcErrorHint(calcError);

        // ⛔ Директива registry-lookup / cell-style, PR B2: оформлення
        // автора шаблону — ШАР ПІД будь-яким станом (`cellStateOf` вище),
        // не заміна: рахується ЗАВЖДИ, незалежно від того, чи спрацював
        // хоч один з інших маркерів, — інакше жирна колонка без стилю
        // фарбувалась би, лише щойно комірку зроблено `dirty`.
        //
        // ⛔ `ФВ-2.7`: результат правил умовного форматування (рахує сервер,
        // `slice.cellFormats`) — шар ПОВЕРХ стилю автора, тим самим шляхом
        // (`conditionalAppearance.ts`).
        const conditional = cellFormatOf(slice, key);

        // ⛔ L4: колір, який людина поставила сама (тулбар «Заливка» / «Колір
        // тексту»), — шар ПІД умовним форматуванням (рішення Аудиту 12.10, як
        // в Excel: правило перекриває ручну заливку). Порядок: колонка < рядок
        // < користувацький < умовний формат < стан.
        const userFormat = userStyleOf(slice, key);
        const baseStyle = withRowStyle(column.style, rowIndexOf(slice).get(rowKey)?.style);
        const afterUser = userFormat === null ? baseStyle : withUserStyle(baseStyle, userFormat);
        const style = conditional === null ? afterUser : withCellFormat(afterUser, conditional);
        // ⛔ P1 (Land): власний колір тексту людини — без перевірки контрасту (withExplicitTextColour).
        const appearance = withExplicitTextColour(cellAppearanceOf(style), userFormat?.foregroundHex, conditional?.foregroundHex);

        // ⛔ `X-10`: колір і заливка автора — змінними й класами, які читає
        // `cellEditors.css`, а не inline-кольором (коментар `cellAppearanceOf`).
        const appearanceClass = cellAppearanceClassOf(style);

        /*
         * ⛔ `U-05`: повне значення має бути ДОСТУПНЕ, навіть коли воно
         * ширше за комірку. Заміряно в браузері: `scrollWidth 176px` проти
         * `clientWidth 140px` — і RevoGrid ховає хвіст трьома крапками, тобто
         * оператор бачить не все число й ЗНАЄ про це лише з багатокрапки.
         * Ширину колонки це не лікує (число буває будь-якої довжини), тому
         * носіїв два: рядок формули над сіткою (`GridFormulaBar`, повне
         * канонічне значення для комірки під курсором) і підказка тут — для
         * того, хто просто веде мишею.
         *
         * ⛔ Підказка ОДНА на елемент, тож вона не змагається з причиною
         * заборони чи з помилкою збереження: ті самі `title`, і два тексти на
         * одному `title` означали б, що видно лише один із них. Тому значення
         * йде в підказку РІВНО тоді, коли сказати більше нічого (гілка
         * нижче рахує `hint` і перекриває цю підказку, якщо він непорожній).
         */
        const fullValueHint =
          numericClass === null ? null : display((model as GridRow)[column.code]);

        if (
          state === null &&
          requiredInputClass === null &&
          saveErrorClass === null &&
          navigationClass === null &&
          outOfWindowClass === null &&
          manualClass === null &&
          piClass === null &&
          calcErrorClass === null &&
          appearance === undefined
        ) {
          return numericClass === null
            ? {}
            : {
                class: numericClass,
                ...(fullValueHint === null || fullValueHint.length === 0
                  ? {}
                  : { title: fullValueHint }),
              };
        }

        const decision = decide(slice, rowKey, column);

        // ⛔ Аудит Етапу 3, лана "Documents core": `decision.hint` порожній
        // САМЕ тоді, коли причина — не бізнес-правило комірки, а стан
        // ПОДАННЯ (`readOnly` пропу, вище) — сервер вважає комірку
        // дозволеною, це грід ЦІЛКОМ замкнено ззовні. Без цього фолбеку
        // заштрихована комірка мала б `cursor: not-allowed`, але жодного
        // ТЕКСТУ — той самий дефект, half-fixed.
        const submittedHint = readOnly && decision.editable ? t('grid.submittedReadOnlyHint') : null;

        // ✎ D-461: комірку рахує формула, але її можна замінити ручним значенням — сказати про це словами.
        const overridableHint =
          state === 'calculated' && decision.editable && !readOnly
            ? isPi
              ? t('grid.pi.overridableHint')
              : t('grid.formulaOverride.overridableHint')
            : null;

        // Стан доступний і ТЕКСТОМ, не лише кольором/формою: причина заборони
        // чи незаповненого входу вже є на сервері — читалка має її почути.
        // ✎ UAT 08.11: червоний стан рядка — і текстом у комірці, не лише кольором і «!».
        const orphanedHint = state === 'orphaned' ? t('grid.rowAttention.orphaned') : null;

        const hint = [
          calcErrorHintText,
          orphanedHint,
          manualHint,
          piHint,
          decision.hint,
          overridableHint,
          submittedHint,
          requiredInputMessage,
          saveErrorMessage,
          outOfWindowHint,
        ]
          .filter((part) => !!part)
          .join(' ');

        return {
          // ⚠ Базовий `ecr-cell` завжди присутній, навіть коли `state === null`:
          // від нього залежить `position: relative` і резерв місця під маркер
          // (`cell-states.css`), а маркер обов'язкового входу — свій маркер.
          class: [
            state === null ? 'ecr-cell' : cellStateClass(state),
            requiredInputClass,
            saveErrorClass,
            navigationClass,
            outOfWindowClass,
            manualClass,
            piClass,
            calcErrorClass,
            numericClass,
            appearanceClass,
          ]
            .filter((part): part is string => part !== null)
            .join(' '),

          // ⚠ Атрибут окремо від класу: тест читає саме його і тому доводить
          // розрізнення станів, не залежачи від жодного кольору (`ФВ-14.18`).
          ...(state === null ? {} : { 'data-cell-state': state }),
          // ✎ DOCUX L2: вимога — і для читалки (`aria-required`/`aria-invalid`), не лише кольором і словом.
          ...(needsLevel === null ? {} : needsLevel === 'info' ? { 'data-needs-input': 'info' } : { 'data-needs-input': needsLevel, 'aria-required': 'true', 'aria-invalid': 'true' }),
          ...(isOutOfWindow ? { 'data-out-of-window': 'true' } : {}),
          ...(manual === null ? {} : { 'data-formula-manual': 'true' }),
          ...(calcError === null ? {} : { 'data-calc-error': calcError.kind }),

          // ⚠ Що комірку пофарбувало правило — атрибутом, не лише кольором: тест
          // і людина з інструментами розробника бачать причину підсвітки.
          ...(conditional === null ? {} : { 'data-conditional-format': 'true' }),
          ...(userFormat === null ? {} : { 'data-user-style': 'true' }),
          ...(userFormat?.backgroundHex == null ? {} : { 'data-user-fill': 'true' }),
          ...(userFormat?.foregroundHex == null ? {} : { 'data-user-text': 'true' }),

          // ⚠ Підказка СТАНУ має першість над підказкою ЗНАЧЕННЯ, і це
          // вибір, а не випадок: `title` на елементі один, а «сервер
          // відхилив цю правку» важливіше за повтор видимого числа.
          // Повне значення такої комірки лишається доступним у рядку формули.
          // CL-24 (B-10): стан НЕ витісняє значення — обидва в одному `title` (стан першим). Раніше число,
          // обрізане «…», у комірці зі станом/підказкою лишалось без підказки взагалі.
          ...(hint.length === 0
            ? fullValueHint === null || fullValueHint.length === 0
              ? {}
              : { title: fullValueHint }
            : { title: fullValueHint === null || fullValueHint.length === 0 ? hint : `${hint} (${fullValueHint})` }),

          // ⚠ Колір і заливка тут — ЗМІННІ (`--ecr-cell-*`), не inline `color`/
          // `backgroundColor`: заливку застосовує лише комірка без стану, а
          // колір — під поточну тему (`cellEditors.css`, `X-10`).
          ...(appearance === undefined ? {} : { style: appearance }),
        };
      },
    };
  });

  // ⛔ Дефект, який це закриває: підпис рядка сервер РАХУЄ Й ЛОКАЛІЗУЄ
  // (`GetTableSliceHandler`: `Label: r.Def?.LabelL10n.Get(language)`), кладе в
  // контракт (`TableSliceDto.Label`) — а сітка документа не читала його
  // ЖОДНОГО РАЗУ. Для форми з фіксованими рядками це означає таблицю, у якій
  // рядки нічим не відрізняються: оператор бачить стовпчик чисел і не знає,
  // котре з них викиди, а котре — витрата палива. Показував підпис лише
  // адміністративний екран версії шаблону, тобто той, куди оператор не
  // заходить.
  //
  // ⚠ Колонка ПЕРША і тільки для читання. Перша — бо підпис ідентифікує
  // рядок, і місце ідентифікатора там, де око починає читати; тільки для
  // читання — бо це не дані документа, а опис структури: правити його можна
  // рівно там, де він заведений, у версії шаблону.
  return hasRowLabels(slice)
    ? [
        {
          prop: RowLabelProp,
          name: t('grid.rowLabelHeader'),
          readonly: true,
          size: widths[RowLabelProp] ?? RowLabelColumnWidth,
          // ✎ doc-header-1366-4 (AC-4): фокусований «захоплювач» межі колонки: ←/→ ±16 px, подвійний клік - під найдовшу назву
          // (обробники - на контейнері сітки, `rowLabelResizeHandlers`); миша - власна межа RevoGrid праворуч.
          columnTemplate: (createElement) =>
            createElement('span', { class: 'ecr-rowlabel-head' }, [
              createElement('span', {}, t('grid.rowLabelHeader')),
              createElement('span', {
                class: 'ecr-rowlabel-grip',
                role: 'separator',
                tabindex: '0',
                'aria-orientation': 'vertical',
                'aria-label': t('grid.rowLabelHeader'),
                'aria-valuenow': String(widths[RowLabelProp] ?? RowLabelColumnWidth),
                'aria-valuemin': '30',
                'data-rowlabel-grip': '',
              }),
            ]),

          // ⚠ Порожньої клітинки тут не буває: `rowLabelOf` завжди дає або
          // підпис, або технічний ключ. `title` — щоб довгий підпис можна було
          // прочитати цілком, не розтягуючи колонку.
          cellTemplate: (createElement, cell) => {
            const groupCount = groupCounts.get(rowKeyOf(cell.model));
            const label =
              String(cell.model[RowLabelProp] ?? '') +
              (groupCount === undefined ? '' : ` (${t('grid.query.groupCount', { shown: groupCount.shown, total: groupCount.total })})`);

            // ✎ UAT 08.11 (Water Report, «Sea Water Intake»): червоний рядок зі знаком «!» мав причину лише
            // кольором. Тепер — словами поруч із підписом, і «!» — кнопка, що відкриває Issues на цьому пункті.
            const rowKey = isTotalsRow(cell.model) ? null : rowKeyOf(cell.model);
            // ⚠ Спершу дешева перевірка мапою рядків (`CL-03`): шаблон кличуть на кожен видимий рядок.
            const orphanedReason =
              rowKey === null || rowIndexOf(slice).get(rowKey)?.isOrphaned !== true ? null : rowAttentionReason(slice, rowKey, rowLookupProblems.get(rowKey));
            const warning = rowKey === null ? undefined : rowWarnings.get(rowKey);
            if (rowKey === null || (orphanedReason === null && warning === undefined)) {
              return createElement('span', { class: 'ecr-row-label', title: label }, label);
            }

            // ✎ F13-p210: лише попередження (не помилка) — жовтий стан і знак «⚠» (форма, не лише колір); «⚠» веде на
            // пункт перевірки в Issues. Нічого не блокує.
            if (orphanedReason === null && warning !== undefined) {
              const focusKey =
                tableDefId === undefined ? `${String(slice.tableInstanceId)}:${rowKey}` : rowWarningFocusKey(tableDefId, rowKey);

              return createElement(
                'span',
                {
                  class: 'ecr-row-label ecr-row-label--attention ecr-row-label--warning',
                  title: `${label} — ${warning}`,
                  'data-row-warning': rowKey,
                },
                [
                  createElement(
                    'button',
                    {
                      type: 'button',
                      class: 'ecr-row-attention-btn ecr-row-attention-btn--warning',
                      'aria-label': t('grid.rowAttention.open', { row: label }),
                      title: t('grid.rowAttention.open', { row: label }),
                      'data-row-attention-open': focusKey,
                      onClick: (event: Event) => {
                        event.stopPropagation();
                        requestAttentionFocus(focusKey);
                      },
                    },
                    '⚠',
                  ),
                  createElement('span', { class: 'ecr-row-label-text' }, label),
                  createElement('span', { class: 'ecr-row-attention-reason' }, warning),
                ],
              );
            }

            const reason = warning === undefined ? (orphanedReason ?? '') : `${orphanedReason ?? ''} ${warning}`;
            const itemKey = `${String(slice.tableInstanceId)}:${rowKey}`;

            return createElement(
              'span',
              { class: 'ecr-row-label ecr-row-label--attention', title: `${label} — ${reason}`, 'data-row-attention': rowKey },
              [
              createElement(
                'button',
                {
                  type: 'button',
                  class: 'ecr-row-attention-btn',
                  'aria-label': t('grid.rowAttention.open', { row: label }),
                  title: t('grid.rowAttention.open', { row: label }),
                  'data-row-attention-open': itemKey,
                  onClick: (event: Event) => {
                    event.stopPropagation();
                    requestAttentionFocus(itemKey);
                  },
                },
                '!',
              ),
              createElement('span', { class: 'ecr-row-label-text' }, label),
              createElement('span', { class: 'ecr-row-attention-reason' }, reason),
              ],
            );
          },
        },
        ...dataColumns,
      ]
    : dataColumns;
}

/**
 * Знімає з мапи записи названих рядків — і лише їх (аудит §10.2).
 *
 * ⛔ Не `new Map()`. Успіх ОДНОГО патчу нічого не каже про правки, яких він не
 * стосувався: вони або ще в дорозі іншим запитом, або ще не надіслані взагалі.
 * Викинути їх означає втратити введене оператором без сліду — і саме це тут і
 * відбувалося.
 *
 * ⚠ Нова мапа повертається лише якщо щось справді змінилося: інакше кожен
 * успішний патч віддавав би React новий об'єкт, а з ним — новий `flags` і
 * перерахунок усіх колонок сітки на 500×60 комірок.
 *
 * @param rowOf Як дістати рядок із запису мапи: `overrides` тримає його в
 * ключі (`cellKey`).
 *
 * ⚠ Лишилося рівно одне застосування — `overrides`. Те саме правило для
 * незбережених правок тепер живе в сховищі документа
 * (`pendingStore.discardPendingRows`), і воно там СУВОРІШЕ: звіряє ще й
 * знімок надісланого, тобто не чіпає правку, зроблену вже після patch.
 */
function discardRows<V>(
  current: Map<string, V>,
  rowKeys: ReadonlySet<string>,
  rowOf: (key: string, value: V) => string,
): Map<string, V> {
  const next = new Map<string, V>();

  for (const [key, value] of current) {
    if (!rowKeys.has(rowOf(key, value))) next.set(key, value);
  }

  return next.size === current.size ? current : next;
}

/**
 * ✎ DOCUX L2: назва колонки в заголовку — з окремою зірочкою (`ecr-header-required`, колір «потрібне значення») і, коли
 * в колонці є порожні обов'язкові комірки, їхньою кількістю — кнопкою, що веде до першої (клік не доходить до сортування).
 */
function requiredHeaderParts(
  h: Parameters<NonNullable<ColumnRegular['columnTemplate']>>[0],
  header: string,
  isRequired: boolean,
  count: number,
  columnCode: string,
  needsHeader: { readonly goTo: (columnCode: string) => void } | undefined,
): ReturnType<Parameters<NonNullable<ColumnRegular['columnTemplate']>>[0]>[] {
  if (!isRequired) return [h('span', {}, header)];

  return [
    h('span', {}, header),
    h('span', { class: 'ecr-header-required', 'aria-hidden': 'true' }, ' *'),
    ...(count === 0 || needsHeader === undefined
      ? []
      : [
          h(
            'button',
            {
              type: 'button',
              class: 'ecr-header-required-count',
              'aria-label': t('grid.needsInput.columnCount', { count }),
              title: t('grid.needsInput.columnCount', { count }),
              'data-needs-input-column': columnCode,
              onClick: (event: Event) => {
                event.stopPropagation();
                needsHeader.goTo(columnCode);
              },
              onKeyDown: (event: Event) => event.stopPropagation(),
              onMouseDown: (event: Event) => event.stopPropagation(),
            },
            String(count),
          ),
        ]),
  ];
}

/**
 * Ключ рядка з моделі, яку віддає grid.
 *
 * ⚠ RevoGrid типізує рядок як довільний словник: він не знає нашого
 * службового поля. Приведення локалізоване в одному місці — інакше `as` жив
 * би в кожному колбеку колонки й перестав би читатися як межа типів.
 */
function rowKeyOf(model: unknown): string {
  return (model as GridRow | undefined)?.__rowKey ?? '';
}

/** Колонки для решти екранів; експортується заради повторного використання. */
export type { ColumnDto };


/**
 * Гасить НАТИВНУ вставку RevoGrid (`beforepasteapply` скасовується).
 *
 * ⛔ Вставка йшла двома шляхами одразу: наш `onPaste` (відхиляє батч цілком,
 * якщо є read-only комірки) і нативна вставка бібліотеки — слухач `paste` на
 * `document`, `defaultPrevented` він не перевіряє, — яка через `afteredit` →
 * `applyRangeEdit` зберігала записувані комірки. Оператор бачив «Nothing from
 * this paste was saved», а сусідню комірку було збережено (P2, 2026-10-01).
 * `onPaste` — єдиний шлях вставки.
 *
 * ⚠ Слухач на контейнері, а не проп `onBeforepaste*`: обгортка react-datagrid
 * не підписується на подію, чия назва збігається з DOM-подією (`onbeforepaste`,
 * `isCoveredByReact`), а `onBeforepasteapply` у типах `<RevoGrid>` немає.
 * Подія `bubbles` + `composed`, тож контейнер її бачить.
 */
function blockNativePaste(node: HTMLElement): () => void {
  const block = (event: Event): void => event.preventDefault();
  node.addEventListener('beforepasteapply', block);

  return () => node.removeEventListener('beforepasteapply', block);
}

/**
 * `memo`: `SheetTables` перемальовується на кожну зміну стану аркуша (вибір таблиці, монтування сусідніх), а
 * змонтованих сіток на аркуші — десятки, і кожна без `memo` перебудовувала б свої колонки. Пропси — примітиви
 * і `navigateTo` зі стану, тож поверхневе порівняння тут достатнє; власні підписки сітки працюють як і раніше.
 * `DocumentGridView` експортовано для тестів, яким потрібен саме повний повторний рендер сітки.
 */
export const DocumentGrid = memo(DocumentGridView);
