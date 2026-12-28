import { useMemo, useState, type JSX, type ReactNode } from 'react';
import { Badge, Button, Group, Select, SegmentedControl, Stack, Text, TextInput, Title, Tooltip } from '@mantine/core';
import { Link } from 'react-router-dom';
import {
  mergeCampaignPages,
  useCampaignDocuments,
  type CampaignAttention,
  type CampaignDocumentFilter,
  type CampaignDocumentRow,
  type CampaignDocuments,
  type CampaignDocumentTotals,
  type CampaignProjectRow,
} from '@/features/campaign/api';
import {
  attentionTone,
  groupRows,
  periodDocuments,
  stageFilter,
  type CampaignGroup,
  type CampaignGrouping,
  type SheetStage,
} from '@/features/campaign/campaignView';
import { useProjectsPeriodName } from '@/features/projects/projectPeriodName';
import { formatDate } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { Banner } from '@/shared/ui/Banner';
import { DataTable, type DataTableColumn } from '@/shared/ui/DataTable';
import { statusKey, toneFills } from '@/shared/ui/StatusBadge';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { monthQuery } from '@/shared/documentMonth';
import './campaign.css';

/** The period for which to summarize the campaign; `null` — no period selected. */
interface CampaignOverviewProps {
  readonly periodKey: number | null;
}

/** An unknown or hidden value (R-1) — never zero. */
const Dash = '—';

/**
 * Overview of the period's reporting campaign — mockup ★ (`docs/design/hybrid/campaign`): a verdict of three facts, the sheet
 * flow band, a sticky header (chips, search, project, grouping) and the documents that need attention, in sections.
 *
 * ⛔ Counters and the list are over ALL projects of the period, not only those on which the user has a grant (`Q15-07`):
 * access is given by the separate right `Report.ViewCampaign`. The project choice in the header is the person's filter, not a grant boundary.
 *
 * ✎ F-6: the selected project and the search set the SCOPE — the server totals (verdict, chips, band, "not shown", nearest
 * day) describe exactly it, and the row under the header (`ScopeNote`) says so. The `projects` list is returned in full by the server:
 * the project choice, section headings and "no documents in the period" (the sum of `projects[].documents`, not `totals`, — otherwise
 * a search with no matches would hide the header together with the search field).
 *
 * ⛔ Totals, classes, deadlines, "who must act" and order are computed by the SERVER (`GET /api/v1/campaign/documents`). The client
 * adds nothing and does not re-sort: it has only a page, and a sum over it would lie.
 *
 * ⛔ `L10`: error → pending → data (`AsyncBoundary`). A server refusal draws neither zeros nor "nothing needs
 * attention".
 *
 * ⛔ R-1: a reader from whom part of the sheets is hidden gets `null` in state-dependent fields — "—" on screen, never 0.
 */
export function CampaignOverview({ periodKey }: CampaignOverviewProps): JSX.Element {
  const [filter, setFilter] = useState<CampaignDocumentFilter>('Attention');
  const [projectId, setProjectId] = useState<number | null>(null);
  const [searchInput, setSearchInput] = useState('');
  const [grouping, setGrouping] = useState<CampaignGrouping>('project');
  const search = useDebouncedFilter(searchInput);

  const query = useCampaignDocuments(periodKey === null ? null : { periodKey, filter, projectId, search });
  const data = useMemo(() => mergeCampaignPages(query.data?.pages), [query.data]);

  return (
    <AsyncBoundary<CampaignDocuments>
      // ⚠ A disabled query (no period) in TanStack Query is also `isPending`.
      isPending={periodKey !== null && query.isPending}
      error={query.error}
      data={data}
      isEmpty={(page) => periodDocuments(page) === 0}
      emptyTitle={periodKey === null ? t('campaign.pickPeriod') : t('campaign.emptyTitle')}
      emptyHint={periodKey === null ? undefined : t('campaign.emptyHint')}
      skeleton="table"
      onRetry={() => void query.refetch()}
    >
      {(page) => (
        <Stack gap="md">
          <div className="ecr-campaign-sticky">
            <Verdict page={page} />
            <Filters
              page={page}
              filter={filter}
              onFilter={setFilter}
              projectId={projectId}
              onProject={setProjectId}
              search={searchInput}
              onSearch={setSearchInput}
              grouping={grouping}
              onGrouping={setGrouping}
            />
          </div>

          {periodKey !== null && (
            <ScopeNote
              periodKey={periodKey}
              project={page.projects.find((p) => p.projectId === projectId)}
              projects={page.projects}
              search={search.trim()}
            />
          )}

          {page.totals.attention === null ? (
            <HiddenBlock />
          ) : (
            <FlowBar totals={page.totals} filter={filter} onFilter={setFilter} />
          )}

          <DocumentList
            page={page}
            periodKey={periodKey}
            grouping={grouping}
            filter={filter}
            searching={search.trim().length > 0}
          />

          {page.nextCursor !== null && (
            <Group gap="sm" data-testid="campaign-more">
              <Text size="sm" c="dimmed">
                {t('campaign.att.shownOf', {
                  shown: page.items.length,
                  matching: page.matching,
                  documents: page.totals.documents,
                })}
              </Text>
              <Button
                size="xs"
                variant="default"
                loading={query.isFetchingNextPage}
                onClick={() => void query.fetchNextPage()}
              >
                {t('campaign.att.loadMore')}
              </Button>
            </Group>
          )}

          {query.isFetchNextPageError && (
            <Banner tone="danger" testId="campaign-more-error" title={t('campaign.att.moreFailed')} />
          )}

          <FoldedNote page={page} filter={filter} onFilter={setFilter} />
        </Stack>
      )}
    </AsyncBoundary>
  );
}

