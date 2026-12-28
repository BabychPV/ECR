import { Suspense, useEffect, useState, type JSX } from 'react';
import { useMediaQuery } from '@mantine/hooks';
import {
  Alert,
  Button,
  Divider,
  Group,
  Skeleton,
  Stack,
  Text,
  TextInput,
} from '@mantine/core';
import type { DialogFooterProps, FormModalProps } from '@/shared/ui/FormModal';
import type { ResizableModalProps } from '@/shared/ui/ResizableModal';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type {
  CloneVersionRequest,
  DiagnosticInfo,
  RoleView,
  DeprecateVersionRequest,
  PublishVersionRequest,
  TemplateColumnDto,
  TemplateConnectionsDto,
  TemplateStructureDto,
  VersionIdResponse,
} from '@/api/types';
import { AccessMatrix } from '@/features/templates/AccessMatrix';
import {
  createPeriodAccessRule,
  deletePeriodAccessRule,
  savePeriodAccessRule,
} from '@/features/templates/periodAccessRuleApi';
import {
  emptyPeriodAccessRuleDraft,
  updatePeriodAccessRuleDraftOf,
  type CreatePeriodAccessRuleDraft,
  type UpdatePeriodAccessRuleDraft,
} from '@/features/templates/periodAccessRule';
import { deleteSheet, saveSheet } from '@/features/templates/sheetApi';
import { draftOf, emptyDraft, type SheetDraft } from '@/features/templates/sheet';
import { deleteTable, saveTable } from '@/features/templates/tableApi';
import {
  draftOf as tableDraftOf,
  emptyDraft as emptyTableDraft,
  type TableDraft,
} from '@/features/templates/table';
import { deleteColumn, saveColumn } from '@/features/templates/columnApi';
import { emptyColumnDraft, type ColumnDraft } from '@/features/templates/column';
import { ExistingColumn } from '@/features/templates/ExistingColumn';
import { reorderColumns, reorderRows } from '@/features/templates/reorderApi';
import { getHeaderFields, saveHeaderField } from '@/features/templates/headerFieldApi';
import {
  emptyHeaderFieldDraft,
  headerFieldDraftOf,
  type HeaderFieldDraft,
} from '@/features/templates/headerField';
import { deleteRow, saveRow } from '@/features/templates/rowApi';
import { emptyRowDraft, rowDraftOf, type RowDefDto, type RowDraft } from '@/features/templates/row';
import { saveFormula } from '@/features/templates/formulaApi';
import type { FormulaDraft } from '@/features/templates/formula';
import {
  deleteValidationRule,
  saveValidationRule,
  validationRulesKey,
} from '@/features/templates/validationRuleApi';
import { emptyValidationRuleDraft, type ValidationRuleDraft } from '@/features/templates/validationRule';
import { LocalDraft } from '@/features/templates/LocalDraft';
import { publishProblemsOf } from '@/features/templates/publishProblemsOf';
import { VersionDiffButton } from '@/features/templates/VersionDiffButton';
import { localized } from '@/shared/i18n/localized';
import { can, useSession } from '@/shared/session/useSession';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { PageHeader } from '@/shared/ui/PageHeader';
import { showApiError, showDone } from '@/shared/ui/notify';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { t } from '@/shared/i18n';
import { usePendingLoading } from '@/features/common/usePendingLoading';
import { ColumnsTable } from '@/features/templates/ctor/ColumnsTable';
import { RowsTable } from '@/features/templates/ctor/RowsTable';
import { HeaderFieldsSection } from '@/features/templates/ctor/HeaderFieldsSection';
import {
  columnFormulaDraft,
  locateTable,
  nodeParam,
  parseNode,
  parseTab,
  rowFormulaDraft,
  sortedSheets,
  type CtorNode,
  type CtorTab,
  type TemplateTable,
} from '@/features/templates/ctor/ctorModel';
import { CtorTree } from '@/features/templates/ctor/CtorTree';
import { SheetOverview, VersionOverview } from '@/features/templates/ctor/StructureOverviews';
import { VersionStateLine } from '@/features/templates/ctor/VersionStateLine';
import { VersionMoreMenu } from '@/features/templates/ctor/VersionMoreMenu';
import { CtorIcon as Icon } from '@/features/templates/ctor/CtorIcon';
import { lazyPart } from '@/shared/ui/lazyPart';
import { claimPartFailure } from '@/shared/ui/partFailures';

/**
 * Editors that open ONLY by an action — behind `import()`.
 *
 * ⛔ The reason is not that #388 added a kilogram of shared code. The route had
 * **zero headroom**: 249.8 KB of the 250 ceiling (`D-132`). Any growth of
 * shared code — `AsyncBoundary`, `notify`, `PageHeader`, no matter whose —
 * broke it the next time the same way. Raising the limit would mean removing
 * the thermometer instead of the cause.
 *
 * ⚠ What exactly was moved out and why this is honest: each of these editors is mounted
 * only inside a `<Modal>`, and each modal already sits behind state
 * (`sheetDraft !== null`, `periodRulesOpen`, etc.). That is, BEFORE their code
 * was loaded by everyone who opened the page, but shown to the few who
 * pressed the button. `import()` changes neither the moment of mounting nor behavior —
 * only the moment the bytes are loaded.
 *
 * ⚠ `fallback={null}` — deliberate. The dialog frame with a title is drawn by
 * `Modal`, i.e. the user's action already has visible feedback; the chunk arrives from
 * the same origin within tens of milliseconds. A copy of the content in the placeholder would have been
 * worse than emptiness: swapping the placeholder for the real form remounts the
 * subtree and discards what was just typed.
 *
 * ⛔ One boundary — ONE component, and the boundary exists only while the dialog is open. This is
 * the same shape that already works in `ColumnEditor.tsx` (lazy `StyleEditor`),
 * and deliberately NOT the one that caused the livelock in #295: there a single boundary wrapped 91
 * lazy grids (`SheetTables.tsx`).
 */
const ColumnEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/ColumnEditor')).ColumnEditor,
}));

/**
 * Editor of the document header field (whole-document level, not a table) — the same
 * lazy pattern as `ColumnEditor` above, and for the same reason
 * (`D-132`, comment above `ColumnEditor`): it is mounted only inside its own
 * `<Modal>`, the chunk loads when the form is actually opened.
 */
const HeaderFieldEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/HeaderFieldEditor')).HeaderFieldEditor,
}));

const SheetEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/SheetEditor')).SheetEditor,
}));

const TableEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/TableEditor')).TableEditor,
}));

const RowEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/RowEditor')).RowEditor,
}));

const FormulaEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/FormulaEditor')).FormulaEditor,
}));

const ValidationRuleEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/ValidationRuleEditor')).ValidationRuleEditor,
}));

// ⚠ Two exports of one module — two `lazy`, but ONE chunk: both `import()`
// point to the same path, and Rollup merges them into one file, and the
// runtime into one load.
const PeriodAccessRuleEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/PeriodAccessRuleEditor')).PeriodAccessRuleEditor,
}));

const PeriodAccessRuleManager = lazyPart(async () => ({
  default: (await import('@/features/templates/PeriodAccessRuleEditor')).PeriodAccessRuleManager,
}));

/**
 * Conditional formatting (`FR-2.7`) — a lazy chunk, like the rest of the editors
 * above. Rules are read and stored on the server (`If-Match`,
 * `conditionalFormatApi.ts`).
 */
const ConditionalFormatPanel = lazyPart(async () => ({
  default: (await import('@/features/templates/ConditionalFormatPanel')).ConditionalFormatPanel,
}));

const TemplateColumnUsage = lazyPart(async () => ({
  default: (await import('@/features/templates/ColumnUsage')).TemplateColumnUsage,
}));

/**
 * ⛔ `PresentationEditor` — the only one of these editors that is NOT behind
 * `{condition && …}`: it carries `<Modal opened={column !== null}>` inside itself.
 * So the gate here is separate — and it is ONE-WAY (`presentationUsed`), not
 * `editing !== null`. The difference is not cosmetic: an `editing !== null` gate would remove the
 * component from the tree the moment the dialog starts closing, i.e. it
 * would kill the closing animation and make `lazy` a visible behavior change.
 * A one-way flag gives exactly what there was before: until opened — nothing in the tree
 * (a closed `Modal` renders not even a frame anyway), once opened — from then on
 * as before.
 */
/**
 * UI-36: the table workspace (tabs Columns / Rows / Formulas / Rules / Preview) —
 * a lazy chunk. The route is already near the `D-132` ceiling (250 KB), and `Tabs` and
 * tabs are needed only after the structure has arrived.
 */
const TableWorkspace = lazyPart(async () => ({
  default: (await import('@/features/templates/ctor/TableWorkspace')).TableWorkspace,
}));

const ColumnGroupsDialog = lazyPart(async () => ({
  default: (await import('@/features/templates/ColumnGroupsDialog')).ColumnGroupsDialog,
}));

const PresentationEditor = lazyPart(async () => ({
  default: (await import('@/features/templates/PresentationEditor')).PresentationEditor,
}));

/**
 * ✎ D-474: the version "Layout" — a lazy chunk, like the rest of the editors above: `Select` pulls in `Combobox`/`Popover`, and the route
 * is near the `D-132` ceiling. Shown only when the structure has already arrived, so the placeholder is `null`.
 */
const TemplateLayoutControl = lazyPart(async () => ({
  default: (await import('@/features/templates/TemplateLayoutControl')).TemplateLayoutControl,
}));

