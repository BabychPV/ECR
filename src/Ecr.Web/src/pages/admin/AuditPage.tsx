import { lazy, Suspense, useEffect, useMemo, useRef, useState, type JSX } from 'react';
import {
  Badge,
  Button,
  Checkbox,
  Group,
  SegmentedControl,
  Select,
  Skeleton,
  Text,
  TextInput,
} from '@mantine/core';
import type { CellChangePage } from '@/api/types';
import { parseAuthorParam, useAuthorKeys, useAuthorOptions } from '@/features/audit/authorOptions';
import { columnOptions, useChangedColumns, useDocumentOptions, type FilterOption } from '@/features/audit/filterOptions';
import { CellChangesTable, originLabel } from '@/features/audit/CellChangesTable';
import { AuditExportButton } from '@/features/audit/AuditExportButton';
import { useAuditSort } from '@/features/audit/auditSort';
import {
  archiveWindow,
  cellChangeOrigins,
  cellChangesQuery,
  fetchCellsExport,
  isSingleCell,
} from '@/features/audit/api';
import { useCellChangePages } from '@/features/audit/journalPages';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages } from '@/features/common/infiniteList/mergePages';
import { FilterHints, FilterInline, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { useFieldDraft } from '@/shared/ui/useFieldDraft';
import { useUrlNumber, useUrlParamsSetter, useUrlState } from '@/shared/ui/useUrlState';
import { t } from '@/shared/i18n';
import { todayDateOnly } from '@/shared/format';

export { auditValueText } from '@/features/audit/CellChangesTable';

/** A1-02: поле дати — за `import()` (`D-132`), той самий прийом, що `DocumentHeaderPanel`. */
const DateOnlyInput = lazy(async () => ({
  default: (await import('@/shared/dates/DateInputWithStyles')).DateOnlyInput,
}));

/*
 * Вкладки «Structure» і «Security» — лінивими чанками (D-132, бюджет маршруту `AuditPage`): відкриваються кліком по
 * перемикачу (чи адресою `?view=`), а журнал комірок, з яким сторінка відкривається, їх не потребує.
 *
 * ⚠ «Export» і журнал структурних змін — під ОДНІЄЮ межею `Suspense`: React показує їх разом, коли приїхали обидва
 * чанки, тож кнопка не з'являється над порожнім місцем і не зсуває журнал, що приїде слідом.
 *
 * ⚠ Чанки передзавантажуються, щойно прийшов журнал комірок (`preloadAuditTabs`) — перемикання вкладки не чекає мережі.
 */
const loadStructureChangesPanel = () => import('@/features/audit/StructureChangesPanel');
const loadStructureExportButton = () => import('@/features/audit/StructureExportButton');
const loadSecurityEventsPanel = () => import('@/features/audit/SecurityEventsPanel');

const StructureChangesPanel = lazy(async () => ({
  default: (await loadStructureChangesPanel()).StructureChangesPanel,
}));
const StructureExportButton = lazy(async () => ({
  default: (await loadStructureExportButton()).StructureExportButton,
}));
const SecurityEventsPanel = lazy(async () => ({
  default: (await loadSecurityEventsPanel()).SecurityEventsPanel,
}));
const loadWorkflowEventsPanel = () => import('@/features/audit/WorkflowEventsPanel');
const WorkflowEventsPanel = lazy(async () => ({
  default: (await loadWorkflowEventsPanel()).WorkflowEventsPanel,
}));

/** Чанки вкладок «Structure»/«Security» — заздалегідь, щоб перемикач не чекав мережі. */
function preloadAuditTabs(): void {
  void loadStructureChangesPanel().catch(() => undefined);
  void loadStructureExportButton().catch(() => undefined);
  void loadSecurityEventsPanel().catch(() => undefined);
  void loadWorkflowEventsPanel().catch(() => undefined);
}

/**
 * Журнал змін комірок (`ФВ-6.13`).
 *
 * ⛔ Екрана не було: право `Security.ViewAudit` видавалося ролям, ендпоінт
 * працював — а подивитися журнал через інтерфейс було неможливо. Тобто
 * відповідь на питання «хто змінив це число» існувала і була недосяжна, а це
 * головне питання, заради якого аудит взагалі ведуть.
 *
 * ⛔ Вікно часу **обов'язкове**. Таблиця партиційована за `ChangedAt`, і запит
 * без вікна пішов би по всіх партиціях — на журналі за роки це не «повільно»,
 * а «сервер зайнятий». Тому поля дат заповнені за замовчуванням останнім
 * тижнем, а не порожні.
 *
 * ⚠ Журнал **тільки читається**: ані правки, ані видалення тут немає і не
 * буде. Журнал, який можна відредагувати, не є доказом.
 *
 * ⛔ `BE-03`: фільтри `author`/`origin`/`lateOnly` і адреса комірки
 * (`rowKey` + `columnDefId`). До цього журнал умів лише «документ за вікном»,
 * тобто на питання «хто змінив ЦЕ число» доводилося гортати тисячі рядків —
 * а це і є головне питання, заради якого аудит ведуть.
 *
 * ⚠ Документ + рядок + колонка разом — це історія ОДНІЄЇ комірки, і сервер
 * приймає її за іншим правом (`Document.View` замість `Security.ViewAudit`) і
 * з ширшим вікном (13 місяців замість 92 днів, `D15-16`). Той самий екран, те
 * саме читання — інша межа доступу, і вона виражена САМИМ фільтром, а не
 * окремим маршрутом.
 */
export function AuditPage(): JSX.Element {
  const [from, setFrom] = useUrlState('from');
  const [to, setTo] = useUrlState('to');
  const [documentId, setDocumentId] = useUrlNumber('documentId');
  const [rowKey, setRowKey] = useUrlState('rowKey');
  const [columnDefId, setColumnDefId] = useUrlNumber('columnDefId');
  // ✎ fx-admin-polish-2 (AC-3): у адресі — ключ автора, а не номер (`?author=9` ще читається).
  const [authorParam, setAuthorParam] = useUrlState('author');
  const { idToKey, keyToId } = useAuthorKeys();
  const parsedAuthor = parseAuthorParam(authorParam);
  const author = parsedAuthor.id ?? (parsedAuthor.key === null ? null : (keyToId.get(parsedAuthor.key) ?? null));
  const setAuthor = (id: number | null): void => setAuthorParam(id === null ? null : (idToKey.get(id) ?? String(id)));
  const [origin, setOrigin] = useUrlState('origin');
  const [lateOnly, setLateOnly] = useUrlState('lateOnly');
  const [view, setView] = useUrlState('view');
  // ⛔ Порядок — серверний і в адресі (`?sort=`), спільний для вкладок; типово найновіші першими.
  const [sort, setSort] = useAuditSort();
  const setParams = useUrlParamsSetter();

  const fromDate = from ?? isoDaysAgo(7);
  const toDate = to ?? isoDaysAgo(0);

  /*
   * ⛔ Поля вводу показують ВЛАСНЕ значення (`useFieldDraft`), а не адресу:
   * адреса — похідна від поля й у нього не пише, поки воно у фокусі. Живий
   * стенд (2026-09-24, процесор 4×, 5 з 5): «Row key», кероване значенням з
   * адреси, при наборі `R12345` лишало `"R"` чи `"5"` — навігація
   * застосовується переходом, адреса запізнюється, і React повертав полю
   * старе значення між натисканнями. Зовнішня зміна (кнопка «Reset»,
   * навігація) приймається, коли поле не у фокусі.
   */
  const fromField = useFieldDraft(fromDate);
  const toField = useFieldDraft(toDate);
  const rowKeyField = useFieldDraft(rowKey ?? '');
  const [documentSearch, setDocumentSearch] = useState('');
  const appliedDocumentSearch = useDebouncedFilter(documentSearch);

  /*
   * ⛔ Поля, що набираються з клавіатури, йдуть у запит ПІСЛЯ паузи
   * (`useDebouncedFilter`): набір `R12345` у «Row key» давав шість запитів
   * по партиціонованому журналу замість одного. Поле й адреса — одразу.
   * Дати, «Origin» і «Late only» — дискретний вибір, їм чекати нічого.
   */
  const appliedDocumentId = useDebouncedFilter(documentId);
  const appliedRowKey = useDebouncedFilter(rowKey);
  const appliedColumnDefId = useDebouncedFilter(columnDefId);
  const appliedAuthorParam = useDebouncedFilter(authorParam);
  const appliedAuthor = parseAuthorParam(appliedAuthorParam);

  /*
   * ⛔ «Row key»/«Column» без «Document» у запит НЕ йдуть: сервер на такий
   * запит гарантовано відповідає `422 ECR-REQ-0422` (ключ рядка унікальний
   * лише в межах документа). Поля лишаються активними — людина може набрати
   * їх раніше за документ, і значення з адреси не ховається, — а причину
   * показує виділене пояснення `audit.cellHint` під рядом фільтрів.
   */
  const cellNeedsDocument = appliedDocumentId === null;
  const cellWithoutDocument =
    documentId === null && ((rowKey !== null && rowKey.length > 0) || columnDefId !== null);

  const applied = {
    from: fromDate,
    to: toDate,
    documentId: appliedDocumentId,
    rowKey: cellNeedsDocument ? null : appliedRowKey,
    columnDefId: cellNeedsDocument ? null : appliedColumnDefId,
    author: appliedAuthor.id,
    authorKey: appliedAuthor.key,
    origin,
    lateOnly: lateOnly === 'true',
    sort,
    limit: 100,
  };

  // ✎ W-3b (рішення PO 11.11): курсор — параметр сторінки `useInfiniteQuery`; ключ — ЗАСТОСОВАНИЙ фільтр без курсора,
  // тож нова видача починається з першої сторінки в тому самому рендері, що й новий фільтр (раніше — `useFilterCursor`).
  const listKey = cellChangesQuery(applied);

  // ⚠ `BE-16`: друга вкладка — журнал структурних змін. Вкладка живе в адресі
  // (`?view=structure`), бо саме адресу людина надсилає колезі. Журнал комірок
  // на ній НЕ запитується: зайвий запит по партиціях заради невидимої таблиці.
  const structure = view === 'structure';
  // ФВ-5.24: третя вкладка — журнал подій безпеки (`?view=security`), з тих самих міркувань.
  const security = view === 'security';
  // Журнал подій погодження (`?view=workflow`): `wf.ApprovalEvent` — подання, затвердження, відхилення, повернення.
  const workflow = view === 'workflow';
  const other = structure || security || workflow;
  const changes = useCellChangePages(applied, !other);
  const cellPage = useMemo(() => mergePages(changes.data?.pages), [changes.data]);

  // ⛔ `R-18`: попередня сторінка лишається на екрані, доки їде нова. Раніше кожен
  // застосований debounce фільтра клав скелет на місце таблиці й будував її
  // наново — саме ці кадри й давали затримку друку до 117 мс. Відмова й перше
  // завантаження показуються як і досі.
  const shownChanges = useLastData(cellPage, changes.error === null || changes.isFetchNextPageError);

  // Журнал комірок приїхав — сторінка вже показана, тож чанки вкладок можна тягнути (див. `preloadAuditTabs`).
  const changesArrived = changes.data !== undefined;
  useEffect(() => {
    if (changesArrived) preloadAuditTabs();
  }, [changesArrived]);

  /**
   * ⚠ Курсор скидається на КОЖНУ зміну фільтра — він позначає позицію в
   * конкретній видачі, і сторінка 5 попереднього фільтра не є сторінкою 5
   * нового. Без цього зміна фільтра давала б порожню сторінку замість перших
   * результатів, і це читалося б як «нічого не знайдено».
   */
  const single = isSingleCell(applied);

  // ✎ AC-11: підписи щойно обраних пунктів — поле не показує «#id», поки журнал перезавантажується з новим фільтром.
  const [picked, setPicked] = useState<Record<'document' | 'column' | 'author', FilterOption | null>>({
    document: null,
    column: null,
    author: null,
  });
  const authorOptions = useAuthorOptions(cellPage?.items, author, picked.author);
  const documentOptions = useDocumentOptions(appliedDocumentSearch, cellPage?.items, documentId, picked.document);
  // ✎ AC-8: колонки документа, змінені у вікні, — з сервера, а не лише з завантажених сторінок журналу.
  const changedColumns = useChangedColumns(fromDate, toDate, documentId, !other);
  const columnChoices = columnOptions(cellPage?.items, documentId, columnDefId, picked.column, changedColumns);

  return (
    <>
      <PageHeader
        title={t('audit.title')}
        actions={
          <FilterRow>
            <FilterInline>
              <SegmentedControl
                aria-label={t('audit.title')}
                value={structure ? 'structure' : security ? 'security' : workflow ? 'workflow' : 'cells'}
                onChange={(value) =>
                  setView(value === 'structure' || value === 'security' || value === 'workflow' ? value : null)
                }
                data={[
                  { value: 'cells', label: t('audit.viewCells') },
                  { value: 'structure', label: t('audit.viewStructure') },
                  { value: 'security', label: t('audit.viewSecurity') },
                  { value: 'workflow', label: t('audit.viewWorkflow') },
                ]}
              />
            </FilterInline>
            <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" width={140} />}>
              <DateOnlyInput
                size="xs"
                label={t('audit.from')}
                value={fromField.value}
                onFocus={fromField.onFocus}
                onBlur={fromField.onBlur}
                onChange={(value) => {
                  fromField.setValue(value);
                  setFrom(value);
                }}
              />
            </Suspense>
            <Suspense fallback={<Skeleton height="var(--ecr-ctl-height)" width={140} />}>
              <DateOnlyInput
                size="xs"
                label={t('audit.to')}
                value={toField.value}
                onFocus={toField.onFocus}
                onBlur={toField.onBlur}
                onChange={(value) => {
                  toField.setValue(value);
                  setTo(value);
                }}
              />
            </Suspense>

            {/* ✎ audit-filters-live AC-9 (рішення людини 26.11): «Clear filters» — у шапці, на КОЖНІЙ вкладці, і знімає
                ВСЕ разом: документ, дати (назад до типового вікна), адресу комірки, походження, автора, «Late» і фільтри
                вкладок (тип сутності, тип події, дія, автор). Вкладка й порядок лишаються.
                ⛔ ОДИН перехід на всі параметри: два синхронні `setSearchParams` в одному тіку гублять обидві зміни
                (`useUrlParamsSetter`). */}
            <FilterInline>
              <Button
                variant="subtle"
                data-audit-clear-filters=""
                onClick={() => {
                  setDocumentSearch('');
                  setParams({
                    from: null,
                    to: null,
                    documentId: null,
                    rowKey: null,
                    columnDefId: null,
                    author: null,
                    origin: null,
                    lateOnly: null,
                    entityType: null,
                    eventType: null,
                    action: null,
                    changedBy: null,
                  });
                }}
              >
                {t('audit.reset')}
              </Button>
            </FilterInline>
          </FilterRow>
        }
      />

      {structure && (
        <Suspense fallback={null}>
          <StructureExportButton from={fromDate} to={toDate} />
          <StructureChangesPanel key={`${fromDate}:${toDate}`} from={fromDate} to={toDate} />
        </Suspense>
      )}
      {security && (
        <Suspense fallback={null}>
          <SecurityEventsPanel key={`${fromDate}:${toDate}`} from={fromDate} to={toDate} />
        </Suspense>
      )}
      {workflow && (
        <Suspense fallback={null}>
          <WorkflowEventsPanel key={`${fromDate}:${toDate}`} from={fromDate} to={toDate} />
        </Suspense>
      )}

      {/* ⚠ Відступ усередині цієї обгортки НАВМИСНО не зсунуто: зсув — це
          форматування 160 рядків, а воно йде окремим PR (CLAUDE.md, правило 4). */}
      {!other && (
      <>
      {/* ⚠ Фільтри ОКРЕМИМ рядком, а не в шапці: їх шість, і в шапці вони
          витіснили б заголовок за край на ноутбучній ширині. */}
      <FilterRow mb="xs" data-audit-filter-row="cells">
        {/* ✎ audit-filters-followup AC-10 (людина 26.11, UI-прохід): «перенеси це поле сюди, це логічно» — «Document»
            ПЕРШИМ у рядку фільтрів комірки: «Row key» і «Column» залежать від нього. Лише на вкладці комірок (на інших
            документа немає — мертвий фільтр читався б як «за цим документом змін не було»).
            audit-filters-live D2: документ — ВИБОРОМ за назвою/кодом (як у «Documents»), у адресі — Id. Набраний
            текст лише шукає: «P1-V9-0001» більше не стає документом 190001. */}
        <Select
          size="xs"
          miw={220}
          searchable
          clearable
          label={t('audit.document')}
          // ⚠ `U-21`: пояснення лишається для читалки, а видиме — під рядом фільтрів (`FilterHints`).
          description={t('audit.documentHint')}
          styles={readerOnlyDescription}
          nothingFoundMessage={t('audit.filterNothing')}
          data={documentOptions}
          searchValue={documentSearch}
          onSearchChange={setDocumentSearch}
          value={documentId === null ? null : String(documentId)}
          onChange={(value, option) => {
            setPicked((previous) => ({ ...previous, document: value === null ? null : option }));
            setDocumentId(value === null ? null : Number(value));
          }}
        />
        {/* ⛔ `R-18`: автор — ВИБОРОМ за іменем (`useAuthorOptions`), а не
            номером `UserId`, якого людина не знає. */}
        <Select
          size="xs"
          miw={180}
          searchable
          clearable
          label={t('audit.author')}
          description={t('audit.authorHint')}
          styles={readerOnlyDescription}
          placeholder={t('audit.authorAny')}
          nothingFoundMessage={t('audit.filterNothing')}
          data={authorOptions}
          value={author === null ? null : String(author)}
          onChange={(value, option) => {
            setPicked((previous) => ({ ...previous, author: value === null ? null : option }));
            setAuthor(value === null ? null : Number(value));
          }}
        />
        <Select
          size="xs"
          miw={160}
          clearable
          label={t('audit.origin')}
          placeholder={t('audit.originAny')}
          // UI-38: походження словом макета («Typed by a user», «Excel import»…), значення — код сервера.
          data={cellChangeOrigins.map((value) => ({ value, label: originLabel(value) }))}
          value={origin}
          onChange={(value) => {
            setOrigin(value);
          }}
        />
        <TextInput
          size="xs"
          miw={120}
          label={t('audit.rowKey')}
          description={t('audit.cellHint')}
          styles={readerOnlyDescription}
          value={rowKeyField.value}
          onFocus={rowKeyField.onFocus}
          onBlur={rowKeyField.onBlur}
          onChange={(event) => {
            rowKeyField.setValue(event.currentTarget.value);
            setRowKey(event.currentTarget.value);
          }}
        />
        {/* audit-filters-live D3: колонка — ВИБОРОМ за підписом (аркуш / таблиця / заголовок) серед колонок обраного
            документа в журналі; «M10» лише шукає і більше не стає колонкою 10 з хибним «No changes». */}
        <Select
          size="xs"
          miw={180}
          searchable
          clearable
          label={t('audit.columnDefId')}
          description={t('audit.cellHint')}
          styles={readerOnlyDescription}
          nothingFoundMessage={t('audit.filterNothing')}
          data={columnChoices}
          value={columnDefId === null ? null : String(columnDefId)}
          onChange={(value, option) => {
            setPicked((previous) => ({ ...previous, column: value === null ? null : option }));
            setColumnDefId(value === null ? null : Number(value));
          }}
        />
        <FilterInline>
          <Checkbox
            label={t('audit.lateOnly')}
            checked={lateOnly === 'true'}
            onChange={(event) => {
              setLateOnly(event.currentTarget.checked ? 'true' : null);
            }}
          />
        </FilterInline>
        {/* ⚠ Значок «історія однієї комірки» — не прикраса: саме в цьому стані
            сервер приймає запит за `Document.View` і з вікном у 13 місяців, а
            не за `Security.ViewAudit` і 92 дні. Без видимої ознаки людина не
            розуміє, чому те саме вікно то приймається, то ні. */}
        {single && (
          <FilterInline>
            <Badge size="sm" variant="light" color="brand">
              {t('audit.cell')}
            </Badge>
          </FilterInline>
        )}
      </FilterRow>

      {/* ⚠ `U-21`: пояснення ПІД рядом, а не під підписами — інакше підписи
          полів із поясненням і без нього стоять на різній висоті. Пояснення
          до «Document» теж тут: поле живе в шапці поруч із датами, і його
          `description` зсував так само вже ряд шапки. */}
      <FilterHints
        texts={[t('audit.documentHint'), t('audit.authorHint'), t('audit.cellHint')]}
        active={cellWithoutDocument ? t('audit.cellHint') : null}
      />

      {/* НФ-8.9.6 / D-247: вікно за межею «гарячого» журналу — читається з архіву аудиту. Дати лишаються звичайними
          полями «From/To»: кнопка лише ставить їх на 90 днів перед межею архіву.
          ✎ AC-3 (C-10): НЕ в рядку фільтрів і не червона «дія» — це не архівація (нічого не змінюється й не видаляється),
          а перехід до старого вікна; тому окремим рядком, словом «Show», з поясненням поруч і без діалогу підтвердження. */}
      <Group gap="xs" mb="xs" data-audit-archive-row="">
        <Button
          variant="subtle"
          size="xs"
          data-audit-archive-window=""
          onClick={() => {
            const range = archiveWindow();
            setParams({ from: range.from, to: range.to });
          }}
        >
          {t('audit.archiveWindow')}
        </Button>
        <Text size="xs" c="dimmed">
          {t('audit.archiveWindowHint')}
        </Text>
      </Group>

      {/* Експорт — серверний потік із тими самими фільтрами й порядком; адреса комірки (історія однієї
          комірки за Document.View) експорту не має. */}
      {!single && (
        <AuditExportButton
          tab="cells"
          from={fromDate}
          to={toDate}
          fallbackName="audit-cells.csv"
          load={() => fetchCellsExport(applied)}
        />
      )}

      <AsyncBoundary<CellChangePage>
        isPending={changes.isPending && shownChanges === undefined}
        // ✎ W-3b: відмова НАСТУПНОЇ сторінки не ховає вже показані рядки — її показує підвал із «Повторити».
        error={changes.isFetchNextPageError ? null : changes.error}
        data={shownChanges}
        isEmpty={(page) => page.items.length === 0}
        emptyTitle={t('audit.empty')}
        emptyHint={t('audit.emptyHint')}
        skeleton="table"
        onRetry={() => void changes.refetch()}
      >
        {(page) => (
          <>
            {/* ⛔ `memo`-таблиця (`R-18`), форма макета `UI-38` — див. `CellChangesTable`. */}
            <CellChangesTable items={page.items} sort={sort} onSort={setSort} />

            {/* ⚠ Курсорна пагінація: журнал за рік — мільйони рядків, і
                `OFFSET` на сторінці 200 сканував би все, що до неї. */}
            {/* ✎ W-3b: сторінки ДОПИСУЮТЬСЯ. Підвал — лише над даними ПОТОЧНОГО фільтра: під `useLastData` (старий
                фільтр показано, нова видача в дорозі) курсора нової видачі ще немає. */}
            {changes.data !== undefined && (
              <InfiniteListFooter key={listKey} pager={changes} shown={page.items.length} total={page.totalCount} />
            )}
          </>
        )}
      </AsyncBoundary>
      </>
      )}
    </>
  );
}

/** Останні отримані дані — поки нові ще в дорозі; відмова скидає запам'ятоване. */
function useLastData<T>(data: T | undefined, healthy: boolean): T | undefined {
  const last = useRef<T | undefined>(undefined);

  if (!healthy) last.current = undefined;
  else if (data !== undefined) last.current = data;

  return data ?? last.current;
}

/**
 * Дата у форматі `YYYY-MM-DD` за N днів до сьогодні.
 *
 * ⚠ Через локальні складники, а не `toISOString()`: той переводить у UTC і
 * ввечері зсуває дату на добу назад — журнал за «сьогодні» показував би
 * учорашній.
 */
function isoDaysAgo(days: number): string {
  const date = new Date();
  date.setDate(date.getDate() - days);

  return todayDateOnly(date);
}