/**
 * ✎ F-6: what exactly the numbers below count — the period, the selected project, the search (the one that has already gone to the server, after the debounce of
 * input). Keys — literals (catalog guard).
 */
function ScopeNote({
  periodKey,
  project,
  projects,
  search,
}: {
  readonly periodKey: number;
  /** All projects of the campaign: without a chosen one the numbers are over them. */
  readonly projects: readonly CampaignProjectRow[];
  readonly project: CampaignProjectRow | undefined;
  readonly search: string;
}): JSX.Element {
  const counted = useMemo(() => (project === undefined ? projects : [project]).map((p) => p.projectId), [project, projects]);
  const period = useProjectsPeriodName(counted)(periodKey);
  const filtered = project !== undefined || search.length > 0;
  const text =
    project === undefined
      ? search.length === 0
        ? t('campaign.countersScope', { period })
        : t('campaign.att.scopeSearch', { period, search })
      : search.length === 0
        ? t('campaign.att.scopeProject', { period, project: project.projectCode })
        : t('campaign.att.scopeProjectSearch', { period, project: project.projectCode, search });

  return (
    <Text size="xs" c="dimmed" data-campaign-scope={filtered ? 'filtered' : 'period'}>
      {text}
    </Text>
  );
}

/* ------------------------------------------------------------------ verdict */

/** A verdict fact: label, large value, explanation. Red — only a problem and only when there is one (`L3`). */
function Fact({
  id,
  label,
  value,
  sub,
  bad = false,
}: {
  readonly id: string;
  readonly label: string;
  readonly value: string;
  readonly sub: string;
  readonly bad?: boolean;
}): JSX.Element {
  return (
    <div className={bad ? 'ecr-campaign-fact bad' : 'ecr-campaign-fact'} data-fact={id} data-fact-bad={bad || undefined}>
      <span className="fl">{label}</span>
      <span className="fv" data-fact-value="">
        {value}
      </span>
      <span className="fs">{sub}</span>
    </div>
  );
}

/**
 * Three facts: "Behind", the next last day, "Approved".
 *
 * ⚠ "Behind" = overdue + at risk — the same numbers as on the chips (repeated numbers match).
 */
function Verdict({ page }: { readonly page: CampaignDocuments }): JSX.Element {
  const { totals, atRiskDays } = page;
  const behind = totals.overdue === null || totals.atRisk === null ? null : totals.overdue + totals.atRisk;
  const single = page.projects.length === 1 ? page.projects[0] : undefined;

  return (
    <div className="ecr-campaign-verdict" role="region" aria-label={t('campaign.att.verdictLabel')}>
      <Fact
        id="behind"
        label={t('campaign.att.behind')}
        value={behind === null ? Dash : t('campaign.att.ofDocuments', { count: behind, documents: totals.documents })}
        sub={
          behind === null
            ? t('campaign.att.hiddenSub')
            : behind === 0
              ? t('campaign.att.behindNone')
              : t('campaign.att.behindSub', {
                  overdue: totals.overdue ?? 0,
                  atRisk: totals.atRisk ?? 0,
                  days: atRiskDays,
                })
        }
        bad={behind !== null && behind > 0}
      />
      {single === undefined ? <NextLastDay page={page} hidden={behind === null} /> : <SingleLastDay project={single} />}
      <Fact
        id="approved"
        label={t('campaign.att.approved')}
        value={
          totals.approved === null
            ? Dash
            : t('campaign.att.ofDocuments', { count: totals.approved, documents: totals.documents })
        }
        sub={approvedSub(totals)}
      />
    </div>
  );
}

