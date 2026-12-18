import { Suspense, lazy, useEffect, useState, type JSX } from 'react';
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

/**
 * Редактори, що відкриваються ЛИШЕ дією — за `import()`.
 *
 * ⛔ Причина не в тому, що #388 додав кілограм спільного коду. Маршрут мав
 * **нуль запасу**: 249.8 КБ зі стелі 250 (`D-132`). Будь-який приріст
 * спільного коду — `AsyncBoundary`, `notify`, `PageHeader`, байдуже чий —
 * ламав його наступного разу так само. Підняти межу означало б прибрати
 * термометр замість причини.
 *
 * ⚠ Що саме винесено і чому це чесно: кожен із цих редакторів монтується
 * лише всередині `<Modal>`, і кожна модалка вже стоїть за станом
 * (`sheetDraft !== null`, `periodRulesOpen` тощо). Тобто РАНІШЕ їх код
 * завантажували всі, хто відкривав сторінку, а показували — одиниці, що
 * натиснули кнопку. `import()` не міняє ні моменту монтування, ні поведінки —
 * лише момент завантаження байтів.
 *
 * ⚠ `fallback={null}` — свідомо. Рамку діалогу з заголовком малює сама
 * `Modal`, тобто дія користувача вже має видимий відгук; чанк приходить із
 * того самого походження за десятки мілісекунд. Копія вмісту в заглушці була
 * б гіршою за порожнечу: підміна заглушки справжньою формою перемонтовує
 * піддерево і скидає щойно введене.
 *
 * ⛔ Одна межа — ОДИН компонент, і межа існує лише поки діалог відкритий. Це
 * та сама форма, що вже працює в `ColumnEditor.tsx` (лінивий `StyleEditor`),
 * і навмисно НЕ та, що дала livelock у #295: там під однією межею стояла 91
 * лінива сітка (`SheetTables.tsx`).
 */
const ColumnEditor = lazy(async () => ({
  default: (await import('@/features/templates/ColumnEditor')).ColumnEditor,
}));

/**
 * Редактор поля шапки документа (рівень усього документа, не таблиці) — той
 * самий лінивий патерн, що `ColumnEditor` вище, і з тієї самої причини
 * (`D-132`, коментар над `ColumnEditor`): монтується лише всередині своєї
 * `<Modal>`, чанк вантажиться, коли форму справді відкрили.
 */
const HeaderFieldEditor = lazy(async () => ({
  default: (await import('@/features/templates/HeaderFieldEditor')).HeaderFieldEditor,
}));

const SheetEditor = lazy(async () => ({
  default: (await import('@/features/templates/SheetEditor')).SheetEditor,
}));

const TableEditor = lazy(async () => ({
  default: (await import('@/features/templates/TableEditor')).TableEditor,
}));

const RowEditor = lazy(async () => ({
  default: (await import('@/features/templates/RowEditor')).RowEditor,
}));

const FormulaEditor = lazy(async () => ({
  default: (await import('@/features/templates/FormulaEditor')).FormulaEditor,
}));

const ValidationRuleEditor = lazy(async () => ({
  default: (await import('@/features/templates/ValidationRuleEditor')).ValidationRuleEditor,
}));

// ⚠ Два експорти одного модуля — два `lazy`, але ОДИН чанк: обидва `import()`
// вказують на той самий шлях, і Rollup зводить їх до одного файла, а
// рантайм — до одного завантаження.
const PeriodAccessRuleEditor = lazy(async () => ({
  default: (await import('@/features/templates/PeriodAccessRuleEditor')).PeriodAccessRuleEditor,
}));

const PeriodAccessRuleManager = lazy(async () => ({
  default: (await import('@/features/templates/PeriodAccessRuleEditor')).PeriodAccessRuleManager,
}));

/**
 * Умовне форматування (`ФВ-2.7`) — лінивий чанк, як і решта редакторів
 * вище. Правила читаються й зберігаються на сервері (`If-Match`,
 * `conditionalFormatApi.ts`).
 */
const ConditionalFormatPanel = lazy(async () => ({
  default: (await import('@/features/templates/ConditionalFormatPanel')).ConditionalFormatPanel,
}));

const TemplateColumnUsage = lazy(async () => ({
  default: (await import('@/features/templates/ColumnUsage')).TemplateColumnUsage,
}));

/**
 * ⛔ `PresentationEditor` — єдиний із цих редакторів, що НЕ стоїть за
 * `{умова && …}`: він сам носить усередині `<Modal opened={column !== null}>`.
 * Тому гейт тут окремий — і він ОДНОСТОРОННІЙ (`presentationUsed`), а не
 * `editing !== null`. Різниця не косметична: гейт `editing !== null` знімав би
 * компонент із дерева в ту саму мить, коли діалог починає закриватися, тобто
 * вбивав би анімацію закриття й робив би `lazy` видимою зміною поведінки.
 * Односторонній прапорець дає рівно те, що було: доки не відкривали — у дереві
 * нічого (закрита `Modal` і так не рендерить ані рамки), відкрили один раз —
 * далі як раніше.
 */
