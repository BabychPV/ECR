import { lazy, Suspense, type JSX, type ReactNode } from 'react';
import { Chip, Select, Skeleton, Switch, Text, TextInput } from '@mantine/core';
import { FilterInline, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { t } from '@/shared/i18n';
import { statusKey } from '@/shared/ui/StatusBadge';
import { useFieldDraft } from '@/shared/ui/useFieldDraft';
import type { DocumentStateFilter } from './api';
import { useDocumentListSummary } from './api';
import { DocumentStateFilters, parseStateFilter, type DocumentListFilters } from './documentListFilters';

const DocumentVersionFilter = lazy(async () => ({
  default: (await import('./DocumentVersionFilter')).DocumentVersionFilter,
}));

/**
 * Фільтр «хто створив» — за `import()` (`D-132`): `Select` Mantine із пошуком важив ≈5 КБ gzip у чанку переліку
 * документів, що стояв на межі 250 КБ. Поки чанк летить, на його місці — заглушка тієї ж висоти (без стрибка ряду).
 */
const DocumentOwnerFilter = lazy(async () => ({
  default: (await import('./DocumentOwnerFilter')).DocumentOwnerFilter,
}));

interface DocumentListFilterBarProps {
  /** Обраний період (місяць); `null` — «усі місяці». */
  readonly periodKey: number | null;

  /** ✎ Period clarity (п. e): рік переліку за «All months» — фільтр стану діє за рік. `null` — стан недоступний. */
  readonly year?: number | null | undefined;

  readonly filters: DocumentListFilters;

  /** Проєкти для фільтра (`UI-18`); порожньо — фільтр не малюється (проєктів немає або перелік ще в дорозі). */
  readonly projects?: readonly { readonly id: number; readonly code: string }[] | undefined;

  /**
   * Що поставити в КІНЕЦЬ того самого ряду — смуга лічильників етапів
   * (`DocumentListSummaryStrip`). Рішення людини 2026-10-06: «тумблери і
   * кількість — в один рядок», а не число над підписом окремою смугою.
   */
  readonly children?: ReactNode;

  /**
   * Скільки рядків ПОТОЧНОЇ сторінки переліку вже позначені застарілими. Лічильник зведення живе в серверному
   * кеші (TTL 45 с, без інвалідації) і може відставати від позначок у рядках: чіп «(0)» поруч зі застарілим
   * документом суперечить сам собі. Рядки точні, тому вони — нижня межа числа в чіпі.
   */
  readonly staleOnPage?: number | undefined;

  /** ✎ D-450: ім'я обраної у фільтрі «Власник» людини, якщо воно вже є на сторінці переліку (див. `DocumentOwnerFilter`). */
  readonly ownerName?: string | undefined;

  /** Різні версії шаблону на завантаженій сторінці (для фільтра колонки «Version»); порожньо - поле не малюється. */
  readonly versionOptions?: readonly string[] | undefined;
}

/**
 * Рядок фільтрів над переліком документів (`BE-09b`).
 *
 * ⚠ Не `shared/ui/FilterBar`: його перелік не вміє бути недоступним і не має
 * перемикача, а тут потрібні обидва. Будова ряду при цьому — спільна
 * (`FilterRow`/`FilterInline`): перемикачі стоять по центру поля «State», а не
 * на окремому відступі `mt="lg"`, що розходився з полем за іншого шрифту.
 *
 * ⛔ Без періоду фільтр стану НЕДОСТУПНИЙ, і причина написана ПІД рядом та
 * прив'язана до поля (`description`, прихований для ока, — див. `FilterHints`:
 * видимий опис під полем опустив би нижню межу лише цього поля й розсунув ряд). Тиха `422` на вибір стану — це
 * порожній екран без пояснення; сховане поле — функція, про яку не дізнаються.
 *
 * ✎ A-17 (P-1206-FULL-UI-PASS): `Select` Mantine без пошуку, а не рідний `<select>`: рідні списки стояли в одному ряду
 * з полями Mantine («Owner», «Version») і виглядали й відкривались інакше. Клавіатура й читалка — як у решти полів.
 *
 * ⚠ Підписи станів — ті самі рядки `status.sheet.*`, що в бейджах таблиці й у
 * смузі лічильників: один стан — одне слово на всьому екрані.
 */
export function DocumentListFilterBar({
  periodKey,
  year = null,
  filters,
  projects = [],
  children,
  staleOnPage = 0,
  ownerName,
  versionOptions = [],
}: DocumentListFilterBarProps): JSX.Element {
  // ✎ Period clarity: стан — за місяць або за рік; недоступний лише без обох.
  // ✎ g4 (координатор 08.11): те саме для чіпа «Needs recalculation» — за роком він рахує й фільтрує рік.
  const noStateScope = periodKey === null && year === null;
  // Той самий запит, що в смузі лічильників (`DocumentListSummaryStrip`): один ключ — один мережевий виклик.
  const summaryStale = useDocumentListSummary(periodKey, undefined, filters.projectId, year).data?.staleResultsCount;
  const staleCount = summaryStale === undefined ? undefined : Math.max(summaryStale, staleOnPage);
  // ⛔ Поле показує ВЛАСНЕ значення, а не адресу (`useFieldDraft`), як і `FilterBar`: кероване адресою
  // воно губило літери, бо адреса оновлюється переходом і запізнюється.
  const search = useFieldDraft(filters.q);

  /*
   * ⚠ Кожен підпис — окремим викликом із ЛІТЕРАЛАМИ: сторож каталогу
   * (`EndpointCoverageTests`) розбирає `statusKey('sheet', 'Draft')` як ключ,
   * а `statusKey('sheet', state)` у циклі — ні.
   */
  const labels: Readonly<Record<DocumentStateFilter, string>> = {
    Draft: t(statusKey('sheet', 'Draft')),
    PartlySubmitted: t('documents.statePartlySubmitted'),
    Submitted: t(statusKey('sheet', 'Submitted')),
    Approved: t(statusKey('sheet', 'Approved')),
    Rejected: t(statusKey('sheet', 'Rejected')),
    // ✎ B147: той самий підпис, що в чипі документа «без погодження» (`NoApprovalChip`).
    NoApproval: t('workflow.noApproval'),
  };

  const options = [
    { value: '', label: t('documents.stateAll') },
    ...DocumentStateFilters.map((state) => ({ value: state, label: labels[state] })),
  ];

  return (
    <>
      <FilterRow gap="lg" mb={noStateScope ? 'xs' : 'md'} data-document-filters="true">
        {/* ✎ `UI-18` (макет: `FilterBar` — пошук · All projects · All states · Everyone's documents):
            пошук іде в `q` сервера — по ключу й назві документа, а не лише по завантаженій сторінці. */}
        <TextInput
          size="xs"
          miw={220}
          type="search"
          label={t('documents.search')}
          placeholder={t('documents.searchPlaceholder')}
          value={search.value}
          onFocus={search.onFocus}
          onBlur={search.onBlur}
          onChange={(event) => {
            search.setValue(event.currentTarget.value);
            filters.setQ(event.currentTarget.value);
          }}
          data-documents-search=""
        />

        {projects.length > 0 && (
          <Select
            size="xs"
            miw={160}
            allowDeselect={false}
            label={t('documents.project')}
            data={[
              { value: '', label: t('documents.projectAll') },
              ...projects.map((project) => ({ value: String(project.id), label: project.code })),
            ]}
            value={filters.projectId === null ? '' : String(filters.projectId)}
            onChange={(value) => {
              filters.setProjectId(value === null || value === '' ? null : Number(value));
            }}
          />
        )}

        {/* ✎ Колонка «Version»: мультивибір УСІХ версій видимих документів (`GET /documents/template-versions`; поки
            відповіді немає — версії завантаженої сторінки) + вже обрані з адреси, яких сервер більше не віддає, — щоб їх
            було чим зняти. Фільтр серверний (`filters.versions` → `templateVersions`). */}
        {(versionOptions.length > 0 || filters.versions.length > 0) && (
          <Suspense fallback={<Skeleton height={50} width={160} data-version-filter-loading="" />}>
            <DocumentVersionFilter
              versionOptions={versionOptions}
              versions={filters.versions}
              onChange={filters.setVersions}
            />
          </Suspense>
        )}

        <Select
          size="xs"
          miw={180}
          allowDeselect={false}
          label={t('documents.state')}
          data={options}
          value={filters.state ?? ''}
          disabled={noStateScope}
          description={noStateScope ? t('documents.stateNeedsPeriod') : undefined}
          styles={readerOnlyDescription}
          onChange={(value) => {
            filters.setState(parseStateFilter(value ?? ''));
          }}
        />

        {/* ⚠ Підпис не обіцяє більше, ніж робить сервер: «лише мої» — це «створені
            або подані мною» (`documents.filterMine`). Макет: «Everyone's documents» / «Only mine».
            ✎ D-450 (рішення людини 24.10): ~~два варіанти `NativeSelect`~~ — плюс конкретна людина
            (`owner=<id>`), з пошуком; перелік людей читається лише з відкриттям списку. */}
        <Suspense fallback={<Skeleton height={50} width={200} data-owner-filter-loading="" />}>
          <DocumentOwnerFilter
            owner={filters.owner}
            mine={filters.mine}
            onChange={filters.setOwner}
            projectId={filters.projectId}
            periodKey={periodKey}
            ownerName={ownerName}
          />
        </Suspense>

        {/*
         * ⚠ На відміну від фільтра стану — НЕ вимкнений без періоду
         * (`noPeriod` тут не читається): сервер приймає `hasLateEdits` за
         * будь-який період, так само, як позначку в самому рядку (`BE-09b`).
         */}
        <FilterInline>
          <Switch
            size="sm"
            label={t('documents.filterLateEdits')}
            checked={filters.hasLateEdits}
            onChange={(event) => {
              filters.setHasLateEdits(event.currentTarget.checked);
            }}
          />
        </FilterInline>

        {/* ✎ 10.11 (слово людини): «Reopened months» поруч із «Late edits» — серверний `hasReopenedMonths` (адреса),
            документи з місяцем, відкритим лише для них; як і «Late edits», не вимкнений без періоду. */}
        <FilterInline>
          <Switch
            size="sm"
            label={t('documents.filterReopenedMonths')}
            checked={filters.hasReopenedMonths}
            onChange={(event) => {
              filters.setHasReopenedMonths(event.currentTarget.checked);
            }}
            data-reopened-filter=""
          />
        </FilterInline>

        {/*
         * ✎ RC14-D: чіп «Needs recalculation (N)» — `resultsStale=true`. Лічильник — `staleResultsCount` зі
         * зведення (сервер вже виключив проєкти зі звуженим доступом читача). ✎ g4: за роком — зведення РОКУ і
         * фільтр `resultsStale` з `year` (застарілий хоч в одному періоді року). Без періоду й без року вимкнений
         * (`ECR-REQ-0422.resultsStaleNeedsPeriod`).
         */}
        <FilterInline>
          <Chip
            size="xs"
            checked={filters.resultsStale}
            disabled={noStateScope}
            onChange={(checked) => {
              filters.setResultsStale(checked);
            }}
            data-stale-filter=""
          >
            {staleCount === undefined
              ? t('documents.filterStaleNoCount')
              : t('documents.filterStale', { count: staleCount })}
          </Chip>
        </FilterInline>

        {children}
      </FilterRow>

      {/* Видима копія пояснення; читалка вже отримує його через поле. */}
      {noStateScope && (
        <Text size="xs" c="dimmed" mb="md" aria-hidden="true" data-document-filters-hint="">
          {t('documents.stateNeedsPeriod')}
        </Text>
      )}
    </>
  );
}