/** Explanation of the "Approved" fact: how many required sheets are submitted. */
function approvedSub(totals: CampaignDocumentTotals): string {
  const { sheetsTotal, sheetsWaived, sheetsSubmitted, sheetsApproved } = totals;
  if (sheetsTotal === null || sheetsWaived === null || sheetsSubmitted === null || sheetsApproved === null) {
    return t('campaign.att.approvedHiddenSub', { documents: totals.documents, projects: totals.projects });
  }

  return t('campaign.att.approvedSub', {
    submitted: sheetsSubmitted + sheetsApproved,
    required: sheetsTotal - sheetsWaived,
  });
}

/** Several projects: the nearest last day that has not yet passed. */
function NextLastDay({ page, hidden }: { readonly page: CampaignDocuments; readonly hidden: boolean }): JSX.Element {
  const next = page.nextDeadline;
  const params = next === null ? {} : { projects: next.projectCodes.join(', '), documents: next.documents };

  return (
    <Fact
      id="next"
      label={t('campaign.att.nextLastDay')}
      value={next === null ? Dash : `${formatDate(next.lastDay)} (${relative(next.daysLeft)})`}
      sub={
        next === null
          ? t('campaign.att.noOpenDeadline')
          : hidden
            ? t('campaign.att.nextDueSub', params)
            : t('campaign.att.nextLastDaySub', params)
      }
    />
  );
}

/** One project: its last day and how many documents are still not approved. */
function SingleLastDay({ project }: { readonly project: CampaignProjectRow }): JSX.Element {
  const notApproved = project.approved === null ? null : project.documents - project.approved;

  return (
    <Fact
      id="next"
      label={t('campaign.lastSubmissionDay')}
      value={
        project.lastDay === null || project.daysLeft === null
          ? t('campaign.deadlineUnknown')
          : `${formatDate(project.lastDay)} — ${relative(project.daysLeft)}`
      }
      sub={
        notApproved === null
          ? t('campaign.att.documentsCount', { count: project.documents })
          : t('campaign.att.singleSub', { count: notApproved, documents: project.documents })
      }
      bad={project.daysLeft !== null && project.daysLeft < 0 && notApproved !== null && notApproved > 0}
    />
  );
}

/** "today" / "N days left" / "N days ago". */
function relative(daysLeft: number): string {
  if (daysLeft === 0) return t('campaign.att.today');

  return daysLeft > 0 ? t('campaign.att.daysLeft', { days: daysLeft }) : t('campaign.att.daysAgo', { days: -daysLeft });
}

/* ------------------------------------------------------------------ filter header */

interface FiltersProps {
  readonly page: CampaignDocuments;
  readonly filter: CampaignDocumentFilter;
  readonly onFilter: (filter: CampaignDocumentFilter) => void;
  readonly projectId: number | null;
  readonly onProject: (projectId: number | null) => void;
  readonly search: string;
  readonly onSearch: (search: string) => void;
  readonly grouping: CampaignGrouping;
  readonly onGrouping: (grouping: CampaignGrouping) => void;
}

/** A chip: a server filter with a counter; tone — only when the counter is > 0 (`L3`). */
interface ChipDef {
  readonly id: CampaignDocumentFilter;
  readonly label: string;
  readonly hint: string;
  readonly count: number | null;
  readonly tone?: 'danger' | 'warning' | undefined;
}