/**
 * UI-36: робоча область таблиці (вкладки Columns / Rows / Formulas / Rules / Preview) —
 * лінивий чанк. Маршрут уже стоїть біля стелі `D-132` (250 КБ), а `Tabs` і
 * вкладки потрібні лише після того, як структура прийшла.
 */
const TableWorkspace = lazy(async () => ({
  default: (await import('@/features/templates/ctor/TableWorkspace')).TableWorkspace,
}));

const ColumnGroupsDialog = lazy(async () => ({
  default: (await import('@/features/templates/ColumnGroupsDialog')).ColumnGroupsDialog,
}));

const PresentationEditor = lazy(async () => ({
  default: (await import('@/features/templates/PresentationEditor')).PresentationEditor,
}));

/**
 * ✎ D-474: «Layout» версії — лінивий чанк, як і решта редакторів вище: `Select` тягне `Combobox`/`Popover`, а маршрут
 * стоїть біля стелі `D-132`. Показується лише коли структура вже приїхала, тож заглушка — `null`.
 */
const TemplateLayoutControl = lazy(async () => ({
  default: (await import('@/features/templates/TemplateLayoutControl')).TemplateLayoutControl,
}));

/**
 * Діалоги причини (публікація, виведення з обігу), підтвердження видалення і блок «версію не
 * опубліковано» — теж за `import()` (`D-132`: маршрут 244.9 КБ, тягнули `Textarea` з autosize, `List`,
 * `useRestoreFocus`). Кожен відкривається лише дією або відмовою сервера.
 *
 * ⚠ Ті самі правила, що для `PresentationEditor` вище: ці компоненти самі носять `<Modal opened>`, тож
 * гейт — ОДНОСТОРОННІЙ (`useEverOpened`): доки не відкривали, у дереві нічого (закрита `Modal` і так
 * нічого не малює); відкрили раз — компонент лишається, і закриття анімується, як доти. Фокус після
 * закриття повертає `useRestoreFocus` усередині обох модалок — він і зроблений для діалогів, що
 * монтуються вже відкритими; для «Withdraw from use» (пункт меню) — ще й хук сторінки, див. `deprecating`.
 *
 * ⛔ Матриця доступу лишилася статичною навмисно: вона покладається на власний `returnFocus` Mantine,
 * а той запам'ятовує елемент лише на зміні `opened` false → true — діалог, змонтований уже відкритим,
 * після закриття лишив би фокус на `BODY`.
 *
 * ⚠ Чанки вантажаться заздалегідь, щойно приїхала структура (`preloadDialogs`): кнопка публікації й
 * видалення — головні дії конструктора, і перше натискання не має чекати мережі.
 */
/*
 * ✎ G1 (картка integ-fx-ui-dialogs-fields): діалоги дизайнера — в оболонці `FormModal` (Enter, «Discard?», липкий
 * футер, стала висота). ⚠ Лінивим чанком, як `ReasonModal`/`ConfirmModal` нижче: маршрут на межі бюджету D-132
 * (250 КБ gzip), а закрита модалка нічого не малює — чанк приходить, доки людина дивиться на сторінку.
 */
const loadFormModal = () => import('@/shared/ui/FormModal');
const LazyFormModal = lazy(async () => ({ default: (await loadFormModal()).FormModal }));
const LazyDialogFooter = lazy(async () => ({ default: (await loadFormModal()).DialogFooter }));

function FormModal(props: FormModalProps): JSX.Element {
  return (
    <Suspense fallback={null}>
      <LazyFormModal {...props} />
    </Suspense>
  );
}

// Вікна формул — тим самим лінивим чанком оболонки (ResizableModal бере Enter/«Discard?» з FormModal).
const LazyResizableModal = lazy(async () => ({ default: (await import('@/shared/ui/ResizableModal')).ResizableModal }));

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

const ReasonModal = lazy(async () => ({ default: (await loadReasonModal()).ReasonModal }));

const ConfirmModal = lazy(async () => ({ default: (await loadConfirmModal()).ConfirmModal }));

const TemplateVersionImpactNote = lazy(async () => ({
  default: (await import('@/features/reportDatasets/TemplateVersionImpactNote')).TemplateVersionImpactNote,
}));
const PublishProblemsAlert = lazy(async () => ({
  default: (await import('@/features/templates/PublishProblems')).PublishProblemsAlert,
}));

/**
 * ✎ R3 F2: «Rows excluded when» — лінивий чанк (`D-132`: `MultiSelect` виводив маршрут за стелю, 257.4 КБ). Видно одразу у
 * вкладці колонок, тож чанк вантажиться заздалегідь разом із діалогами, а заглушка тримає висоту панелі (без стрибка).
 */
const loadRowExclusionEditor = () => import('@/features/templates/ctor/RowExclusionEditor');

const RowExclusionEditor = lazy(async () => ({ default: (await loadRowExclusionEditor()).RowExclusionEditor }));

/** Передзавантаження чанків діалогів; невдача мовчить — `lazy` при відкритті спробує сам. */
function preloadDialogs(): void {
  void loadReasonModal().catch(() => undefined);
  void loadConfirmModal().catch(() => undefined);
  void loadRowExclusionEditor().catch(() => undefined);
}