/**
 * Reason dialogs (publish, withdraw from use), delete confirmation and the "version is not
 * published" block — also behind `import()` (`D-132`: route 244.9 KB, they pulled in `Textarea` with autosize, `List`,
 * `useRestoreFocus`). Each opens only by an action or a server refusal.
 *
 * ⚠ The same rules as for `PresentationEditor` above: these components carry `<Modal opened>` themselves, so
 * the gate is ONE-WAY (`useEverOpened`): until opened, nothing in the tree (a closed `Modal` renders
 * nothing anyway); once opened — the component stays, and closing animates as before. Focus after
 * closing is returned by `useRestoreFocus` inside both modals — it is built for dialogs that are
 * mounted already open; for "Withdraw from use" (a menu item) — also the page hook, see `deprecating`.
 *
 * ⛔ The access matrix intentionally stays static: it relies on Mantine's own `returnFocus`,
 * which remembers the element only on an `opened` false → true change — a dialog mounted already open
 * would leave focus on `BODY` after closing.
 *
 * ⚠ Chunks are preloaded as soon as the structure has arrived (`preloadDialogs`): the publish and
 * delete buttons are the main actions of the designer, and the first click must not wait for the network.
 */
/*
 * ✎ G1 (card integ-fx-ui-dialogs-fields): designer dialogs — in the `FormModal` shell (Enter, "Discard?", sticky
 * footer, fixed height). ⚠ As a lazy chunk, like `ReasonModal`/`ConfirmModal` below: the route is at the D-132 budget limit
 * (250 KB gzip), and a closed modal renders nothing — the chunk arrives while the person looks at the page.
 */
const loadFormModal = () => import('@/shared/ui/FormModal');
const LazyFormModal = lazyPart(async () => ({ default: (await loadFormModal()).FormModal }));
const LazyDialogFooter = lazyPart(async () => ({ default: (await loadFormModal()).DialogFooter }));

function FormModal(props: FormModalProps): JSX.Element {
  return (
    <Suspense fallback={null}>
      <LazyFormModal {...props} />
    </Suspense>
  );
}

// Formula windows — via the same lazy shell chunk (ResizableModal takes Enter/"Discard?" from FormModal).
const LazyResizableModal = lazyPart(async () => ({ default: (await import('@/shared/ui/ResizableModal')).ResizableModal }));

function ResizableModal(props: ResizableModalProps): JSX.Element {
  return (
    <Suspense fallback={null}>
      <LazyResizableModal {...props} />
    </Suspense>
  );
}

function DialogFooter(props: DialogFooterProps): JSX.Element {
  return (
    <Suspense fallback={null}>
      <LazyDialogFooter {...props} />
    </Suspense>
  );
}
const loadReasonModal = () => import('@/shared/ui/ReasonModal');
const loadConfirmModal = () => import('@/shared/ui/ConfirmModal');

const ReasonModal = lazyPart(async () => ({ default: (await loadReasonModal()).ReasonModal }));

const ConfirmModal = lazyPart(async () => ({ default: (await loadConfirmModal()).ConfirmModal }));

const TemplateVersionImpactNote = lazyPart(async () => ({
  default: (await import('@/features/reportDatasets/TemplateVersionImpactNote')).TemplateVersionImpactNote,
}));
const TemplateConnectionsNote = lazyPart(async () => ({
  default: (await import('@/features/templates/TemplateConnections')).TemplateConnectionsNote,
}));
const TemplateConnectionsAnswer = lazyPart(async () => ({
  default: (await import('@/features/templates/TemplateConnections')).TemplateConnectionsAnswer,
}));
const PublishProblemsAlert = lazyPart(async () => ({
  default: (await import('@/features/templates/PublishProblems')).PublishProblemsAlert,
}));

/**
 * ✎ R3 F2: "Rows excluded when" — a lazy chunk (`D-132`: `MultiSelect` pushed the route over the ceiling, 257.4 KB). Visible immediately in
 * the columns tab, so the chunk is preloaded together with the dialogs, and the placeholder holds the panel height (no jump).
 */
const loadRowExclusionEditor = () => import('@/features/templates/ctor/RowExclusionEditor');

const RowExclusionEditor = lazyPart(async () => ({ default: (await loadRowExclusionEditor()).RowExclusionEditor }));

/** Preloading dialog chunks; a failure is silent — `lazy` will try itself on open. */
function preloadDialogs(): void {
  void loadReasonModal().catch(claimPartFailure);
  void loadConfirmModal().catch(claimPartFailure);
  void loadRowExclusionEditor().catch(claimPartFailure);
}

/**
 * "This dialog has been opened before": `true` from the first opening and forever (the one-way gate of a lazy
 * dialog — see the comment above `ReasonModal`). The same technique as `everOpened` in
 * `BusinessKeyChangeAction.tsx`.
 */
function useEverOpened(opened: boolean): boolean {
  const [ever, setEver] = useState(false);
  if (opened && !ever) setEver(true);

  return opened || ever;
}

/** State of the "edit access rule by id" form. */

/**
 * What exactly awaits delete confirmation (R-06/X-01, fourth UX round).
 *
 * ⛔ Until now a sheet, table, column, row and validation rule were deleted with ONE
 * click, with no question at all — and the "Remove" button sits next to
 * "Edit", a pixel away from a normal action. One confirmation per page, not
 * one per row: only one can be open at a time.
 */
type DeleteTarget =
  | { readonly kind: 'sheet'; readonly code: string; readonly name: string }
  | { readonly kind: 'table'; readonly sheetCode: string; readonly code: string; readonly name: string }
  | { readonly kind: 'column'; readonly tableId: number; readonly code: string; readonly name: string }
  | { readonly kind: 'row'; readonly tableId: number; readonly rowKey: string; readonly name: string }
  | { readonly kind: 'rule'; readonly tableId: number; readonly code: string };

interface ManageSeed {
  readonly ruleId: number | null;
  readonly draft: UpdatePeriodAccessRuleDraft;
}

function emptyManageSeed(templateVersionId: number): ManageSeed {
  return {
    ruleId: null,
    draft: updatePeriodAccessRuleDraftOf({
      id: 0,
      templateVersionId,
      ruleKind: 'AlwaysReadOnly',
      sheetDefId: null,
      tableDefId: null,
      roleId: null,
      rowKind: null,
      fromSequence: null,
      toSequence: null,
      sourceColumnDefId: null,
      relativeOffset: null,
      conditionExpr: null,
      onOutOfWindow: 'ReadOnly',
    }),
  };
}

/**
 * Version structure editor.
 *
 * ⛔ Dialog drafts are NOT state of this page (`LocalDraft`): here only
 * "what is open and what to start from". Otherwise every keystroke in a dialog
 * would re-render the whole structure tree — on a version with 91 tables that is
 * seconds per character (measured 2026-09-23).
 *
 * ⛔ A published version is structurally immutable — this is held by a trigger in the database, not
 * just the interface. The publish button is hidden not "to avoid confusion" but because
 * the server would reject it anyway: a shown but non-working button is worse than
 * an absent one.
 *
 * ⛔ The header (`PageHeader`) is rendered ALWAYS, including for a version with no
 * sheets: before that it sat inside `AsyncBoundary`, and an empty version
 * was left with no buttons at all — a dead end (`S-03`). `AsyncBoundary`
 * now covers only the list of sheets and tables below.
 */
export function TemplateVersionPage(): JSX.Element {
  const { versionId } = useParams();

  // ⚠ `key={versionId}`: navigating to another version (clone, link, "Back") is a DIFFERENT page, not the same one with a new
  // `id`. Without the key, local state (publish problems `publishProblems`, open dialogs, drafts,
  // `manageSeed`) survived the navigation and showed the refusal of the PREVIOUS version over the next one.
  return <TemplateVersionEditor key={versionId} />;
}