function chipDefs(totals: CampaignDocumentTotals, days: number): readonly ChipDef[] {
  return [
    {
      id: 'Attention',
      label: t('campaign.att.chip.Attention'),
      hint: t('campaign.att.chipHint.Attention'),
      count: totals.attention,
      tone: 'danger',
    },
    {
      id: 'Overdue',
      label: t('campaign.progress.Overdue'),
      hint: t('campaign.att.chipHint.Overdue'),
      count: totals.overdue,
      tone: 'danger',
    },
    {
      id: 'AtRisk',
      label: t('campaign.progress.AtRisk'),
      hint: t('campaign.att.chipHint.AtRisk', { days }),
      count: totals.atRisk,
      tone: 'warning',
    },
    {
      id: 'Rework',
      label: t('campaign.att.chip.Rework'),
      hint: t('campaign.att.chipHint.Rework'),
      count: totals.rework,
      tone: 'danger',
    },
    {
      id: 'OnTrack',
      label: t('campaign.att.chip.OnTrack'),
      hint: t('campaign.att.chipHint.OnTrack', { days }),
      count: totals.onTrack,
    },
    { id: 'Done', label: t('campaign.att.chip.Done'), hint: t('campaign.att.chipHint.Done'), count: totals.done },
    { id: 'All', label: t('campaign.att.chip.All'), hint: t('campaign.att.chipHint.All'), count: totals.documents },
  ];
}

function Filters({
  page,
  filter,
  onFilter,
  projectId,
  onProject,
  search,
  onSearch,
  grouping,
  onGrouping,
}: FiltersProps): JSX.Element {
  const { totals } = page;
  const behind = totals.overdue === null || totals.atRisk === null ? null : totals.overdue + totals.atRisk;

  return (
    <Stack gap="xs">
      {/* ⛔ R-1: classes unknown — no chips at all (the server will not apply the class filter, `filterApplied = false`). */}
      {totals.attention !== null && (
        <Group gap="xs" role="group" aria-label={t('campaign.att.filtersLabel')} data-testid="campaign-chips">
          {chipDefs(totals, page.atRiskDays).map((chip) => {
            const active = chip.id === filter;
            const problem = chip.tone !== undefined && chip.count !== null && chip.count > 0;

            return (
              <Button
                key={chip.id}
                size="xs"
                variant={active ? 'light' : 'default'}
                aria-pressed={active}
                title={chip.hint}
                data-chip={chip.id}
                data-chip-tone={problem ? chip.tone : undefined}
                onClick={() => onFilter(chip.id)}
                rightSection={
                  <Text
                    span
                    size="sm"
                    fw={700}
                    c={problem && chip.tone !== undefined ? toneFills[chip.tone].text : 'inherit'}
                    data-chip-count=""
                  >
                    {chip.count ?? Dash}
                  </Text>
                }
              >
                {chip.label}
              </Button>
            );
          })}
        </Group>
      )}

      <Group gap="sm" align="center">
        <TextInput
          size="xs"
          miw={260}
          type="search"
          aria-label={t('campaign.att.search')}
          placeholder={t('campaign.att.search')}
          value={search}
          onChange={(event) => onSearch(event.currentTarget.value)}
          data-testid="campaign-search"
        />
        {page.projects.length > 1 && (
          <Select
            size="xs"
            miw={260}
            aria-label={t('campaign.att.project')}
            data-testid="campaign-project"
            value={projectId === null ? 'all' : String(projectId)}
            allowDeselect={false}
            data={[
              { value: 'all', label: t('campaign.att.allProjects', { count: page.projects.length }) },
              ...page.projects.map((project) => ({
                value: String(project.projectId),
                label: `${project.projectCode} — ${localized(project.nameL10n)}`,
              })),
            ]}
            onChange={(value) => onProject(value === null || value === 'all' ? null : Number(value))}
          />
        )}
        <Group gap="xs" align="center">
          <Text size="sm" c="dimmed">
            {t('campaign.att.groupBy')}
          </Text>
          <SegmentedControl
            size="xs"
            value={grouping}
            onChange={(value) => onGrouping(value as CampaignGrouping)}
            data-testid="campaign-grouping"
            data={[
              { value: 'project', label: t('campaign.att.group.project') },
              { value: 'template', label: t('campaign.att.group.template') },
              { value: 'actor', label: t('campaign.att.group.actor') },
            ]}
          />
        </Group>
        {totals.attention !== null && behind !== null && (
          <Text size="xs" c="dimmed" data-testid="campaign-chip-note">
            {t('campaign.att.chipNote', {
              attention: totals.attention,
              behind,
              rework: totals.attention - behind,
            })}
          </Text>
        )}
      </Group>
    </Stack>
  );
}