/**
 * «Цей діалог уже відкривали»: `true` з першого відкриття і назавжди (односторонній гейт ледачого
 * діалогу — див. коментар над `ReasonModal`). Той самий прийом, що `everOpened` у
 * `BusinessKeyChangeAction.tsx`.
 */
function useEverOpened(opened: boolean): boolean {
  const [ever, setEver] = useState(false);
  if (opened && !ever) setEver(true);

  return opened || ever;
}

/** Стан форми «правка правила доступу за id». */

/**
 * Що саме чекає підтвердження видалення (R-06/X-01, четвертий раунд UX).
 *
 * ⛔ Доти аркуш, таблиця, колонка, рядок і правило валідації видалялися ОДНИМ
 * натисканням, без жодного питання, — а кнопка «Remove» стоїть поруч з
 * «Edit», за піксель від звичайної дії. Одне підтвердження на сторінку, а не
 * по одному на рядок: відкритим буває лише одне.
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
 * Редактор структури версії.
 *
 * ⛔ Чернетки діалогів — НЕ стан цієї сторінки (`LocalDraft`): тут лише
 * «що відкрито і з чого почати». Інакше кожне натискання клавіші в діалозі
 * перерендерювало б усе дерево структури — на версії з 91 таблицею це
 * секунди на символ (замір 2026-09-23).
 *
 * ⛔ Опублікована версія структурно незмінна — це тримає тригер у базі, а не
 * лише інтерфейс. Кнопка публікації ховається не «щоб не заплутати», а тому
 * що сервер однаково відхилить: показана й непрацездатна кнопка гірша за
 * відсутню.
 *
 * ⛔ Шапка (`PageHeader`) рендериться ЗАВЖДИ, включно з версією без жодного
 * аркуша: до цього вона стояла всередині `AsyncBoundary`, і порожня версія
 * лишалася без жодної кнопки взагалі — глухий кут (`S-03`). `AsyncBoundary`
 * тепер стосується лише переліку аркушів і таблиць нижче.
 */
export function TemplateVersionPage(): JSX.Element {
  const { versionId } = useParams();

  // ⚠ `key={versionId}`: перехід на іншу версію (клон, посилання, «Назад») — це ІНША сторінка, а не та сама з новим
  // `id`. Без ключа локальний стан (проблеми публікації `publishProblems`, відкриті діалоги, чернетки,
  // `manageSeed`) переживав перехід і показував відмову ПОПЕРЕДНЬОЇ версії над наступною.
  return <TemplateVersionEditor key={versionId} />;
}