function TemplateVersionEditor(): JSX.Element {
  const { id: templateId, versionId } = useParams();
  const id = Number(versionId);
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const session = useSession();

  /*
   * UI-36: the selected tree node and tab — in the address (`?node=`, `?tab=`), as in the mockup.
   * ⚠ `replace`: switching nodes does not clutter history so that "Back" walks through
   * every opened table — but a link to a table opens on it.
   */
  const [search, setSearch] = useSearchParams();
  const selectNode = (next: CtorNode): void =>
    setSearch(
      (prev) => {
        const params = new URLSearchParams(prev);
        params.set('node', nodeParam(next));
        if (next.kind !== 'table') params.delete('tab');

        return params;
      },
      { replace: true },
    );
  const selectTab = (next: CtorTab): void =>
    setSearch(
      (prev) => {
        const params = new URLSearchParams(prev);
        if (next === 'columns') params.delete('tab');
        else params.set('tab', next);

        return params;
      },
      { replace: true },
    );
  const tab = parseTab(search.get('tab'));

  // ⚠ At ≤ 900 px the tree is a layer over the workspace (KIT §4), closed by default.
  const narrow = useMediaQuery('(max-width: 900px)') ?? false;
  const [treeOpenWide, setTreeOpenWide] = useState(true);
  const [treeOpenNarrow, setTreeOpenNarrow] = useState(false);
  const treeOpen = narrow ? treeOpenNarrow : treeOpenWide;
  const setTreeOpen = narrow ? setTreeOpenNarrow : setTreeOpenWide;
  const treeId = `ctor-tree-${String(id)}`;
  const treeToggle = (
    <button
      type="button"
      className="ecr-icon-btn"
      aria-controls={treeId}
      aria-expanded={treeOpen}
      aria-label={t('ctor.toggleTree')}
      title={t('ctor.toggleTree')}
      onClick={() => setTreeOpen(!treeOpen)}
    >
      <Icon path="M4 5h16v14H4zM9 5v14" />
    </button>
  );

  // "Saved HH:MM" (`VersionStateLine`): time of the last successful write in this session.
  const [savedAt, setSavedAt] = useState<Date | null>(null);
  const saved = (text: string): void => {
    setSavedAt(new Date());
    showDone(text);
  };

  /*
   * ⛔ L9-23: the version list lives under TWO keys — `versionsOf(id)` (this page, card,
   * `ExpressionsPage`…) and the batch `versionsBatch(ids)` of the `/admin/templates` list
   * (`queryKeys.ts`: deliberately not a prefix of one another). Publish, clone and withdrawal from use
   * change both; without the batch one, returning to the list within `staleTime` (30 s) showed
   * the old status, and "New version" cloned from the old "latest" version.
   */
  const invalidateVersionLists = (): Promise<unknown> =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsOf() }),
      queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsBatch() }),
    ]);

  const [cloning, setCloning] = useState(false);
  const [publishing, setPublishing] = useState(false);
  const [publishProblems, setPublishProblems] = useState<DiagnosticInfo[]>([]);
  // What the publication connected by its own answer: the version may have changed since the dialog asked.
  const [connections, setConnections] = useState<TemplateConnectionsDto | null>(null);
  const [deprecating, setDeprecating] = useState(false);
  const [discarding, setDiscarding] = useState(false);
  const [editing, setEditing] = useState<TemplateColumnDto | null>(null);

  // ⚠ "The presentation editor has been opened before". It does not return to `false`
  // intentionally — see the comment near `PresentationEditor` above.
  const [presentationUsed, setPresentationUsed] = useState(false);
  const [sheetDraft, setSheetDraft] = useState<SheetDraft | null>(null);
  const [formulaDraft, setFormulaDraft] = useState<FormulaDraft | null>(null);

  // ⚠ A table draft carries the sheet code separately from `TableDraft` itself
  // (W5.1): a table is addressed by TWO codes (`sheets/{sheetCode}/tables/{code}`),
  // and the form controls only the second — the sheet code sets the context in which it was
  // opened, and is not edited itself.
  const [tableDraft, setTableDraft] = useState<{ sheetCode: string; draft: TableDraft } | null>(
    null,
  );

  // ⚠ Column and row drafts carry `tableId`: unlike a sheet, they are
  // addressed not only by code but also by the owner table (`W5.2`).
  // ⛔ X-02: editing an EXISTING column carries only the address (`draft: null`) — the form
  // waits for the full `GET …/columns/{code}` response (`ExistingColumn`), rather than
  // starting from the poor structure description, as before.
  const [columnEdit, setColumnEdit] = useState<
    { tableId: number; code: string; draft: ColumnDraft | null } | null
  >(null);
  const [pendingDelete, setPendingDelete] = useState<DeleteTarget | null>(null);
  const [rowEdit, setRowEdit] = useState<{ tableId: number; draft: RowDraft } | null>(null);

  // ⚠ The document header field (whole-document level, not a table) is not
  // addressed by `tableId` — unlike the column and row drafts above.
  const [headerFieldEdit, setHeaderFieldEdit] = useState<HeaderFieldDraft | null>(null);

  // FR-8.14: id of the column for which "where used" is currently open.
  // ⛔ The button is shown for EVERY column always, regardless of whether it has
  // any usages (`total: 0` is also valid, not a reason to hide the affordance).
  const [columnUsageFor, setColumnUsageFor] = useState<number | null>(null);

  // ⛔ Cache of full responses of THIS session, key — `tableId:code`. The version
  // structure (`GET …/structure`) returns a row poorer than `PUT` accepts and
  // returns (`Q-012`, details in `row.ts`): without this cache, reopening
  // the edit form would lose the translations of the row label. A column no longer needs such
  // a cache — its form reads `GET …/columns/{code}` (X-02).
  const [savedRows, setSavedRows] = useState<Record<string, RowDefDto>>({});

  // ⚠ A validation rule (W5.4) is addressed BY TABLE: the draft is kept
  // together with the table for which the form was opened — the same tableId goes in both
  // PUT and DELETE.
  const [validationRuleTable, setValidationRuleTable] = useState<number | null>(null);

  // FR-2.7: the table for which conditional formatting is open.
  const [conditionalFormatTable, setConditionalFormatTable] = useState<TemplateTable | null>(null);
  const [groupsTable, setGroupsTable] = useState<TemplateTable | null>(null);

  // ⛔ Period access rules (`FR-2.15`) have no code — the create form
  // and the edit form of an existing one by `id` are deliberately separate, for the same
  // reason described in `PeriodAccessRuleEditor.tsx`. The drafts themselves live
  // in the dialog (`LocalDraft`); here — only the keys by which the page substitutes
  // a new initial value.
  const [periodRulesOpen, setPeriodRulesOpen] = useState(false);
  const [accessMatrixOpen, setAccessMatrixOpen] = useState(false);
  const [periodCreateKey, setPeriodCreateKey] = useState(0);
  const [manageSeed, setManageSeed] = useState<{ key: number; value: ManageSeed }>(() => ({
    key: 0,
    value: emptyManageSeed(id),
  }));

  const structure = useQuery({
    queryKey: queryKeys.templates.version(id),
    queryFn: () => apiFetch<TemplateStructureDto>(`/api/v1/template-versions/${id}/structure`),
  });

  // ⚠ The structure has arrived — the page is operational: pull in the publish and delete dialog chunks
  // (comment above `ReasonModal`).
  const structureLoaded = structure.data !== undefined;
  useEffect(() => {
    if (structureLoaded) preloadDialogs();
  }, [structureLoaded]);

  const publishMounted = useEverOpened(publishing);
  const deprecateMounted = useEverOpened(deprecating);
  const discardMounted = useEverOpened(discarding);
  const confirmMounted = useEverOpened(pendingDelete !== null);

  // ⛔ WCAG 2.4.3: the opener of "Withdraw from use" is remembered by the page — it is mounted and sees the transition on click
  // commit. `useRestoreFocus` inside `ReasonModal` reads focus only when the chunk has arrived, and the "More" →
  // "Withdraw from use" item, which has meanwhile vanished along with the menu, can no longer be found there: focus after closing fell onto `BODY`.
  // When the chunk is already present, both return to the same "More" button. "Publish" and delete are opened by buttons that stay
  // focused while the chunk is on its way — the modal's hook is enough for them (`TemplateVersionPage.lazyDialogFocus.test.tsx`).
  useRestoreFocus(deprecating);

  const node: CtorNode =
    structure.data === undefined ? { kind: 'root' } : parseNode(search.get('node'), structure.data);

  /**
   * Header fields of the version document (whole-document level, not a table) —
   * a separate endpoint from `…/structure` (server-session contract): the response
   * carries the full `HeaderFieldDefDto` without the poor structure-vs-PUT that
   * `savedColumns` compensates for columns (`headerField.ts`).
   */
  const headerFields = useQuery({
    queryKey: queryKeys.templates.headerFieldsOf(id),
    queryFn: () => getHeaderFields(id),
  });

  /**
   * Version publish. Right `Template.Publish`.
   *
   * ⛔ The reason is mandatory — the same pattern as methodology publish
   * (`MethodologiesPage.tsx`, FR-14.7) and the adjacent "withdraw from use" button
   * below: before that the field did not exist at all, and the publish log carried the literal
   * `"Publish"` — a string that LOOKS like a reason but is identical for every
   * call. A year later "Publish" in the log does not answer the question "why exactly was
   * this version put into circulation".
   */
  const publish = useMutation({
    mutationFn: (reason: string) =>
      apiFetch<TemplateConnectionsDto | null>(`/api/v1/template-versions/${id}/publish`, {
        method: 'POST',
        body: JSON.stringify({ reason } satisfies PublishVersionRequest),
      }),
    onSuccess: async (answer) => {
      setConnections(answer ?? null);

      // ⛔ X-33: the version state (and with it "Publish" / "Withdraw from use") the page
      // reads from the template's version LIST — without invalidating it after publish
      // the "Publish" button remained, and "Withdraw" appeared only after reload.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) }),
        invalidateVersionLists(),
      ]);
      setPublishing(false);
      setPublishProblems([]);
      saved(t('version.published'));
    },

    // ⚠ Publish fails with a list of structure problems: we show exactly that,
    // not "failed to publish". A2-01: the list is a block on the page (code and
    // reason of each problem); the toast with the first sentence ("… at position 0")
    // remains only for refusals without a list.
    onError: (error: unknown) => {
      const problems = publishProblemsOf(error);

      if (problems.length === 0) {
        showApiError(error);

        return;
      }

      setPublishing(false);
      setPublishProblems(problems);
    },
  });

  /**
   * Version clone (`FR-2.8`).
   *
   * ⛔ The only way to make a STRUCTURAL change to a published version: it is
   * frozen by a trigger in the database, and an "unfreeze" button deliberately does not exist.
   * Before the audit there was no clone in the interface at all (`A7-39`), i.e. after the first
   * publish a template became immutable forever.
   *
   * ⚠ `Code` and `RowKey` are preserved on cloning — otherwise the clone's formulas
   * would point into the void.
   */
  const clone = useMutation({
    mutationFn: (newVersion: string) =>
      apiFetch<VersionIdResponse>(`/api/v1/template-versions/${id}/clone`, {
        method: 'POST',
        body: JSON.stringify({ newVersion: newVersion.trim() } satisfies CloneVersionRequest),
      }),
    onSuccess: async (result) => {
      await invalidateVersionLists();
      setCloning(false);
      saved(t('version.cloned'));

      // Open the clone immediately: otherwise the user stays on the frozen
      // version and looks for the new one in the list.
      await navigate(`/admin/templates/${templateId ?? ''}/versions/${result.versionId}`);
    },
    onError: showApiError,
  });

  // ⚠ `FR-14.26`: the spinner on the button — only after 100 ms of the action, not from the first frame.
  const cloneLoading = usePendingLoading(clone.isPending);

  /**
   * Withdraw version from use (`FR-7.8`).
   *
   * ⛔ This is a rollback WITHOUT deletion: the version is referenced by projects, submitted
   * forms, reporting snapshots and the audit. The `Deprecated` state has existed since Stage 1
   * and was unreachable — nobody could move a version into it, so
   * deletion remained the only "rollback".
   *
   * ⚠ Projects bound to this version keep working: otherwise the rollback
   * would halt form filling mid-period (`FR-1.2`).
   */
  const deprecate = useMutation({
    mutationFn: (reason: string) =>
      apiFetch(`/api/v1/template-versions/${id}/deprecate`, {
        method: 'POST',
        body: JSON.stringify({ reason } satisfies DeprecateVersionRequest),
      }),
    onSuccess: async () => {
      await invalidateVersionLists();
      setDeprecating(false);
      saved(t('version.deprecated'));
    },
    onError: showApiError,
  });

  /**
   * Discard an unfinished draft (`DELETE /template-versions/{id}`). Right `Template.Publish`.
   *
   * ⛔ `Draft` only; the server refuses with `409` if the draft is referenced by a project, document or clone,
   * and the list of usages goes into the refusal text. After deletion the version page no longer exists —
   * we return to the template card.
   */
  const discard = useMutation({
    mutationFn: () => apiFetch(`/api/v1/template-versions/${id}`, { method: 'DELETE' }),
    onSuccess: async () => {
      setDiscarding(false);
      await invalidateVersionLists();
      saved(t('version.discarded'));
      await navigate(`/admin/templates/${templateId ?? ''}`);
    },
    onError: (error: unknown) => {
      setDiscarding(false);
      showApiError(error);
    },
  });

  /**
   * Sheet write (`FR-2.1`) — the first vertical slice of structure authoring
   * of a template through the API.
   */
  const saveSheetMutation = useMutation({
    mutationFn: (draft: SheetDraft) => saveSheet(id, draft),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setSheetDraft(null);
      saved(t('sheets.saved'));
    },
    onError: showApiError,
  });

  /** Sheet deletion — soft, `FR-7.6`. */
  const deleteSheetMutation = useMutation({
    mutationFn: (code: string) => deleteSheet(id, code),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setPendingDelete(null);
      saved(t('sheets.deleted'));
    },
    onError: showApiError,
  });

  const deleteSheetMutationLoading = usePendingLoading(deleteSheetMutation.isPending);

  /**
   * Table write (`W5.1`) — the second vertical slice of structure authoring
   * of a template through the API, the same pattern as the sheet above.
   */
  const saveTableMutation = useMutation({
    mutationFn: (args: { sheetCode: string; draft: TableDraft }) =>
      saveTable(id, args.sheetCode, args.draft),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setTableDraft(null);
      saved(t('tableDef.saved'));
    },
    onError: showApiError,
  });

  /** Table deletion — soft, `FR-7.6`. */
  const deleteTableMutation = useMutation({
    mutationFn: (args: { sheetCode: string; code: string }) =>
      deleteTable(id, args.sheetCode, args.code),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setPendingDelete(null);
      saved(t('tableDef.deleted'));
    },
    onError: showApiError,
  });

  /**
   * Column write (`W5.2`) — the third vertical slice of structure authoring
   * of a template through the API, modeled on the sheet and table writes above.
   */
  const saveColumnMutation = useMutation({
    mutationFn: ({ tableId, draft }: { tableId: number; draft: ColumnDraft }) =>
      saveColumn(id, tableId, draft),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setColumnEdit(null);
      saved(t('columns.saved'));
    },
    onError: showApiError,
  });

  /**
   * Column reordering (`FR-2.6`): drag-and-drop or "up/down" buttons.
   * Order is a presentation field, so the write is legal on a published version too
   * (`FR-7.2`) and goes through the same `PATCH …/presentation` as "Formatting".
   */
  const reorderColumnsMutation = useMutation({
    mutationFn: (args: {
      columns: readonly TemplateColumnDto[];
      from: number;
      to: number;
    }) => reorderColumns(id, args.columns, args.from, args.to),
    onSuccess: async (revision, { columns, from, to }) => {
      if (revision === null) return;
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      const moved = columns[from];
      saved(
        t('reorder.moved', {
          name: moved === undefined ? '' : localized(moved.headerL10n) || moved.code,
          position: to + 1,
          count: columns.length,
        }),
      );
    },
    onError: showApiError,
  });

  /** Reordering rows of a fixed table (AN-15): `RowDef.Ordinal` through the same `PATCH …/presentation`. */
  const reorderRowsMutation = useMutation({
    mutationFn: (args: {
      rows: TemplateStructureDto['sheets'][number]['tables'][number]['rows'];
      from: number;
      to: number;
    }) => reorderRows(id, args.rows, args.from, args.to),
    onSuccess: async (revision, { rows, from, to }) => {
      if (revision === null) return;
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      const moved = rows[from];
      saved(
        t('reorder.moved', {
          name: moved === undefined ? '' : (moved.label ?? moved.rowKey),
          position: to + 1,
          count: rows.length,
        }),
      );
    },
    onError: showApiError,
  });

  /** Column deletion — soft, `FR-7.6`. */
  const deleteColumnMutation = useMutation({
    mutationFn: ({ tableId, code }: { tableId: number; code: string }) => deleteColumn(id, tableId, code),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setPendingDelete(null);
      saved(t('columns.deleted'));
    },
    onError: showApiError,
  });

  /**
   * Document header field write — the same draft→publish contract as
   * the column (`W5.2`), whole-document level. DELETE does not exist (a deliberate
   * decision of the server session, `docs/build/02-contracts.md` §9) — so, unlike
   * the column, there is no delete mutation for header fields below.
   */
  const saveHeaderFieldMutation = useMutation({
    mutationFn: (draft: HeaderFieldDraft) => saveHeaderField(id, draft),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.headerFieldsOf(id) });
      setHeaderFieldEdit(null);
      saved(t('headerFields.saved'));
    },
    onError: showApiError,
  });

  /**
   * Row write (`W5.2`) — the fourth vertical slice of structure authoring
   * of a template through the API.
   */
  const saveRowMutation = useMutation({
    mutationFn: ({ tableId, draft }: { tableId: number; draft: RowDraft }) => saveRow(id, tableId, draft),
    onSuccess: async (result, variables) => {
      setSavedRows((prev) => ({ ...prev, [`${String(variables.tableId)}:${result.rowKey}`]: result }));
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setRowEdit(null);
      saved(t('rows.saved'));
    },
    onError: showApiError,
  });

  /** Row deletion — soft, `FR-7.6`. */
  const deleteRowMutation = useMutation({
    mutationFn: ({ tableId, rowKey }: { tableId: number; rowKey: string }) => deleteRow(id, tableId, rowKey),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setPendingDelete(null);
      saved(t('rows.deleted'));
    },
    onError: showApiError,
  });

  /**
   * Column or row formula write (`W5.3`) — the next slice of structure
   * authoring of a template through the API, modeled on the sheet above.
   *
   * ⚠ The version structure (`GET …/structure`) does not yet show existing formulas —
   * the same kind of gap as `SheetDto.tables` in W5.0 ("the next slice
   * introduces it"): adding `Formulas` to `TableDto` would mean editing
   * `TemplateStructureDto.cs`/`GetTemplateStructureHandler.cs`, which are outside
   * the bounds of this slice (SCOPE). So the button below always opens an EMPTY
   * form: you cannot yet see the existing formula text without remembering it —
   * but you can write a new one (which replaces the old).
   */
  const saveFormulaMutation = useMutation({
    mutationFn: (draft: FormulaDraft) => saveFormula(id, draft),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setFormulaDraft(null);
      saved(t('formulas.saved'));
    },
    onError: showApiError,
  });


  /**
   * Validation rule write for a table (W5.4, continuation of `FR-2.1` on
   * `ValidationRule`).
   */
  const saveValidationRuleMutation = useMutation({
    mutationFn: ({ tableId, draft }: { tableId: number; draft: ValidationRuleDraft }) =>
      saveValidationRule(id, tableId, draft),
    onSuccess: async (_result, variables) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) }),
        queryClient.invalidateQueries({ queryKey: validationRulesKey(id, variables.tableId) }),
      ]);
      setValidationRuleTable(null);
      saved(t('validationRules.saved'));
    },
    onError: showApiError,
  });

  /** Validation rule deletion — physical (unlike the sheet). */
  const deleteValidationRuleMutation = useMutation({
    mutationFn: ({ tableId, code }: { tableId: number; code: string }) =>
      deleteValidationRule(id, tableId, code),
    onSuccess: async (_result, variables) => {
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) }),
        queryClient.invalidateQueries({ queryKey: validationRulesKey(id, variables.tableId) }),
      ]);
      setPendingDelete(null);
      saved(t('validationRules.deleted'));
    },
    onError: showApiError,
  });

  /**
   * Creates a new period access rule (`FR-2.15`).
   *
   * ⛔ `POST`, not `PUT` by code: `PeriodAccessRuleDef` has no natural
   * code (`periodAccessRule.ts`).
   */
  const createPeriodRuleMutation = useMutation({
    mutationFn: (draft: CreatePeriodAccessRuleDraft) => createPeriodAccessRule(id, draft),
    onSuccess: async (created) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setPeriodCreateKey((n) => n + 1);

      // ⚠ A just-created rule is immediately substituted into the "edit by
      // id" form below: otherwise the id seen on screen would have to be retyped
      // by hand to edit or remove it right away.
      setManageSeed((seed) => ({
        key: seed.key + 1,
        value: { ruleId: created.id, draft: updatePeriodAccessRuleDraftOf(created) },
      }));
      saved(t('periodRules.added'));
    },
    onError: showApiError,
  });

  /** Changes the binding and behavior of an existing period access rule. */
  const savePeriodRuleMutation = useMutation({
    mutationFn: ({ ruleId, draft }: { ruleId: number; draft: UpdatePeriodAccessRuleDraft }) =>
      savePeriodAccessRule(id, ruleId, draft),
    onSuccess: async () => {
      saved(t('periodRules.saved'));
    },
    onError: showApiError,
  });

  /** Removes a period access rule (physically). */
  const deletePeriodRuleMutation = useMutation({
    mutationFn: (ruleId: number) => deletePeriodAccessRule(id, ruleId),
    onSuccess: async () => {
      setManageSeed((seed) => ({ key: seed.key + 1, value: emptyManageSeed(id) }));
      saved(t('periodRules.deleted'));
    },
    onError: showApiError,
  });
  // ⛔ UI audit, lane 7: `editable` here WAS hardcoded to `true` — the predecessor
  // comment explained this by `TemplateStructureDto` not carrying the version
  // status, while the version list lives on ANOTHER page. As a result "Publish" and
  // "Withdraw from use" stayed fully active FOREVER, including for an already
  // published or withdrawn version, although the server (`ECR-TMPL-0409`)
  // would reject both actions anyway outside their only valid state
  // (`TemplateVersion.cs`: `Publish` requires `Draft`, `Deprecate` — exactly
  // `Published`, never `Draft`). The version list — the same endpoint
  // already working on `ExpressionsPage`/`TemplateVersionsPage` — gives the status
  // without having to extend the `TemplateStructureDto` contract for a single
  // field.
  // ⚠ `FR-14.26`: the row delete spinner — only after 100 ms of the action, not from the first frame
  // (UI-36 moved these buttons into `features/templates/ctor/*`; the delay is here, where the mutations are).
  const deleteTableLoading = usePendingLoading(deleteTableMutation.isPending);
  const deleteColumnLoading = usePendingLoading(deleteColumnMutation.isPending);
  const deleteRowLoading = usePendingLoading(deleteRowMutation.isPending);
  const deleteRuleLoading = usePendingLoading(deleteValidationRuleMutation.isPending);

  const templateIdNumber = Number(templateId);

  // ⛔ PSS-19c: all template versions (`templateVersionsQuery`): the 101st version would otherwise have no state on this page.
  // ⚠ The query description — a lazy `import()` with delegation (review L10, M3): the route stands at 249.6 KB against a limit of
  // 250 (`D-132`), and even a separate tiny `templateQueries` chunk in the static graph pushed it over the limit. The key is
  // the same, the read is the same (`templateVersionsQuery`), the guard `templateQueries.guard.test.ts` verifies this.
  const versionsList = useQuery({
    queryKey: queryKeys.templates.versionsOf(templateIdNumber),
    queryFn: async (context) =>
      (await import('@/features/templates/templateQueries')).templateVersionsQuery(templateIdNumber).queryFn(context),
    enabled: Number.isFinite(templateIdNumber),
  });

  const versionSummary = versionsList.data?.items.find((v) => v.id === id);
  const versionStatus = versionSummary?.status;

  /*
   * ⛔ X-15: period access rule roles are chosen from a list, not
   * typed in as an identifier. The role list needs the right `Security.ManageRoles`;
   * without it (or on refusal) the form keeps the numeric field (`roles: null`).
   */
  const canListRoles = can(session.data, 'Security.ManageRoles');
  const roles = useQuery({
    queryKey: ['roles'],
    queryFn: () => apiFetch<RoleView[]>('/api/v1/roles'),
    enabled: periodRulesOpen && canListRoles,
  });
  const roleOptions =
    !canListRoles || roles.error !== null
      ? null
      : (roles.data ?? []).map((role) => ({ id: role.id, label: role.code }));
  const canPublish = versionStatus === 'Draft';
  const canWithdraw = versionStatus === 'Published';
  const noSheets = structure.data !== undefined && structure.data.sheets.length === 0;

  // ⛔ The sheet form, unlike the publish button above, is HIDDEN on a
  // published version: `isEditable` is computed by the SERVER (the same flag
  // as `TableRelationsDto.isEditable` on the relations page) — otherwise
  // a shown form would be a promise that `ECR-TMPL-0409` would not
  // keep anyway.
  const canEditSheets = can(session.data, 'Template.Edit') && (structure.data?.isEditable ?? false);

  // Column codes of the whole version — for conditional formatting (L9-22); `undefined` until the structure has arrived.
  const versionColumnCodes = structure.data?.sheets.flatMap((sheet) =>
    sheet.tables.flatMap((table) => table.columns.map((column) => column.code)),
  );

  const nextOrdinal = (() => {
    const sheets = structure.data?.sheets ?? [];
    return sheets.length === 0 ? 0 : Math.max(...sheets.map((s) => s.ordinal)) + 1;
  })();

  return (
    <>
      <PageHeader
        // ⛔ X-17: here stood the version IDENTIFIER ("Template version 10"), not its
        // number — a person looked for version "10", which does not exist in the template.
        title={
          versionSummary === undefined
            ? t('version.title')
            : t('version.titleOf', { version: versionSummary.version })
        }
        actions={
          /* ✎ b4b, mockup `screens-templates.js` (version header: Compare · More · Publish)
              and KIT §1.2: one primary action, ≤ 2 secondary, the rest — in the "More" menu.
              There used to be six buttons in a row. The rights and display conditions of each action are the same
              as before the move into the menu (comments for each — in `VersionMoreItems`). */
          <Group gap="xs">
            {/* ⚠ Version comparison is available with the VIEW right: the question
                "what will change" is legitimate also for someone who edits nothing —
                it is exactly where the migration decision starts. */}
            {can(session.data, 'Template.View') && (
              <VersionDiffButton templateVersionId={id} versions={versionsList.data?.items} />
            )}

            <VersionMoreMenu
              items={[
                // ⛔ Access matrix (`FR-2.18`) — the VIEW right.
                can(session.data, 'Template.View')
                  ? { key: 'matrix', label: t('version.accessMatrix'), onClick: () => setAccessMatrixOpen(true) }
                  : null,
                // ⛔ Period access rules (`FR-2.15`) — next to the matrix.
                canEditSheets
                  ? { key: 'period-rules', label: t('periodRules.title'), onClick: () => setPeriodRulesOpen(true) }
                  : null,
                // ⛔ Table relations (`FR-2.12`, `FR-2.13`) — a separate page.
                can(session.data, 'Template.View')
                  ? {
                      key: 'relations',
                      label: t('version.relations'),
                      onClick: () =>
                        void navigate(`/admin/templates/${templateId ?? ''}/versions/${String(id)}/relations`),
                    }
                  : null,
                // ⛔ Clone — the only way to change the structure after publication (`FR-7.1`).
                can(session.data, 'Template.Edit')
                  ? { key: 'clone', label: t('version.clone'), onClick: () => setCloning(true) }
                  : null,
                // ⚠ Withdraw from use — only a published version, publish right.
                canWithdraw && can(session.data, 'Template.Publish')
                  ? { key: 'deprecate', label: t('version.deprecate'), onClick: () => setDeprecating(true), danger: true }
                  : null,
                // ⚠ Discard — only a draft, publish right: the action is irreversible.
                canPublish && can(session.data, 'Template.Publish')
                  ? { key: 'discard', label: t('version.discard'), onClick: () => setDiscarding(true), danger: true }
                  : null,
              ]}
            />

            {canPublish && can(session.data, 'Template.Publish') && (
              // B-11: there is nothing to publish in a version without sheets — the button is disabled with an explanation (until the structure arrives — active).
              // ⚠ The explanation is the wrapper's `title`, not a `Tooltip`: the route is at the 250 KB limit (D-132), `Tooltip` pushed it over.
              <span title={noSheets ? t('version.publishNoSheets') : undefined}>
                <Button onClick={() => setPublishing(true)} disabled={noSheets} data-testid="version-publish">
                  {t('version.publish')}
                </Button>
              </span>
            )}

            {can(session.data, 'Template.View') && (
              <AccessMatrix
                templateVersionId={id}
                opened={accessMatrixOpen}
                onClose={() => setAccessMatrixOpen(false)}
              />
            )}
          </Group>
        }
      />

      <VersionStateLine
        status={versionStatus}
        presentationRevision={structure.data?.presentationRevision}
        savedAt={savedAt}
      />

      {/* ✎ D-474: version layout. A draft with the `Template.Edit` right (`canEditSheets`: right + server `isEditable`) —
          a list; otherwise — a read-only badge. A server without the `layout` field — we show nothing. */}
      {structure.data?.layout !== undefined && (
        <Suspense fallback={null}>
          <TemplateLayoutControl
            templateVersionId={id}
            layout={structure.data.layout}
            editable={canEditSheets}
            onSaved={() => setSavedAt(new Date())}
          />
        </Suspense>
      )}

      {/*
       * ⛔ Audit pass 8, lane7, item 11: a published version correctly does not allow
       * editing the structure, but the ONLY explanation before the fix lived INSIDE the
       * clone dialog (`version.cloneHint`), which one has to guess to
       * open. The `· Fixed` label next to the table (`tableDef.rowModeFixed`) is
       * about SOMETHING ELSE (the way rows are formed, not the freeze state) and misleadingly
       * looks like an explanation. The banner here is ON the page itself, not only in
       * the clone dialog, shown by the same flag that already
       * hides the sheet form (`canEditSheets` above reads the same
       * `structure.data?.isEditable`).
       */}
      {/*
        ⛔ Directive D15 §0, rule L10: the version state is computed as
        `versionsList.data?.items.find(…)?.status`, so on a refusal of
        `GET /templates/{id}/versions` it is `undefined` — exactly the same
        value as "the version is not in the list". Both buttons below
        (`canPublish`, `canWithdraw`) therefore DISAPPEARED, and an administrator with
        the `Template.Publish` right read this as "the version is already published" or
        "no right" — and went looking for another version or another person.

        ⚠ The buttons themselves stay hidden: when the state is unknown, the action must
        degrade toward DENIAL (the same conclusion as in `PeriodsPage`,
        #452). What is new here is a visible reason instead of silence.

        ⚠ The banner only for those with the publish right: the others never
        see these buttons, and a message about a list they do not
        use would be noise.
      */}
      {publishProblems.length > 0 && (
        <Suspense fallback={null}>
          <PublishProblemsAlert problems={publishProblems} onClose={() => setPublishProblems([])} />
        </Suspense>
      )}

      {connections !== null && (
        <Suspense fallback={null}>
          <TemplateConnectionsAnswer connections={connections} onClose={() => setConnections(null)} />
        </Suspense>
      )}

      {can(session.data, 'Template.Publish') && versionsList.error !== null && (
        <ErrorAlert error={versionsList.error} onRetry={() => void versionsList.refetch()} />
      )}

      {/* UI-36: the banner — with the "Clone to new draft" action right in it (mockup `tv-frozen`), not
          just an explanation of where to find the button in the header. */}
      {can(session.data, 'Template.Edit') && structure.data?.isEditable === false && (
        <Alert color="statusWarning" variant="light" mb="sm" data-testid="ctor-frozen">
          <Group justify="space-between" wrap="nowrap" gap="sm">
            <Text size="sm">{t('version.structureFrozen')}</Text>
            <Button size="xs" variant="default" onClick={() => setCloning(true)}>
              {t('ctor.cloneToDraft')}
            </Button>
          </Group>
        </Alert>
      )}

      {/*
       * ⚠ Document header fields live in the version overview (tree root). A version with no
       * sheets has no tree — then they stand here, above the empty state, otherwise
       * there would be no way into them at all.
       */}
      {structure.data?.sheets.length === 0 && (
        <HeaderFieldsSection
          fields={headerFields}
          canEdit={canEditSheets}
          onAdd={() => setHeaderFieldEdit(emptyHeaderFieldDraft(null))}
          onEdit={(field) => setHeaderFieldEdit(headerFieldDraftOf(field))}
        />
      )}

      {/*
       * ⚠ A version without sheets is a separate state: such a version cannot be published, and
       * learning this from a publish refusal is worse than seeing it on screen.
       * `emptyAction` gives a way OUT of this state right FROM the entry: the "add
       * sheet" button is shown here too — otherwise an empty version would remain a dead
       * end (`S-03`), since there is no list itself to show.
       */}
      <AsyncBoundary<TemplateStructureDto>
        isPending={structure.isPending}
        error={structure.error}
        data={structure.data}
        isEmpty={(version) => version.sheets.length === 0}
        emptyTitle={t('version.empty')}
        emptyHint={t('version.emptyHint')}
        emptyAction={
          canEditSheets && (
            <Button onClick={() => setSheetDraft(emptyDraft(0))}>{t('sheets.add')}</Button>
          )
        }
        skeleton="form"
        onRetry={() => void structure.refetch()}
      >
        {(version) => (
          <div className="ecr-ctor-split">
            <CtorTree
              id={treeId}
              structure={version}
              version={versionSummary?.version}
              selected={node}
              hidden={!treeOpen}
              onSelect={(next) => {
                selectNode(next);
                if (narrow) setTreeOpen(false);
              }}
            />
            <div className="ecr-ctor-main">
              {node.kind === 'root' && (
                <VersionOverview
                  structure={version}
                  version={versionSummary?.version}
                  treeToggle={treeToggle}
                  canEdit={canEditSheets}
                  onAddSheet={() => setSheetDraft(emptyDraft(nextOrdinal))}
                  onOpenSheet={(code) => selectNode({ kind: 'sheet', code })}
                  headerFields={
                    <HeaderFieldsSection
                      fields={headerFields}
                      canEdit={canEditSheets}
                      onAdd={() => setHeaderFieldEdit(emptyHeaderFieldDraft(null))}
                      onEdit={(field) => setHeaderFieldEdit(headerFieldDraftOf(field))}
                    />
                  }
                />
              )}

              {node.kind === 'sheet' &&
                (() => {
                  const sheets = sortedSheets(version);
                  const index = sheets.findIndex((candidate) => candidate.code === node.code);
                  const sheet = sheets[index];
                  if (sheet === undefined) return null;

                  return (
                    <SheetOverview
                      sheet={sheet}
                      sheetNo={index + 1}
                      sheetCount={sheets.length}
                      treeToggle={treeToggle}
                      canEdit={canEditSheets}
                      // ⛔ Only the pressed button: before that `loading` spun on the buttons of ALL sheets.
                      deleting={deleteSheetMutationLoading && deleteSheetMutation.variables === sheet.code}
                      onEdit={() => setSheetDraft(draftOf(sheet))}
                      onDelete={() =>
                        setPendingDelete({ kind: 'sheet', code: sheet.code, name: localized(sheet.nameL10n) || sheet.code })
                      }
                      onAddTable={() =>
                        setTableDraft({
                          sheetCode: sheet.code,
                          draft: emptyTableDraft(
                            sheet.tables.length === 0 ? 0 : Math.max(...sheet.tables.map((t2) => t2.ordinal)) + 1,
                          ),
                        })
                      }
                      onOpenTable={(tableId) => selectNode({ kind: 'table', id: tableId })}
                    />
                  );
                })()}

              {node.kind === 'table' &&
                (() => {
                  const located = locateTable(version, node.id);
                  if (located === undefined) return null;
                  const { table, sheet } = located;
                  const nextColumnOrdinal =
                    table.columns.length === 0 ? 0 : Math.max(...table.columns.map((c) => c.ordinal)) + 1;
                  const nextRowOrdinal =
                    table.rows.length === 0 ? 0 : Math.max(...table.rows.map((r) => r.ordinal)) + 1;

                  return (
                    <Suspense fallback={<Skeleton height={240} radius="sm" m="md" />}>
                    <TableWorkspace
                      key={table.id}
                      templateVersionId={id}
                      located={located}
                      tab={tab}
                      onTab={selectTab}
                      treeToggle={treeToggle}
                      canEditStructure={canEditSheets}
                      deleting={deleteTableLoading && deleteTableMutation.variables?.code === table.code}
                      deletingRuleCode={
                        deleteRuleLoading
                          ? (deleteValidationRuleMutation.variables?.code ?? null)
                          : null
                      }
                      onProperties={() => setTableDraft({ sheetCode: sheet.code, draft: tableDraftOf(table) })}
                      onConditionalFormat={() => setConditionalFormatTable(table)}
                      onManageGroups={() => setGroupsTable(table)}
                      canEditPresentation={can(session.data, 'Template.Edit')}
                      canToggleManualOverride={can(session.data, 'Template.Edit')}
                      canViewPiBindings={
                        can(session.data, 'Integration.View') || can(session.data, 'Integration.Manage')
                      }
                      canManagePiBindings={can(session.data, 'Integration.Manage')}
                      onDelete={() =>
                        setPendingDelete({
                          kind: 'table',
                          sheetCode: sheet.code,
                          code: table.code,
                          name: localized(table.nameL10n) || table.code,
                        })
                      }
                      onAddColumn={() =>
                        setColumnEdit({ tableId: table.id, code: '', draft: emptyColumnDraft(nextColumnOrdinal) })
                      }
                      onFormula={(target) =>
                        setFormulaDraft(
                          target.kind === 'Column'
                            ? columnFormulaDraft(table.id, target.column)
                            : rowFormulaDraft(table.id, target.row),
                        )
                      }
                      onAddRule={() => setValidationRuleTable(table.id)}
                      onDeleteRule={(code) => setPendingDelete({ kind: 'rule', tableId: table.id, code })}
                      columns={
                        <>
                        {/* B-12: the "Rows excluded when" rule reads lookup columns — over an empty column list it does not exist. */}
                        {table.columns.length > 0 && (
                          <Suspense fallback={<Skeleton height={280} mb="sm" radius="sm" />}>
                            <RowExclusionEditor
                              templateVersionId={id}
                              sheetCode={sheet.code}
                              table={table}
                              canEdit={canEditSheets}
                            />
                          </Suspense>
                        )}
                        <ColumnsTable
                          table={table}
                          templateVersionId={id}
                          presentationRevision={version.presentationRevision}
                          canEditPresentation={can(session.data, 'Template.Edit')}
                          canEditStructure={canEditSheets}
                          reorderPending={reorderColumnsMutation.isPending}
                          deletingCode={
                            deleteColumnLoading ? (deleteColumnMutation.variables?.code ?? null) : null
                          }
                          onReorder={(from, to) =>
                            reorderColumnsMutation.mutate({ columns: table.columns, from, to })
                          }
                          onUsage={(column) => setColumnUsageFor(column.id)}
                          onPresentation={(column) => {
                            setPresentationUsed(true);
                            setEditing(column);
                          }}
                          onEdit={(column) => setColumnEdit({ tableId: table.id, code: column.code, draft: null })}
                          onDelete={(column) =>
                            setPendingDelete({
                              kind: 'column',
                              tableId: table.id,
                              code: column.code,
                              name: localized(column.headerL10n) || column.code,
                            })
                          }
                          onFormula={(column) => setFormulaDraft(columnFormulaDraft(table.id, column))}
                        />
                        </>
                      }
                      rows={
                        table.rowMode === 'Dynamic' ? null : (
                          <RowsTable
                            table={table}
                            canEditStructure={canEditSheets}
                            reorderPending={reorderRowsMutation.isPending}
                            deletingRowKey={
                              deleteRowLoading ? (deleteRowMutation.variables?.rowKey ?? null) : null
                            }
                            onReorder={(from, to) => reorderRowsMutation.mutate({ rows: table.rows, from, to })}
                            onAdd={() => setRowEdit({ tableId: table.id, draft: emptyRowDraft(nextRowOrdinal) })}
                            onEdit={(row) =>
                              setRowEdit({
                                tableId: table.id,
                                draft: rowDraftOf(row, savedRows[`${String(table.id)}:${row.rowKey}`]),
                              })
                            }
                            onDelete={(row) =>
                              setPendingDelete({
                                kind: 'row',
                                tableId: table.id,
                                rowKey: row.rowKey,
                                name: row.label ?? row.rowKey,
                              })
                            }
                            onFormula={(row) => setFormulaDraft(rowFormulaDraft(table.id, row))}
                          />
                        )
                      }
                    />
                    </Suspense>
                  );
                })()}
            </div>
          </div>
        )}
      </AsyncBoundary>

      {presentationUsed && (
        <Suspense fallback={null}>
          <PresentationEditor
            templateVersionId={id}
            column={editing}
            headerGroups={editing === null ? undefined : structure.data?.sheets.flatMap((sheet) => sheet.tables).find((table) => table.columns.some((column) => column.id === editing.id))?.headerGroups}
            onClose={() => setEditing(null)}
          />
        </Suspense>
      )}

      {publishMounted && (
        <Suspense fallback={null}>
          <ReasonModal
            opened={publishing}
            title={t('version.publish')}
            label={t('workflow.reason')}
            description={t('version.publishHint')}
            confirmLabel={t('version.publish')}
            isPending={publish.isPending}
            onConfirm={(reason) => publish.mutate(reason)}
            onClose={() => setPublishing(false)}
          >
            {/* fx-publish-connects-columns: which result columns get a methodology by themselves, and which stay empty. */}
            <Suspense fallback={null}>
              <TemplateConnectionsNote templateVersionId={id} enabled={publishing} />
            </Suspense>
            {/* Consequences for report sets: display only, does not block publishing (PLAN.md of report sets, 6.2). */}
            <Suspense fallback={null}>
              <TemplateVersionImpactNote templateVersionId={id} enabled={publishing} />
            </Suspense>
          </ReasonModal>
        </Suspense>
      )}

      {deprecateMounted && (
        <Suspense fallback={null}>
          <ReasonModal
            opened={deprecating}
            title={t('version.deprecate')}
            label={t('workflow.reason')}
            description={t('version.deprecateHint')}
            confirmLabel={t('version.deprecate')}
            isPending={deprecate.isPending}
            onConfirm={(reason) => deprecate.mutate(reason)}
            onClose={() => setDeprecating(false)}
          />
        </Suspense>
      )}

      {discardMounted && (
        <Suspense fallback={null}>
          <ConfirmModal
            opened={discarding}
            title={t('version.discardTitle', { version: versionSummary?.version ?? '' })}
            text={t('version.discardText')}
            verb={t('version.discard')}
            danger
            isPending={discard.isPending}
            onConfirm={() => discard.mutate()}
            onClose={() => setDiscarding(false)}
          />
        </Suspense>
      )}

      <FormModal opened={cloning} onClose={() => setCloning(false)} title={t('version.clone')}>
        <LocalDraft initial="">
          {(newVersion, setNewVersion) => (
            <>
              <TextInput
                label={t('templates.versionNumber')}
                description={t('version.cloneHint')}
                value={newVersion}
                onChange={(event) => setNewVersion(event.currentTarget.value)}
                data-autofocus
              />

              <DialogFooter mt="md">
                <Button variant="default" onClick={() => setCloning(false)}>
                  {t('common.cancel')}
                </Button>
                <Button
                  data-dialog-primary
                  disabled={newVersion.trim().length === 0}
                  loading={cloneLoading}
                  onClick={() => {
                    if (clone.isPending) return;
                    clone.mutate(newVersion);
                  }}
                >
                  {t('version.clone')}
                </Button>
              </DialogFooter>
            </>
          )}
        </LocalDraft>
      </FormModal>

      <FormModal
        opened={sheetDraft !== null}
        onClose={() => setSheetDraft(null)}
        title={sheetDraft?.isNew === true ? t('sheets.add') : t('sheets.editTitle')}
      >
        {sheetDraft !== null && (
          <LocalDraft initial={sheetDraft}>
            {(draft, setDraft) => (
              <Suspense fallback={null}>
                <SheetEditor
                  draft={draft}
                  disabled={!canEditSheets}
                  saving={saveSheetMutation.isPending}
                  onChange={setDraft}
                  onSubmit={() => saveSheetMutation.mutate(draft)}
                  onCancel={() => setSheetDraft(null)}
                />
              </Suspense>
            )}
          </LocalDraft>
        )}
      </FormModal>

      <FormModal
        opened={tableDraft !== null}
        onClose={() => setTableDraft(null)}
        title={tableDraft?.draft.isNew === true ? t('tableDef.add') : t('tableDef.editTitle')}
      >
        {tableDraft !== null && (
          <LocalDraft initial={tableDraft.draft}>
            {(draft, setDraft) => (
              <Suspense fallback={null}>
                <TableEditor
                  draft={draft}
                  disabled={!canEditSheets}
                  saving={saveTableMutation.isPending}
                  onChange={setDraft}
                  onSubmit={() => saveTableMutation.mutate({ sheetCode: tableDraft.sheetCode, draft })}
                  onCancel={() => setTableDraft(null)}
                />
              </Suspense>
            )}
          </LocalDraft>
        )}
      </FormModal>

      <FormModal
        opened={columnEdit !== null}
        onClose={() => setColumnEdit(null)}
        title={columnEdit?.draft?.isNew === true ? t('columns.add') : t('columns.editTitle')}
      >
        {columnEdit !== null && (() => {
          const editor = (initial: ColumnDraft): JSX.Element => (
            <LocalDraft initial={initial}>
              {(draft, setDraft) => (
                <Suspense fallback={null}>
                  <ColumnEditor
                    draft={draft}
                    disabled={!canEditSheets}
                    saving={saveColumnMutation.isPending}
                    templateVersionId={id}
                    tableId={columnEdit.tableId}
                    onChange={setDraft}
                    onSubmit={() => saveColumnMutation.mutate({ tableId: columnEdit.tableId, draft })}
                    onCancel={() => setColumnEdit(null)}
                  />
                </Suspense>
              )}
            </LocalDraft>
          );

          return columnEdit.draft !== null ? (
            editor(columnEdit.draft)
          ) : (
            <ExistingColumn templateVersionId={id} tableId={columnEdit.tableId} code={columnEdit.code}>
              {editor}
            </ExistingColumn>
          );
        })()}
      </FormModal>

      <FormModal
        opened={headerFieldEdit !== null}
        onClose={() => setHeaderFieldEdit(null)}
        title={headerFieldEdit?.isNew === true ? t('headerFields.add') : t('headerFields.editTitle')}
      >
        {headerFieldEdit !== null && (
          <LocalDraft initial={headerFieldEdit}>
            {(draft, setDraft) => (
              <Suspense fallback={null}>
                <HeaderFieldEditor
                  draft={draft}
                  disabled={!canEditSheets}
                  saving={saveHeaderFieldMutation.isPending}
                  onChange={setDraft}
                  onSubmit={() => saveHeaderFieldMutation.mutate(draft)}
                  onCancel={() => setHeaderFieldEdit(null)}
                />
              </Suspense>
            )}
          </LocalDraft>
        )}
      </FormModal>

      <FormModal
        opened={columnUsageFor !== null}
        onClose={() => setColumnUsageFor(null)}
        title={t('registries.tabUsage')}
      >
        {columnUsageFor !== null && (
          <Suspense fallback={null}>
            <TemplateColumnUsage columnDefId={columnUsageFor} isDraft={versionStatus === 'Draft'} />
          </Suspense>
        )}
      </FormModal>

      <FormModal
        opened={rowEdit !== null}
        onClose={() => setRowEdit(null)}
        title={rowEdit?.draft.isNew === true ? t('rows.add') : t('rows.editTitle')}
      >
        {rowEdit !== null && (
          <LocalDraft initial={rowEdit.draft}>
            {(draft, setDraft) => (
              <Suspense fallback={null}>
                <RowEditor
                  draft={draft}
                  disabled={!canEditSheets}
                  saving={saveRowMutation.isPending}
                  onChange={setDraft}
                  onSubmit={() => saveRowMutation.mutate({ tableId: rowEdit.tableId, draft })}
                  onCancel={() => setRowEdit(null)}
                  parentRows={
                    structure.data?.sheets
                      .flatMap((sheet) => sheet.tables)
                      .find((table) => table.id === rowEdit.tableId)?.rows ?? []
                  }
                  hasRowMonths={
                    structure.data?.sheets
                      .flatMap((sheet) => sheet.tables)
                      .some((table) => table.id === rowEdit.tableId && table.layoutKind === 'PerPeriodInstance') ?? false
                  }
                />
              </Suspense>
            )}
          </LocalDraft>
        )}
      </FormModal>

      <ResizableModal
        guard
        sizeKey="template.formula"
        opened={formulaDraft !== null}
        onClose={() => setFormulaDraft(null)}
        title={t('formulas.edit')}
        size="lg"
      >
        {formulaDraft !== null && (
          <LocalDraft initial={formulaDraft}>
            {(draft, setDraft) => (
              <Suspense fallback={null}>
                <FormulaEditor
                  draft={draft}
                  templateVersionId={id}
                  structure={structure.data}
                  disabled={!canEditSheets}
                  saving={saveFormulaMutation.isPending}
                  onChange={setDraft}
                  onSubmit={() => saveFormulaMutation.mutate(draft)}
                  onCancel={() => setFormulaDraft(null)}
                />
              </Suspense>
            )}
          </LocalDraft>
        )}
      </ResizableModal>


      {/*
       * ⛔ Validation rule (W5.4). The PUT-by-code form stands next to
       * the compact deletion by the same code: the list of existing rules
       * is not carried by the version structure (it lives only in a cached snapshot read
       * by the validation engine, not by the GET response), so editing means
       * typing the code and overwriting, not picking a row from a list.
       */}
      <ResizableModal
        guard
        sizeKey="template.conditionalFormat"
        opened={conditionalFormatTable !== null}
        onClose={() => setConditionalFormatTable(null)}
        title={t('conditionalFormat.title')}
        size="xl"
      >
        {conditionalFormatTable !== null && (
          <Suspense fallback={null}>
            <ConditionalFormatPanel
              templateVersionId={id}
              canEdit={canEditSheets}
              // L9-22: codes of ALL columns of the version — rules of vanished columns ("orphans") are not returned in PUT.
              versionColumnCodes={versionColumnCodes}
              columns={conditionalFormatTable.columns.map((column) => ({
                code: column.code,
                label: localized(column.headerL10n) || column.code,
                headerGroupId: column.headerGroupId,
              }))}
              headerGroups={conditionalFormatTable.headerGroups}
            />
          </Suspense>
        )}
      </ResizableModal>

      {groupsTable !== null && (
        <Suspense fallback={null}>
          <ColumnGroupsDialog
            key={groupsTable.id}
            templateVersionId={id}
            tableId={groupsTable.id}
            groups={groupsTable.headerGroups}
            onClose={() => setGroupsTable(null)}
          />
        </Suspense>
      )}

      <ResizableModal
        guard
        sizeKey="template.validationRule"
        opened={validationRuleTable !== null}
        onClose={() => setValidationRuleTable(null)}
        title={t('ctor.addRule')}
      >
        {validationRuleTable !== null && (
          <Stack gap="md">
            {/* UI-36: existing rules (X-15: a list with deletion) — in the
                "Validation rules" tab of the workspace; here only the form of a new rule. */}
            <LocalDraft initial={emptyValidationRuleDraft()}>
              {(draft, setDraft) => (
                <Suspense fallback={null}>
                  <ValidationRuleEditor
                    draft={draft}
                    templateVersionId={id}
                    tableDefId={validationRuleTable}
                    structure={structure.data}
                    disabled={!canEditSheets}
                    saving={saveValidationRuleMutation.isPending}
                    onChange={setDraft}
                    onSubmit={() =>
                      saveValidationRuleMutation.mutate({ tableId: validationRuleTable, draft })
                    }
                    onCancel={() => setValidationRuleTable(null)}
                  />
                </Suspense>
              )}
            </LocalDraft>

          </Stack>
        )}
      </ResizableModal>

      {/*
       * ⛔ Period access rules (`FR-2.15`, W5.4). Two forms in one
       * window — creating a new one (`POST`) and editing/deleting an existing one by
       * `id` (`PUT`/`DELETE`) — for the same reason described in
       * `PeriodAccessRuleEditor.tsx`: the entity has no code, and an existing
       * row can be addressed only by what the server has already shown.
       */}
      <FormModal
        opened={periodRulesOpen}
        onClose={() => setPeriodRulesOpen(false)}
        title={t('periodRules.title')}
        size="lg"
      >
        {/* ⚠ One boundary for both forms, not two: they live in one module,
            i.e. in one chunk — a second boundary would give a second empty frame with
            no benefit. */}
        {/* ⚠ Both drafts are local (`LocalDraft`), like the rest of the dialogs:
            the page only substitutes a new initial value through `key`
            (a just-created rule, reset after deletion). Unsaved
            input is now not preserved when the window closes — as in every
            other dialog of this page. */}
        <Suspense fallback={null}>
        <Stack gap="lg">
          {/* ⛔ R-21: both `LocalDraft`s are siblings with a numeric `key` starting from zero,
              i.e. with the SAME key "0" (React: "Encountered two children with
              the same key"). A prefix tells them apart. */}
          <LocalDraft key={`create-${String(periodCreateKey)}`} initial={emptyPeriodAccessRuleDraft()}>
            {(draft, setDraft) => (
              <PeriodAccessRuleEditor
                draft={draft}
                structure={structure.data}
                roles={roleOptions}
                disabled={!canEditSheets}
                saving={createPeriodRuleMutation.isPending}
                onChange={setDraft}
                onSubmit={() => {
                  // ⛔ B149 (KIT §6.9): the rules window is always mounted — a closed `Modal` stays in the DOM with the form for ~200 ms.
                  if (!periodRulesOpen || createPeriodRuleMutation.isPending) return;
                  createPeriodRuleMutation.mutate(draft);
                }}
              />
            )}
          </LocalDraft>

          <Divider label={t('periodRules.manage')} />

          <LocalDraft key={`manage-${String(manageSeed.key)}`} initial={manageSeed.value}>
            {(manage, setManage) => (
              <PeriodAccessRuleManager
                ruleId={manage.ruleId}
                draft={manage.draft}
                structure={structure.data}
                roles={roleOptions}
                disabled={!canEditSheets}
                saving={savePeriodRuleMutation.isPending}
                deleting={deletePeriodRuleMutation.isPending}
                onRuleIdChange={(ruleId) => setManage({ ...manage, ruleId })}
                onChange={(draft) => setManage({ ...manage, draft })}
                onSave={() => {
                  if (!periodRulesOpen || savePeriodRuleMutation.isPending) return;
                  if (manage.ruleId !== null) {
                    savePeriodRuleMutation.mutate({ ruleId: manage.ruleId, draft: manage.draft });
                  }
                }}
                onDelete={() => {
                  if (!periodRulesOpen || deletePeriodRuleMutation.isPending) return;
                  if (manage.ruleId !== null) {
                    deletePeriodRuleMutation.mutate(manage.ruleId);
                  }
                }}
              />
            )}
          </LocalDraft>
        </Stack>
        </Suspense>
      </FormModal>

      {confirmMounted && (
        <Suspense fallback={null}>
          <ConfirmModal
            opened={pendingDelete !== null}
            title={deleteTitle(pendingDelete)}
            text={pendingDelete?.kind === 'rule' ? t('validationRules.deleteText') : t('structure.deleteText')}
            verb={deleteVerb(pendingDelete)}
            isPending={
              deleteSheetMutation.isPending ||
              deleteTableMutation.isPending ||
              deleteColumnMutation.isPending ||
              deleteRowMutation.isPending ||
              deleteValidationRuleMutation.isPending
            }
            onConfirm={() => {
              if (pendingDelete === null) return;

              switch (pendingDelete.kind) {
                case 'sheet':
                  deleteSheetMutation.mutate(pendingDelete.code);
                  break;
                case 'table':
                  deleteTableMutation.mutate({ sheetCode: pendingDelete.sheetCode, code: pendingDelete.code });
                  break;
                case 'column':
                  deleteColumnMutation.mutate({ tableId: pendingDelete.tableId, code: pendingDelete.code });
                  break;
                case 'row':
                  deleteRowMutation.mutate({ tableId: pendingDelete.tableId, rowKey: pendingDelete.rowKey });
                  break;
                case 'rule':
                  deleteValidationRuleMutation.mutate({ tableId: pendingDelete.tableId, code: pendingDelete.code });
                  break;
              }
            }}
            onClose={() => setPendingDelete(null)}
          />
        </Suspense>
      )}
    </>
  );
}

/** Confirmation title — with the object name (`ConfirmModal`, rule `L6`). */
function deleteTitle(target: DeleteTarget | null): string {
  switch (target?.kind) {
    case 'sheet':
      return t('sheets.deleteTitle', { name: target.name });
    case 'table':
      return t('tableDef.deleteTitle', { name: target.name });
    case 'column':
      return t('columns.deleteTitle', { name: target.name });
    case 'row':
      return t('rows.deleteTitle', { name: target.name });
    case 'rule':
      return t('validationRules.deleteTitle', { code: target.code });
    default:
      return '';
  }
}

/** Verb of the confirm button — the same label as on the button in the row. */
function deleteVerb(target: DeleteTarget | null): string {
  switch (target?.kind) {
    case 'sheet':
      return t('sheets.delete');
    case 'table':
      return t('tableDef.delete');
    case 'column':
      return t('columns.delete');
    case 'row':
      return t('rows.delete');
    case 'rule':
      return t('validationRules.delete');
    default:
      return t('common.delete');
  }
}