/* ------------------------------------------------------------------ flow band */

const Stages: readonly SheetStage[] = ['Rejected', 'Draft', 'Submitted', 'Approved'];

/** The sheet state word — the same string as the badge (`status.sheet.*`). Keys — literals (catalog guard). */
function stageLabel(stage: SheetStage): string {
  switch (stage) {
    case 'Rejected':
      return t(statusKey('sheet', 'Rejected'));
    case 'Draft':
      return t(statusKey('sheet', 'Draft'));
    case 'Submitted':
      return t(statusKey('sheet', 'Submitted'));
    case 'Approved':
      return t(statusKey('sheet', 'Approved'));
  }
}

/** The stage's "whose turn" label. Keys — literals (catalog guard). */
function stageWho(stage: SheetStage): string {
  switch (stage) {
    case 'Rejected':
      return t('campaign.att.flow.rejected');
    case 'Draft':
      return t('campaign.att.flow.draft');
    case 'Submitted':
      return t('campaign.att.flow.submitted');
    case 'Approved':
      return t('campaign.att.flow.approved');
  }
}

/**
 * "Where sheets are needed": a band and stage buttons. A click on a stage — a server filter of documents that have sheets in this state;
 * a repeated click returns the default chip.
 *
 * ⚠ State words — the same strings as the sheet state badge (`status.sheet.*`). Red — only rejected and only > 0.
 */
function FlowBar({
  totals,
  filter,
  onFilter,
}: {
  readonly totals: CampaignDocumentTotals;
  readonly filter: CampaignDocumentFilter;
  readonly onFilter: (filter: CampaignDocumentFilter) => void;
}): JSX.Element | null {
  const counts: Readonly<Record<SheetStage, number | null>> = {
    Rejected: totals.sheetsRejected,
    Draft: totals.sheetsDraft,
    Submitted: totals.sheetsSubmitted,
    Approved: totals.sheetsApproved,
  };
  if (Stages.some((stage) => counts[stage] === null)) return null;

  const total = Stages.reduce((sum, stage) => sum + (counts[stage] ?? 0), 0);

  return (
    <Stack gap="xs" data-testid="campaign-flow">
      <Group gap="sm" align="baseline">
        <Title order={4}>{t('campaign.att.flowTitle', { total })}</Title>
        <Text size="sm" c="dimmed">
          {t('campaign.att.flowHint')}
        </Text>
      </Group>
      <div
        className="ecr-campaign-fbar"
        role="img"
        aria-label={Stages.map((stage) => `${stageLabel(stage)} ${String(counts[stage])}`).join(', ')}
      >
        {Stages.map((stage) => {
          const n = counts[stage] ?? 0;
          if (n === 0) return null;

          return (
            <div key={stage} className={stage} style={{ flex: n }} title={`${stageLabel(stage)}: ${String(n)}`}>
              {n / Math.max(total, 1) > 0.04 ? n : ''}
            </div>
          );
        })}
      </div>
      <div className="ecr-campaign-stages">
        {Stages.map((stage) => {
          const n = counts[stage] ?? 0;
          const target = stageFilter(stage);
          const className = stage === 'Rejected' && n > 0 ? 'ecr-campaign-stage bad' : 'ecr-campaign-stage';
          const content = (
            <>
              <Group gap="xs" wrap="nowrap">
                <span className={`ecr-campaign-sw ${stage}`} />
                <Text span size="sm" fw={600}>
                  {stageLabel(stage)}
                </Text>
              </Group>
              <span className="n" data-stage-count="">
                {n}{' '}
                <Text span size="xs" c="dimmed" fw={400}>
                  {t('campaign.att.flowOf', { total })}
                </Text>
              </span>
              <Text span size="xs" c="dimmed">
                {stageWho(stage)}
              </Text>
            </>
          );

          return target === null ? (
            <div key={stage} className={className} data-stage={stage}>
              {content}
            </div>
          ) : (
            <button
              key={stage}
              type="button"
              className={className}
              data-stage={stage}
              aria-pressed={filter === target}
              onClick={() => onFilter(filter === target ? 'Attention' : target)}
            >
              {content}
            </button>
          );
        })}
      </div>
      {totals.sheetsWaived !== null && totals.sheetsWaived > 0 && (
        <Text size="xs" c="dimmed" data-campaign-waived={totals.sheetsWaived}>
          {t('campaign.waivedSheets', { count: totals.sheetsWaived })}
        </Text>
      )}
    </Stack>
  );
}