function TemplateVersionEditor(): JSX.Element {
  const { id: templateId, versionId } = useParams();
  const id = Number(versionId);
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const session = useSession();

  /*
   * UI-36: вибраний вузол дерева й вкладка — в адресі (`?node=`, `?tab=`), як у макеті.
   * ⚠ `replace`: перемикання вузлів не засмічує історію так, що «Назад» веде по
   * кожній відкритій таблиці, — але посилання на таблицю відкривається на ній.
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

  // ⚠ На ≤ 900 px дерево — шар поверх робочої області (KIT §4), закритий за замовчуванням.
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

  // «Saved HH:MM» (`VersionStateLine`): час останнього успішного запису в цьому сеансі.
  const [savedAt, setSavedAt] = useState<Date | null>(null);
  const saved = (text: string): void => {
    setSavedAt(new Date());
    showDone(text);
  };

  /*
   * ⛔ L9-23: перелік версій живе під ДВОМА ключами — `versionsOf(id)` (ця сторінка, картка,
   * `ExpressionsPage`…) і пакетний `versionsBatch(ids)` переліку `/admin/templates`
   * (`queryKeys.ts`: навмисно не префікс одне одного). Публікація, клон і виведення з обігу
   * змінюють обидва; без пакетного повернення на перелік протягом `staleTime` (30 с) показувало
   * старий статус, а «New version» клонувала зі старої «останньої» версії.
   */
  const invalidateVersionLists = (): Promise<unknown> =>
    Promise.all([
      queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsOf() }),
      queryClient.invalidateQueries({ queryKey: queryKeys.templates.allVersionsBatch() }),
    ]);

  const [cloning, setCloning] = useState(false);
  const [publishing, setPublishing] = useState(false);
  const [publishProblems, setPublishProblems] = useState<DiagnosticInfo[]>([]);
  const [deprecating, setDeprecating] = useState(false);
  const [discarding, setDiscarding] = useState(false);
  const [editing, setEditing] = useState<TemplateColumnDto | null>(null);

  // ⚠ «Презентаційний редактор уже відкривали». Назад у `false` не вертається
  // навмисно — див. коментар біля `PresentationEditor` вище.
  const [presentationUsed, setPresentationUsed] = useState(false);
  const [sheetDraft, setSheetDraft] = useState<SheetDraft | null>(null);
  const [formulaDraft, setFormulaDraft] = useState<FormulaDraft | null>(null);

  // ⚠ Чернетка таблиці несе код аркуша окремо від самого `TableDraft`
  // (W5.1): таблиця адресується ДВОМА кодами (`sheets/{sheetCode}/tables/{code}`),
  // а форма керує лише другим — код аркуша задає контекст, у якому її
  // відкрили, і сам не редагується.
  const [tableDraft, setTableDraft] = useState<{ sheetCode: string; draft: TableDraft } | null>(
    null,
  );

  // ⚠ Чернетки колонки й рядка несуть `tableId`: на відміну від аркуша, вони
  // адресуються не лише кодом, а й таблицею-власником (`W5.2`).
  // ⛔ X-02: правка НАЯВНОЇ колонки несе лише адресу (`draft: null`) — форма
  // чекає повну відповідь `GET …/columns/{code}` (`ExistingColumn`), а не
  // стартує з бідного опису структури, як доти.
  const [columnEdit, setColumnEdit] = useState<
    { tableId: number; code: string; draft: ColumnDraft | null } | null
  >(null);
  const [pendingDelete, setPendingDelete] = useState<DeleteTarget | null>(null);
  const [rowEdit, setRowEdit] = useState<{ tableId: number; draft: RowDraft } | null>(null);

  // ⚠ Поле шапки документа (рівень усього документа, не таблиці) не
  // адресується `tableId` — на відміну від чернеток колонки й рядка вище.
  const [headerFieldEdit, setHeaderFieldEdit] = useState<HeaderFieldDraft | null>(null);

  // ФВ-8.14: id колонки, для якої зараз відкрито «де використовується».
  // ⛔ Кнопка показується для КОЖНОЇ колонки завжди, незалежно від того, чи є
  // в неї використання (`total: 0` теж чинний, а не привід ховати афордансу).
  const [columnUsageFor, setColumnUsageFor] = useState<number | null>(null);

  // ⛔ Кеш повних відповідей ЦЬОГО сеансу, ключ — `tableId:код`. Структура
  // версії (`GET …/structure`) віддає рядок бідніше, ніж його приймає й
  // повертає `PUT` (`Q-012`, докладніше в `row.ts`): без цього кешу повторне
  // відкриття форми правки губило б переклади підпису рядка. Колонці такий
  // кеш більше не потрібен — її форма читає `GET …/columns/{code}` (X-02).
  const [savedRows, setSavedRows] = useState<Record<string, RowDefDto>>({});

  // ⚠ Правило валідації (W5.4) адресується ТАБЛИЦЕЮ: чернетка тримається
  // разом із таблицею, для якої відкрили форму — той самий tableId їде і в
  // PUT, і в DELETE.
  const [validationRuleTable, setValidationRuleTable] = useState<number | null>(null);

  // ФВ-2.7: таблиця, для якої відкрито умовне форматування.
  const [conditionalFormatTable, setConditionalFormatTable] = useState<TemplateTable | null>(null);
  const [groupsTable, setGroupsTable] = useState<TemplateTable | null>(null);

  // ⛔ Правила доступу до періоду (`ФВ-2.15`) не мають коду — форма
  // створення і форма правки наявного за `id` навмисно окремі, за тією самою
  // причиною, що описана в `PeriodAccessRuleEditor.tsx`. Самі чернетки живуть
  // у діалозі (`LocalDraft`); тут — лише ключі, якими сторінка підставляє
  // нове початкове значення.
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

  // ⚠ Структура приїхала — сторінка робоча: підтягнути чанки діалогів публікації й видалення
  // (коментар над `ReasonModal`).
  const structureLoaded = structure.data !== undefined;
  useEffect(() => {
    if (structureLoaded) preloadDialogs();
  }, [structureLoaded]);

  const publishMounted = useEverOpened(publishing);
  const deprecateMounted = useEverOpened(deprecating);
  const discardMounted = useEverOpened(discarding);
  const confirmMounted = useEverOpened(pendingDelete !== null);

  // ⛔ WCAG 2.4.3: відкривача «Withdraw from use» запам'ятовує сторінка — вона змонтована й бачить перехід на коміті
  // кліку. `useRestoreFocus` усередині `ReasonModal` читає фокус лише тоді, коли приїхав чанк, а пункт «More» →
  // «Withdraw from use», що за цей час згас разом із меню, там уже не знайти: фокус після закриття падав на `BODY`.
  // Коли чанк уже є, обидва повертають на ту саму кнопку «More». «Publish» і видалення відкривають кнопки, що лишаються
  // у фокусі, поки чанк їде, — їм досить хука модалки (`TemplateVersionPage.lazyDialogFocus.test.tsx`).
  useRestoreFocus(deprecating);

  const node: CtorNode =
    structure.data === undefined ? { kind: 'root' } : parseNode(search.get('node'), structure.data);

  /**
   * Поля шапки документа версії (рівень усього документа, не таблиці) —
   * окремий ендпоінт від `…/structure` (контракт серверної сесії): відповідь
   * несе повний `HeaderFieldDefDto` без бідної структури-проти-PUT, яку
   * компенсує `savedColumns` для колонок (`headerField.ts`).
   */
  const headerFields = useQuery({
    queryKey: queryKeys.templates.headerFieldsOf(id),
    queryFn: () => getHeaderFields(id),
  });

  /**
   * Публікація версії. Право `Template.Publish`.
   *
   * ⛔ Причина обов'язкова — той самий патерн, що й публікація методології
   * (`MethodologiesPage.tsx`, ФВ-14.7) і сусідня кнопка «вивести з обігу»
   * нижче: до цього поля не було взагалі, і журнал публікацій ніс літерал
   * `"Publish"` — рядок, що ВИГЛЯДАЄ як причина, але однаковий для кожного
   * виклику. За рік «Publish» у журналі не відповідає на питання «чому саме
   * цю версію ввели в обіг».
   */
  const publish = useMutation({
    mutationFn: (reason: string) =>
      apiFetch(`/api/v1/template-versions/${id}/publish`, {
        method: 'POST',
        body: JSON.stringify({ reason } satisfies PublishVersionRequest),
      }),
    onSuccess: async () => {
      // ⛔ X-33: стан версії (а з ним «Publish» / «Withdraw from use») сторінка
      // читає з ПЕРЕЛІКУ версій шаблону — без його інвалідації після публікації
      // лишалася кнопка «Publish», а «Withdraw» з'являлася лише після reload.
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) }),
        invalidateVersionLists(),
      ]);
      setPublishing(false);
      setPublishProblems([]);
      saved(t('version.published'));
    },

    // ⚠ Публікація падає з переліком проблем структури: показуємо саме його,
    // а не «не вдалося опублікувати». A2-01: перелік — блок на сторінці (код і
    // причина кожної проблеми); тост із першим реченням («… at position 0»)
    // лишається лише для відмов без переліку.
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
   * Клон версії (`ФВ-2.8`).
   *
   * ⛔ Єдиний спосіб внести СТРУКТУРНУ зміну в опубліковану версію: вона
   * заморожена тригером у базі, і кнопки «розморозити» не існує навмисно.
   * До аудиту клону не було в інтерфейсі зовсім (`A7-39`), тобто після першої
   * ж публікації шаблон ставав незмінним назавжди.
   *
   * ⚠ `Code` і `RowKey` зберігаються при клонуванні — інакше формули клону
   * посилалися б у порожнечу.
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

      // Одразу відкриваємо клон: інакше користувач лишається на замороженій
      // версії й шукає нову в переліку.
      await navigate(`/admin/templates/${templateId ?? ''}/versions/${result.versionId}`);
    },
    onError: showApiError,
  });

  // ⚠ `ФВ-14.26`: спінер на кнопці — лише після 100 мс дії, не з першого кадру.
  const cloneLoading = usePendingLoading(clone.isPending);

  /**
   * Виведення версії з обігу (`ФВ-7.8`).
   *
   * ⛔ Це відкат БЕЗ видалення: на версію посилаються проєкти, подані
   * форми, зрізи звітності й аудит. Стан `Deprecated` існував від Етапу 1
   * і був недосяжний — перевести версію в нього не міг ніхто, тобто
   * єдиним «відкатом» лишалося видалення.
   *
   * ⚠ Проєкти, прив'язані до цієї версії, працюють далі: інакше відкат
   * зупинив би заповнення форм посеред періоду (`ФВ-1.2`).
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
   * Відкинути незавершену чернетку (`DELETE /template-versions/{id}`). Право `Template.Publish`.
   *
   * ⛔ Лише `Draft`; сервер відмовляє `409`, якщо на чернетку посилаються проєкт, документ чи клон,
   * і перелік використань іде в текст відмови. Після видалення сторінки версії вже немає —
   * повертаємося на картку шаблону.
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
   * Запис аркуша (`ФВ-2.1`) — перший вертикальний зріз авторства структури
   * шаблону через API.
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

  /** Видалення аркуша — м'яко, `ФВ-7.6`. */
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
   * Запис таблиці (`W5.1`) — другий вертикальний зріз авторства структури
   * шаблону через API, той самий патерн, що й аркуш вище.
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

  /** Видалення таблиці — м'яко, `ФВ-7.6`. */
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
   * Запис колонки (`W5.2`) — третій вертикальний зріз авторства структури
   * шаблону через API, за зразком запису аркуша й таблиці вище.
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
   * Перестановка колонок (`ФВ-2.6`): перетягування або кнопки «вище/нижче».
   * Порядок — презентаційне поле, тож запис законний і в опублікованій версії
   * (`ФВ-7.2`) і йде тим самим `PATCH …/presentation`, що «Оформлення».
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

  /** Перестановка рядків фіксованої таблиці (AN-15): `RowDef.Ordinal` тим самим `PATCH …/presentation`. */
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

  /** Видалення колонки — м'яко, `ФВ-7.6`. */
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
   * Запис поля шапки документа — той самий draft→publish контракт, що
   * колонка (`W5.2`), рівень усього документа. DELETE не існує (свідоме
   * рішення серверної сесії, `docs/build/02-contracts.md` §9) — тому, на
   * відміну від колонки, для полів шапки нижче немає мутації видалення.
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
   * Запис рядка (`W5.2`) — четвертий вертикальний зріз авторства структури
   * шаблону через API.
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

  /** Видалення рядка — м'яко, `ФВ-7.6`. */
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
   * Запис формули колонки чи рядка (`W5.3`) — наступний зріз авторства
   * структури шаблону через API, за зразком аркуша вище.
   *
   * ⚠ Структура версії (`GET …/structure`) поки не показує наявних формул —
   * той самий рід пропуску, що й `SheetDto.tables` у W5.0 («заводить наступний
   * зріз»): додати `Formulas` до `TableDto` означало б правити
   * `TemplateStructureDto.cs`/`GetTemplateStructureHandler.cs`, а вони поза
   * межами цього зрізу (SCOPE). Тому кнопка нижче завжди відкриває ПОРОЖНЮ
   * форму: побачити наявний текст формули, не пам'ятаючи його, поки не можна —
   * записати новий (що замінить старий) можна.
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
   * Запис правила валідації таблиці (W5.4, продовження `ФВ-2.1` на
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

  /** Видалення правила валідації — фізичне (на відміну від аркуша). */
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
   * Заводить нове правило доступу до періоду (`ФВ-2.15`).
   *
   * ⛔ `POST`, а не `PUT` за кодом: `PeriodAccessRuleDef` не має природного
   * коду (`periodAccessRule.ts`).
   */
  const createPeriodRuleMutation = useMutation({
    mutationFn: (draft: CreatePeriodAccessRuleDraft) => createPeriodAccessRule(id, draft),
    onSuccess: async (created) => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.templates.version(id) });
      setPeriodCreateKey((n) => n + 1);

      // ⚠ Щойно створене правило одразу підставляється у форму «правка за
      // id» нижче: інакше побачений на екрані id довелося б передруковувати
      // руками, щоб одразу ж його відредагувати чи прибрати.
      setManageSeed((seed) => ({
        key: seed.key + 1,
        value: { ruleId: created.id, draft: updatePeriodAccessRuleDraftOf(created) },
      }));
      saved(t('periodRules.added'));
    },
    onError: showApiError,
  });

  /** Змінює прив'язку й поведінку наявного правила доступу до періоду. */
  const savePeriodRuleMutation = useMutation({
    mutationFn: ({ ruleId, draft }: { ruleId: number; draft: UpdatePeriodAccessRuleDraft }) =>
      savePeriodAccessRule(id, ruleId, draft),
    onSuccess: async () => {
      saved(t('periodRules.saved'));
    },
    onError: showApiError,
  });

  /** Прибирає правило доступу до періоду (фізично). */
  const deletePeriodRuleMutation = useMutation({
    mutationFn: (ruleId: number) => deletePeriodAccessRule(id, ruleId),
    onSuccess: async () => {
      setManageSeed((seed) => ({ key: seed.key + 1, value: emptyManageSeed(id) }));
      saved(t('periodRules.deleted'));
    },
    onError: showApiError,
  });
  // ⛔ UI-аудит, lane 7: `editable` тут БУВ зашитий у `true` — коментар-
  // попередник пояснював це тим, що `TemplateStructureDto` не несе статусу
  // версії, а перелік версій живе на ІНШІЙ сторінці. Наслідок — «Publish» і
  // «Withdraw from use» лишалися повністю активними НАЗАВЖДИ, включно з уже
  // опублікованою чи виведеною з обігу версією, хоча сервер (`ECR-TMPL-0409`)
  // однаково відхилив би обидві дії поза їхнім єдиним допустимим станом
  // (`TemplateVersion.cs`: `Publish` вимагає `Draft`, `Deprecate` — саме
  // `Published`, ніколи не `Draft`). Перелік версій — той самий ендпоінт,
  // що вже working на `ExpressionsPage`/`TemplateVersionsPage` — дає статус
  // без потреби розширювати контракт `TemplateStructureDto` заради одного
  // поля.
  // ⚠ `ФВ-14.26`: спінер видалення в рядку — лише після 100 мс дії, не з першого кадру
  // (UI-36 переніс ці кнопки в `features/templates/ctor/*`; затримка — тут, де мутації).
  const deleteTableLoading = usePendingLoading(deleteTableMutation.isPending);
  const deleteColumnLoading = usePendingLoading(deleteColumnMutation.isPending);
  const deleteRowLoading = usePendingLoading(deleteRowMutation.isPending);
  const deleteRuleLoading = usePendingLoading(deleteValidationRuleMutation.isPending);

  const templateIdNumber = Number(templateId);

  // ⛔ PSS-19c: усі версії шаблону (`templateVersionsQuery`): 101-ша версія інакше не мала б стану на цій сторінці.
  // ⚠ Опис запиту — ледачим `import()` із делегуванням (рецензія L10, M3): маршрут стоїть на 249,6 КБ при межі
  // 250 (`D-132`), і навіть окремий крихітний чанк `templateQueries` у статичному графі виводив його за межу. Ключ
  // той самий, читання — те саме (`templateVersionsQuery`), сторож `templateQueries.guard.test.ts` це перевіряє.
  const versionsList = useQuery({
    queryKey: queryKeys.templates.versionsOf(templateIdNumber),
    queryFn: async (context) =>
      (await import('@/features/templates/templateQueries')).templateVersionsQuery(templateIdNumber).queryFn(context),
    enabled: Number.isFinite(templateIdNumber),
  });

  const versionSummary = versionsList.data?.items.find((v) => v.id === id);
  const versionStatus = versionSummary?.status;

  /*
   * ⛔ X-15: ролі правила доступу до періоду вибираються зі списку, а не
   * вводяться ідентифікатором. Перелік ролей — право `Security.ManageRoles`;
   * без нього (чи при відмові) форма лишає числове поле (`roles: null`).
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

  // ⛔ Форма аркуша, на відміну від кнопки публікації вище, ХОВАЄТЬСЯ на
  // опублікованій версії: `isEditable` рахує СЕРВЕР (той самий прапорець,
  // що й `TableRelationsDto.isEditable` на сторінці зв'язків) — інакше
  // показана форма означала б обіцянку, яку `ECR-TMPL-0409` однаково не
  // виконає.
  const canEditSheets = can(session.data, 'Template.Edit') && (structure.data?.isEditable ?? false);

  // Коди колонок усієї версії — для умовного форматування (L9-22); `undefined`, поки структура не приїхала.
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
        // ⛔ X-17: тут стояв ІДЕНТИФІКАТОР версії («Template version 10»), а не її
        // номер — людина шукала версію «10», якої в шаблоні немає.
        title={
          versionSummary === undefined
            ? t('version.title')
            : t('version.titleOf', { version: versionSummary.version })
        }
        actions={
          /* ✎ b4b, макет `screens-templates.js` (шапка версії: Compare · More · Publish)
              і KIT §1.2: одна головна дія, ≤ 2 другорядні, решта — у меню «More».
              Було шість кнопок поспіль. Права й умови показу кожної дії — ті самі,
              що й до переходу в меню (коментарі до кожної — у `VersionMoreItems`). */
          <Group gap="xs">
            {/* ⚠ Порівняння версій доступне за правом ПЕРЕГЛЯДУ: питання
                «що зміниться» законне й для того, хто нічого не править —
                саме з нього починається рішення про міграцію. */}
            {can(session.data, 'Template.View') && (
              <VersionDiffButton templateVersionId={id} versions={versionsList.data?.items} />
            )}

            <VersionMoreMenu
              items={[
                // ⛔ Матриця доступу (`ФВ-2.18`) — право ПЕРЕГЛЯДУ.
                can(session.data, 'Template.View')
                  ? { key: 'matrix', label: t('version.accessMatrix'), onClick: () => setAccessMatrixOpen(true) }
                  : null,
                // ⛔ Правила доступу до періоду (`ФВ-2.15`) — поруч із матрицею.
                canEditSheets
                  ? { key: 'period-rules', label: t('periodRules.title'), onClick: () => setPeriodRulesOpen(true) }
                  : null,
                // ⛔ Зв'язки таблиць (`ФВ-2.12`, `ФВ-2.13`) — окрема сторінка.
                can(session.data, 'Template.View')
                  ? {
                      key: 'relations',
                      label: t('version.relations'),
                      onClick: () =>
                        void navigate(`/admin/templates/${templateId ?? ''}/versions/${String(id)}/relations`),
                    }
                  : null,
                // ⛔ Клон — єдиний спосіб змінити структуру після публікації (`ФВ-7.1`).
                can(session.data, 'Template.Edit')
                  ? { key: 'clone', label: t('version.clone'), onClick: () => setCloning(true) }
                  : null,
                // ⚠ Вивести з обігу — лише опубліковану версію, право публікації.
                canWithdraw && can(session.data, 'Template.Publish')
                  ? { key: 'deprecate', label: t('version.deprecate'), onClick: () => setDeprecating(true), danger: true }
                  : null,
                // ⚠ Відкинути — лише чернетку, право публікації: дія незворотна.
                canPublish && can(session.data, 'Template.Publish')
                  ? { key: 'discard', label: t('version.discard'), onClick: () => setDiscarding(true), danger: true }
                  : null,
              ]}
            />

            {canPublish && can(session.data, 'Template.Publish') && (
              // B-11: версію без аркушів публікувати нічого — кнопка вимкнена з поясненням (поки структура не приїхала — активна).
              // ⚠ Пояснення — `title` обгортки, а не `Tooltip`: маршрут стоїть на межі 250 КБ (D-132), `Tooltip` виводив його за неї.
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

      {/* ✎ D-474: розкладка версії. Чернетка з правом `Template.Edit` (`canEditSheets`: право + `isEditable` сервера) —
          список; інакше — значок лише для читання. Сервер без поля `layout` — нічого не показуємо. */}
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
       * ⛔ Аудит-пас 8, lane7, п.11: опублікована версія коректно не дає
       * редагувати структуру, але ЄДИНЕ пояснення до фіксу жило ВСЕРЕДИНІ
       * діалогу клонування (`version.cloneHint`), який треба здогадатися
       * відкрити. Мітка `· Fixed` біля таблиці (`tableDef.rowModeFixed`) —
       * про ІНШЕ (спосіб формування рядків, не стан заморозки) і оманливо
       * виглядає як пояснення. Банер тут — НА самій сторінці, а не лише в
       * діалозі клонування, показується за тим самим прапорцем, що вже
       * ховає форму аркуша (`canEditSheets` вище читає той самий
       * `structure.data?.isEditable`).
       */}
      {/*
        ⛔ Директива D15 §0, правило L10: стан версії рахується як
        `versionsList.data?.items.find(…)?.status`, тож при відмові
        `GET /templates/{id}/versions` він `undefined` — рівно те саме
        значення, що й «версії немає в переліку». Обидві кнопки нижче
        (`canPublish`, `canWithdraw`) через це ЗНИКАЛИ, і адміністратор із
        правом `Template.Publish` читав це як «версію вже опубліковано» або
        «права немає» — і йшов шукати іншу версію чи іншу людину.

        ⚠ Самі кнопки лишаються схованими: коли стан невідомий, дія має
        деградувати в бік ЗАБОРОНИ (той самий висновок, що в `PeriodsPage`,
        #452). Нове тут — видима причина замість мовчання.

        ⚠ Банер лише тому, хто має право публікувати: решта цих кнопок не
        бачить ніколи, і повідомлення про перелік, яким вони не
        користуються, було б шумом.
      */}
      {publishProblems.length > 0 && (
        <Suspense fallback={null}>
          <PublishProblemsAlert problems={publishProblems} onClose={() => setPublishProblems([])} />
        </Suspense>
      )}

      {can(session.data, 'Template.Publish') && versionsList.error !== null && (
        <ErrorAlert error={versionsList.error} onRetry={() => void versionsList.refetch()} />
      )}

      {/* UI-36: банер — з дією «Clone to new draft» прямо в ньому (макет `tv-frozen`), а не
          лише пояснення, куди йти по кнопку в шапці. */}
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
       * ⚠ Поля шапки документа живуть в огляді версії (корінь дерева). Версія без
       * аркушів дерева не має — тоді вони стоять тут, над порожнім станом, інакше
       * до них не було б входу взагалі.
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
       * ⚠ Версія без аркушів — окремий стан: опублікувати таку не можна, і
       * дізнатися про це з відмови публікації гірше, ніж побачити на екрані.
       * `emptyAction` дає ЗІ ВХОДУ вихід із цього стану: кнопка «додати
       * аркуш» показана й тут — інакше порожня версія лишалася б глухим
       * кутом (`S-03`), бо самого переліку немає, чого показувати.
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
                      // ⛔ Лише натиснута кнопка: доти `loading` крутився на кнопках УСІХ аркушів.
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
                        {/* B-12: правило «Rows excluded when» читає колонки-довідники — над порожнім списком колонок його немає. */}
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
            {/* Наслідки для звітних наборів: лише показ, публікації не блокує (PLAN.md звітних наборів, 6.2). */}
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
       * ⛔ Правило валідації (W5.4). Форма PUT-за-кодом стоїть поруч із
       * компактним видаленням за тим самим кодом: список наявних правил
       * структура версії не несе (він живе лише в кешованому знімку, який
       * читає рушій валідації, а не GET-відповідь), тому редагування — це
       * ввести код і перезаписати, а не обрати рядок зі списку.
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
              // L9-22: коди ВСІХ колонок версії — правила зниклих колонок («сироти») не вертаються в PUT.
              versionColumnCodes={versionColumnCodes}
              columns={conditionalFormatTable.columns.map((column) => ({
                code: column.code,
                label: localized(column.headerL10n) || column.code,
              }))}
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
            {/* UI-36: наявні правила (X-15: перелік із видаленням) — у вкладці
                «Validation rules» робочої області; тут лише форма нового правила. */}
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
       * ⛔ Правила доступу до періоду (`ФВ-2.15`, W5.4). Дві форми в одному
       * вікні — заведення нового (`POST`) і правка/видалення наявного за
       * `id` (`PUT`/`DELETE`) — з тієї самої причини, що описана в
       * `PeriodAccessRuleEditor.tsx`: сутність не має коду, і адресувати
       * наявний рядок можна лише тим, що вже показав сервер.
       */}
      <FormModal
        opened={periodRulesOpen}
        onClose={() => setPeriodRulesOpen(false)}
        title={t('periodRules.title')}
        size="lg"
      >
        {/* ⚠ Одна межа на обидві форми, а не дві: вони живуть в одному модулі,
            тобто в одному чанку — друга межа дала б другий порожній кадр без
            жодної користі. */}
        {/* ⚠ Обидві чернетки — локальні (`LocalDraft`), як і решта діалогів:
            сторінка лише підставляє нове початкове значення через `key`
            (щойно створене правило, скидання після видалення). Недозбережене
            введення при закритті вікна тепер не зберігається — як у кожному
            іншому діалозі цієї сторінки. */}
        <Suspense fallback={null}>
        <Stack gap="lg">
          {/* ⛔ R-21: обидві `LocalDraft` — сиблінги з числовим `key` від нуля,
              тобто ОДНАКОВИМ ключем «0» (React: «Encountered two children with
              the same key»). Префікс розводить їх. */}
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
                  // ⛔ B149 (KIT §6.9): вікно правил змонтоване завжди — закритий `Modal` ще ~200 мс у DOM із формою.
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

/** Заголовок підтвердження — з назвою об'єкта (`ConfirmModal`, правило `L6`). */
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

/** Дієслово кнопки підтвердження — той самий підпис, що на кнопці в рядку. */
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
