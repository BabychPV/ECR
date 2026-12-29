import { Suspense, type JSX, type ReactNode } from 'react';
import { Chip, Select, Skeleton, Switch, Text, TextInput } from '@mantine/core';
import { FilterInline, FilterRow, readerOnlyDescription } from '@/shared/ui/FilterBar';
import { t } from '@/shared/i18n';
import { statusKey } from '@/shared/ui/StatusBadge';
import { useFieldDraft } from '@/shared/ui/useFieldDraft';
import type { DocumentStateFilter } from './documentListApi';
import { useDocumentListSummary } from './api';
import { DocumentStateFilters, parseStateFilter, type DocumentListFilters } from './documentListFilters';
import { InlineNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

const DocumentVersionFilter = lazyPart(async () => ({
  default: (await import('./DocumentVersionFilter')).DocumentVersionFilter,
}), InlineNotLoaded);

/**
 * The "who created" filter is loaded via `import()` (`D-132`): Mantine's `Select` with search weighed ≈5 KB gzip in the documents list
 * chunk, which was at the 250 KB limit. While the chunk is in flight, a placeholder of the same height stands in its place (no row jump).
 */
const DocumentOwnerFilter = lazyPart(async () => ({
  default: (await import('./DocumentOwnerFilter')).DocumentOwnerFilter,
}), InlineNotLoaded);

interface DocumentListFilterBarProps {
  /** Selected period (month); `null` — "all months". */
  readonly periodKey: number | null;

  /** ✎ Period clarity (item e): the list's year under "All months" — the state filter works for the year. `null` — state unavailable. */
  readonly year?: number | null | undefined;

  readonly filters: DocumentListFilters;

  /** Projects for the filter (`UI-18`); empty — the filter is not drawn (no projects or the list is still in flight). */
  readonly projects?: readonly { readonly id: number; readonly code: string }[] | undefined;

  /**
   * What to put at the END of the same row — the stage counter strip
   * (`DocumentListSummaryStrip`). Human decision 2026-10-06: "toggles and
   * count — in one row", not a number over a label as a separate strip.
   */
  readonly children?: ReactNode;

  /**
   * How many rows of the CURRENT list page are already marked stale. The summary counter lives in the server
   * cache (TTL 45 s, no invalidation) and may lag behind the marks in the rows: a "(0)" chip next to a stale
   * document contradicts itself. The rows are exact, so they are a lower bound of the number in the chip.
   */
  readonly staleOnPage?: number | undefined;

  /** ✎ D-450: name of the person chosen in the "Owner" filter, if they are already on the list page (see `DocumentOwnerFilter`). */
  readonly ownerName?: string | undefined;

  /** Distinct template versions on the loaded page (for the "Version" column filter); empty — the field is not drawn. */
  readonly versionOptions?: readonly string[] | undefined;
}

/**
 * Filter row above the documents list (`BE-09b`).
 *
 * ⚠ Not `shared/ui/FilterBar`: its list cannot be unavailable and has no
 * toggle, but both are needed here. The row layout is nevertheless shared
 * (`FilterRow`/`FilterInline`): the toggles stand at the center of the "State" field, not
 * on a separate `mt="lg"` offset, which diverged from the field at a different font.
 *
 * ⛔ Without a period the state filter is UNAVAILABLE, and the reason is written UNDER the row and
 * bound to the field (`description`, hidden from the eye — see `FilterHints`:
 * a visible description under the field would lower the bottom edge of only this field and push the row apart). A silent `422` on state selection is an
 * empty screen without explanation; a hidden field is a feature nobody learns about.
 *
 * ✎ A-17 (P-1206-FULL-UI-PASS): Mantine `Select` without search, not a native `<select>`: native lists stood in one row
 * with Mantine fields ("Owner", "Version") and looked and opened differently. Keyboard and screen reader — as in the other fields.
 *
 * ⚠ State labels are the same `status.sheet.*` strings as in the table badges and in
 * the counter strip: one state — one word on the whole screen.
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
  // ✎ Period clarity: state — by month or by year; unavailable only without both.
  // ✎ g4 (coordinator 08.11): the same for the "Needs recalculation" chip — by year it counts and filters the year.
  const noStateScope = periodKey === null && year === null;
  // The same query as in the counter strip (`DocumentListSummaryStrip`): one key — one network call.
  const summaryStale = useDocumentListSummary(periodKey, undefined, filters.projectId, year).data?.staleResultsCount;
  const staleCount = summaryStale === undefined ? undefined : Math.max(summaryStale, staleOnPage);
  // ⛔ The field shows its OWN value, not the address (`useFieldDraft`), like `FilterBar`: driven by the address
  // it lost letters, because the address updates by navigation and lags.
  const search = useFieldDraft(filters.q);

  /*
   * ⚠ Each label by a separate call with LITERALS: the catalog guard
   * (`EndpointCoverageTests`) parses `statusKey('sheet', 'Draft')` as a key,
   * while `statusKey('sheet', state)` in a loop it does not.
   */
  const labels: Readonly<Record<DocumentStateFilter, string>> = {
    Draft: t(statusKey('sheet', 'Draft')),
    PartlySubmitted: t('documents.statePartlySubmitted'),
    Submitted: t(statusKey('sheet', 'Submitted')),
    Approved: t(statusKey('sheet', 'Approved')),
    Rejected: t(statusKey('sheet', 'Rejected')),
    // ✎ B147: the same label as in the document's "no approval" chip (`NoApprovalChip`).
    NoApproval: t('workflow.noApproval'),
  };

  const options = [
    { value: '', label: t('documents.stateAll') },
    ...DocumentStateFilters.map((state) => ({ value: state, label: labels[state] })),
  ];

  return (
    <>
      <FilterRow gap="lg" mb={noStateScope ? 'xs' : 'md'} data-document-filters="true">
        {/* ✎ `UI-18` (mockup: `FilterBar` — search · All projects · All states · Everyone's documents):
                search goes into the server's `q` — by document key and name, not only by the loaded page. */}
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

        {/* ✎ "Version" column: multi-select of ALL versions of the visible documents (`GET /documents/template-versions`; until
                there is a response — versions of the loaded page) + those already chosen from the address that the server no longer returns — so there
                would be a way to clear them. The filter is server-side (`filters.versions` → `templateVersions`). */}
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

        {/* ⚠ The label does not promise more than the server does: "only mine" means "created
                or submitted by me" (`documents.filterMine`). Mockup: "Everyone's documents" / "Only mine".
                ✎ D-450 (human decision 24.10): ~~two `NativeSelect` options~~ — plus a specific person
                (`owner=<id>`), with search; the list of people is read only when the list is opened. */}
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
         * ⚠ Unlike the state filter — NOT disabled without a period
         * (`noPeriod` is not read here): the server accepts `hasLateEdits` for
         * any period, just like the mark in the row itself (`BE-09b`).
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

        {/* ✎ 10.11 (human's word): "Reopened months" next to "Late edits" — the server's `hasReopenedMonths` (address),
                documents with a month reopened only for them; like "Late edits", not disabled without a period. */}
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
         * ✎ RC14-D: the "Needs recalculation (N)" chip — `resultsStale=true`. The counter — `staleResultsCount` from the
         * summary (the server already excluded projects with the reader's narrowed access). ✎ g4: by year — the YEAR summary and
         * the `resultsStale` filter with `year` (stale in at least one period of the year). Without a period and without a year disabled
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

      {/* Visible copy of the explanation; the screen reader already gets it through the field. */}
      {noStateScope && (
        <Text size="xs" c="dimmed" mb="md" aria-hidden="true" data-document-filters-hint="">
          {t('documents.stateNeedsPeriod')}
        </Text>
      )}
    </>
  );
}