/** R-1: classes and states are hidden — an explanation instead of zeros. */
function HiddenBlock(): JSX.Element {
  return (
    <Banner tone="info" testId="campaign-hidden" title={t('campaign.att.hiddenTitle')} text={t('campaign.att.hiddenHint')} />
  );
}

/* ------------------------------------------------------------------ list */

function DocumentList({
  page,
  periodKey,
  grouping,
  filter,
  searching,
}: {
  readonly page: CampaignDocuments;
  readonly periodKey: number | null;
  readonly grouping: CampaignGrouping;
  readonly filter: CampaignDocumentFilter;
  readonly searching: boolean;
}): JSX.Element {
  if (page.items.length === 0) {
    const nothing = filter === 'Attention' && !searching && page.filterApplied;

    return (
      <Stack gap="xs" align="center" py="lg" data-testid="campaign-list-empty">
        <Title order={4}>{nothing ? t('campaign.att.nothingNeedsAttention') : t('campaign.att.noMatch')}</Title>
        <Text size="sm" c="dimmed">
          {nothing ? t('campaign.att.nothingNeedsAttentionHint') : t('campaign.att.noMatchHint')}
        </Text>
      </Stack>
    );
  }

  const groups = groupRows(page, grouping);
  const multi = page.projects.length > 1;
  // One project and grouping by project — no section header: the project context is already in the verdict.
  const headless = grouping === 'project' && !multi;

  return (
    <Stack gap="sm" data-testid="campaign-list">
      {groups.map((group) => (
        <section
          key={group.key}
          className={`ecr-campaign-section ${sectionTone(group)}`}
          data-group={group.key}
          aria-label={groupTitle(group)}
        >
          {!headless && <SectionHead group={group} />}
          <DataTable<CampaignDocumentRow>
            columns={columns(periodKey, multi && grouping !== 'project')}
            rows={group.rows}
            rowKey={(row) => String(row.documentId)}
          />
        </section>
      ))}
    </Stack>
  );
}

/** Section left edge: red if there are overdue ones, yellow — at risk (`L3`). */
function sectionTone(group: CampaignGroup): string {
  if (group.overdue > 0) return 'bad';
  if (group.atRisk > 0) return 'warn';
  return '';
}

function groupTitle(group: CampaignGroup): string {
  switch (group.kind) {
    case 'project':
      return group.project === null ? group.key : `${group.project.projectCode} — ${localized(group.project.nameL10n)}`;
    case 'template':
      return group.templateName === null ? t('campaign.att.noTemplate') : localized(group.templateName);
    case 'actor':
      return actorTitle(group);
  }
}

function actorTitle(group: CampaignGroup): string {
  if (group.actor === 'DataEntry') return t('campaign.att.actor.DataEntry');
  if (group.actor === 'Approver') return t('campaign.att.actor.Approver');
  if (group.actor === 'None') return t('campaign.att.actor.None');
  return Dash;
}

function SectionHead({ group }: { readonly group: CampaignGroup }): JSX.Element {
  const project = group.kind === 'project' ? group.project : null;

  return (
    <div className="ecr-campaign-section-h">
      <Stack gap="0">
        <Text fw={600}>{groupTitle(group)}</Text>
        {group.kind === 'actor' && group.names.length > 0 && (
          <Text size="xs" c="dimmed" data-group-names="">
            {group.names.join(', ')}
          </Text>
        )}
        {group.kind === 'actor' && (group.actor === 'DataEntry' || group.actor === 'Approver') && (
          <Text size="xs" c="dimmed">
            {group.actor === 'DataEntry' ? t('campaign.att.actorHint.DataEntry') : t('campaign.att.actorHint.Approver')}
          </Text>
        )}
      </Stack>
      {project !== null && (
        <>
          <Kv label={t('campaign.lastSubmissionDay')}>
            {project.lastDay === null || project.daysLeft === null ? (
              t('campaign.deadlineUnknown')
            ) : (
              <>
                <b className={project.overdue !== null && project.overdue > 0 ? 'ecr-campaign-bad' : undefined}>
                  {formatDate(project.lastDay)}
                </b>
                {` · ${relative(project.daysLeft)}`}
              </>
            )}
          </Kv>
          <Kv label={t('campaign.att.behind')}>
            <b data-section-behind="">
              {project.overdue === null || project.atRisk === null
                ? Dash
                : t('campaign.att.ofDocuments', {
                    count: project.overdue + project.atRisk,
                    documents: project.documents,
                  })}
            </b>
          </Kv>
          <Kv label={t('campaign.att.approved')}>
            {project.approved === null
              ? Dash
              : t('campaign.att.ofDocuments', { count: project.approved, documents: project.documents })}
          </Kv>
          <Kv label={t('campaign.att.windowEnds')}>{formatDate(project.windowLastDay)}</Kv>
        </>
      )}
      <Kv label={t('campaign.att.shownHere')}>
        <b data-section-shown="">{group.rows.length}</b>
      </Kv>
    </div>
  );
}

function Kv({ label, children }: { readonly label: string; readonly children: ReactNode }): JSX.Element {
  return (
    <div className="ecr-campaign-kv">
      <span>{label}</span>
      <span>{children}</span>
    </div>
  );
}

/* ------------------------------------------------------------------ columns */

/**
 * Document row columns.
 *
 * ⚠ Column sorting is disabled: the "worst first" order is the server's, while the client has only a page; a re-sorted
 * page would pass itself off as the whole list.
 */
function columns(periodKey: number | null, showProject: boolean): readonly DataTableColumn<CampaignDocumentRow>[] {
  return [
    {
      key: 'document',
      label: t('campaign.att.col.document'),
      sortable: false,
      render: (row) => <DocumentName row={row} showProject={showProject} />,
    },
    {
      key: 'status',
      label: t('campaign.att.col.status'),
      sortable: false,
      render: (row) => (row.attention === null ? Dash : <AttentionBadge attention={row.attention} />),
    },
    {
      key: 'why',
      label: t('campaign.att.col.why'),
      sortable: false,
      render: (row) => <Why row={row} />,
    },
    {
      key: 'nextStep',
      label: t('campaign.att.col.nextStep'),
      sortable: false,
      render: (row) => <NextStep row={row} />,
    },
    {
      key: 'action',
      label: t('campaign.att.col.action'),
      sortable: false,
      render: (row) => <OpenAction row={row} periodKey={periodKey} />,
    },
  ];
}

function DocumentName({
  row,
  showProject,
}: {
  readonly row: CampaignDocumentRow;
  readonly showProject: boolean;
}): JSX.Element {
  const name = row.nameL10n === null ? '' : localized(row.nameL10n);
  const parts = [row.documentCode];
  if (showProject) parts.push(row.projectCode);
  if (row.ownLastDay && row.lastDay !== null && row.daysLeft !== null) {
    parts.push(t('campaign.att.ownLastDay', { date: formatDate(row.lastDay), relative: relative(row.daysLeft) }));
  }

  return (
    <Stack gap="0">
      <Text size="sm">{name.length > 0 ? name : row.documentCode}</Text>
      <Text size="xs" c="dimmed" data-doc-sub="">
        {parts.join(' · ')}
      </Text>
    </Stack>
  );
}

/** Attention class label. Keys — literals. */
function attentionLabel(attention: CampaignAttention): string {
  switch (attention) {
    case 'Overdue':
      return t('campaign.progress.Overdue');
    case 'AtRisk':
      return t('campaign.progress.AtRisk');
    case 'Rework':
      return t('campaign.att.chip.Rework');
    case 'OnTrack':
      return t('campaign.att.chip.OnTrack');
    case 'Done':
      return t('campaign.progress.Done');
  }
}

function AttentionBadge({ attention }: { readonly attention: CampaignAttention }): JSX.Element {
  const tone = attentionTone(attention);
  const fill = toneFills[tone];

  return (
    <Badge
      size="sm"
      miw="fit-content"
      variant="default"
      bg={fill.bg}
      c={fill.text}
      data-attention={attention}
      data-status-tone={tone}
    >
      {attentionLabel(attention)}
    </Badge>
  );
}

/** "Why": facts from sheet states; rejected — in red. R-1 — "—". */
function Why({ row }: { readonly row: CampaignDocumentRow }): JSX.Element {
  if (row.draft === null || row.submitted === null || row.rejected === null || row.approved === null) {
    return <Text span>{Dash}</Text>;
  }

  const parts: JSX.Element[] = [];
  if (row.rejected > 0) {
    parts.push(
      <span key="rejected" className="ecr-campaign-bad">
        {t('campaign.att.why.rejected', { count: row.rejected })}
      </span>,
    );
  }
  if (row.draft > 0) {
    parts.push(
      <span key="draft">
        {row.returned !== null && row.returned > 0
          ? t('campaign.att.why.draftReturned', { count: row.draft, returned: row.returned })
          : t('campaign.att.why.draft', { count: row.draft })}
      </span>,
    );
  }
  if (row.submitted > 0) {
    parts.push(
      <span key="submitted">
        {row.waitingDays === null
          ? t('campaign.att.why.submitted', { count: row.submitted })
          : t('campaign.att.why.submittedWaiting', { count: row.submitted, days: row.waitingDays })}
      </span>,
    );
  }
  if (parts.length === 0) {
    parts.push(
      <span key="none">
        {row.approved > 0 || (row.waived ?? 0) > 0 ? t('campaign.att.why.allApproved') : t('campaign.att.why.noSheets')}
      </span>,
    );
  }

  return (
    <Text span size="sm" data-why="">
      {parts.flatMap((part, index) => (index === 0 ? [part] : [<span key={`sep-${String(index)}`}> · </span>, part]))}
    </Text>
  );
}

/** Who must act: names and role (B2). */
function NextStep({ row }: { readonly row: CampaignDocumentRow }): JSX.Element {
  const step = row.nextStep;
  if (step === null || step.actor === 'None') return <Text span>{Dash}</Text>;

  const role = step.actor === 'DataEntry' ? t('campaign.att.actor.DataEntry') : t('campaign.att.actor.Approver');
  const names = step.names.join(', ') + (step.namesTruncated ? ` ${t('campaign.att.namesMore')}` : '');

  return (
    <Stack gap="0" data-next-step={step.actor}>
      <Text size="sm">{names.length > 0 ? names : Dash}</Text>
      <Text size="xs" c="dimmed">
        {role}
      </Text>
    </Stack>
  );
}

/**
 * "Open document" or a disabled "No access" with a reason (B4).
 *
 * ⛔ Without the right to open, the button does not lead to a 403: the campaign right is not a project grant (`Q15-07`).
 */
function OpenAction({
  row,
  periodKey,
}: {
  readonly row: CampaignDocumentRow;
  readonly periodKey: number | null;
}): JSX.Element {
  if (!row.canOpen) {
    return (
      <Tooltip label={t('campaign.att.noAccessHint')} multiline w={280} withArrow>
        <Button
          size="xs"
          variant="default"
          data-disabled
          aria-disabled="true"
          title={t('campaign.att.noAccessHint')}
          data-no-access=""
          onClick={(event) => event.preventDefault()}
        >
          {t('campaign.att.noAccess')}
        </Button>
      </Tooltip>
    );
  }

  const href =
    periodKey === null
      ? `/documents/${String(row.documentId)}`
      : `/documents/${String(row.documentId)}?${monthQuery(periodKey)}`;

  return (
    <Button component={Link} to={href} size="xs" variant="default" data-open-document="">
      {t('campaign.att.open')}
    </Button>
  );
}

/* ------------------------------------------------------------------ collapsed */

/** "Not shown: N on track · M approved — Show on track / Show all". Only on the default chip. */
function FoldedNote({
  page,
  filter,
  onFilter,
}: {
  readonly page: CampaignDocuments;
  readonly filter: CampaignDocumentFilter;
  readonly onFilter: (filter: CampaignDocumentFilter) => void;
}): JSX.Element | null {
  const { totals } = page;
  if (filter !== 'Attention' || totals.onTrack === null || totals.done === null) return null;

  return (
    <div className="ecr-campaign-more" data-testid="campaign-folded">
      <span>{t('campaign.att.folded', { onTrack: totals.onTrack, done: totals.done })}</span>
      <Button size="xs" variant="default" onClick={() => onFilter('OnTrack')}>
        {t('campaign.att.showOnTrack')}
      </Button>
      <Button size="xs" variant="subtle" onClick={() => onFilter('All')}>
        {t('campaign.att.showAll', { count: totals.documents })}
      </Button>
    </div>
  );
}
