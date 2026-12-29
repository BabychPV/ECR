import { createContext, useCallback, useContext, useMemo, useState, type JSX } from 'react';
import { Badge, Group, List, SegmentedControl, Stack, Switch, Text, TextInput, Title, VisuallyHidden } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import type { TemplateSummary } from '@/api/types';
import { templatesListQuery } from '@/features/templates/templateQueries';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { joinedError } from '@/shared/ui/failedRead';
import { Banner } from '@/shared/ui/Banner';
import { ConfirmModal } from '@/shared/ui/ConfirmModal';
import { DetailDrawer, useDetailPanel } from '@/shared/ui/DetailDrawer';
import { showApiError, showDone } from '@/shared/ui/notify';
import { PageHeader } from '@/shared/ui/PageHeader';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { t } from '@/shared/i18n';
import {
  useDependencyGraph,
  useDocumentSources,
  useSwitchSource,
  type DocumentSource,
  type SourceChange,
} from '@/features/dependencyGraph/api';
import { buildDiagramModel, type DiagramLink } from '@/features/dependencyGraph/diagramModel';
import { CollectedBlock } from '@/features/dependencyGraph/CollectedBlock';
import { DependencyDiagram, matchesQuery, type DiagramSelection } from '@/features/dependencyGraph/DependencyDiagram';
import {
  buildGraphView,
  type GraphView,
  type ReadLink,
  type TemplateView,
} from '@/features/dependencyGraph/graphView';

/** Template names by code (B-15): Name (CODE) instead of a bare code; without a name — the code. */
const NamesContext = createContext<ReadonlyMap<string, string>>(new Map());

function useTemplateLabel(): (code: string) => string {
  const names = useContext(NamesContext);

  return (code) => {
    const name = names.get(code);

    return name === undefined ? code : `${name} (${code})`;
  };
}

/** Months 1…12 from the bit mask of the edge scope (`PeriodScope.MonthMask`). */
export function monthsOfMask(mask: number): string {
  const months: number[] = [];

  for (let month = 1; month <= 12; month += 1) {
    if ((mask & (1 << month)) !== 0) months.push(month);
  }

  return months.join(', ');
}

/** Label of the edge scope by period. */
export function scopeLabel(link: ReadLink['link']): string {
  if (link.scope === 'month') return t('dependencyGraph.scope.month');
  if (link.scope === 'year') {
    return link.monthMask === 0
      ? t('dependencyGraph.scope.year')
      : t('dependencyGraph.scope.months', { months: monthsOfMask(link.monthMask) });
  }

  return t('dependencyGraph.scope.all');
}

/** Label of the evidence source (known — from the catalog; unknown — as it came, it is a server service word). */
function evidenceSourceLabel(source: string): string {
  switch (source) {
    case 'formulaDependency':
      return t('dependencyGraph.evidence.formulaDependency');
    case 'ast':
      return t('dependencyGraph.evidence.ast');
    case 'lookupColumn':
      return t('dependencyGraph.evidence.lookupColumn');
    default:
      return source;
  }
}

/** Label of the build remark (known — from the catalog; unknown — a server service word). */
function diagnosticLabel(key: string): string {
  switch (key) {
    case 'cycle':
      return t('dependencyGraph.diagnostic.cycle');
    case 'astFallback':
      return t('dependencyGraph.diagnostic.astFallback');
    case 'parseFailed':
      return t('dependencyGraph.diagnostic.parseFailed');
    case 'unknownRegistry':
      return t('dependencyGraph.diagnostic.unknownRegistry');
    default:
      return key;
  }
}

/** The change the person is asked to confirm. */
interface PendingChange {
  readonly change: SourceChange;
  readonly source: DocumentSource;
  readonly consequences: readonly string[];
  readonly danger: boolean;
}

function describeChange(change: SourceChange, source: DocumentSource): PendingChange {
  if (change.kind === 'state') {
    const toApproved = change.sourceState === 'approvedOnly';

    return {
      change,
      source,
      danger: false,
      consequences: [t(toApproved ? 'dependencyGraph.confirm.approvedOnly' : 'dependencyGraph.confirm.any')],
    };
  }

  return {
    change,
    source,
    danger: !change.recalculateDependents,
    consequences: [t(change.recalculateDependents ? 'dependencyGraph.confirm.recalcOn' : 'dependencyGraph.confirm.recalcOff')],
  };
}

interface ControlsProps {
  readonly source: DocumentSource;
  readonly busy: boolean;
  readonly onRequest: (pending: PendingChange) => void;
}

/** Direct-link source toggles: the gate state and «recalculate dependents». */
function SourceControls({ source, busy, onRequest }: ControlsProps): JSX.Element {
  return (
    <Stack gap="xs" data-testid={`source-controls-${String(source.templateId)}`}>
      <SegmentedControl
        size="xs"
        aria-label={t('dependencyGraph.state.label', { code: source.templateCode })}
        value={source.sourceState}
        disabled={busy}
        data={[
          { value: 'any', label: t('dependencyGraph.state.any') },
          { value: 'approvedOnly', label: t('dependencyGraph.state.approvedOnly') },
        ]}
        onChange={(value) => {
          if (value === source.sourceState) return;

          onRequest(
            describeChange(
              { kind: 'state', templateId: source.templateId, sourceState: value === 'approvedOnly' ? 'approvedOnly' : 'any' },
              source,
            ),
          );
        }}
      />
      <Switch
        size="sm"
        label={t('dependencyGraph.flag.recalculateDependents')}
        description={t('dependencyGraph.flag.recalculateDependents.hint')}
        checked={source.recalculateDependents}
        disabled={busy}
        onChange={(event) =>
          onRequest(
            describeChange(
              { kind: 'flags', templateId: source.templateId, recalculateDependents: event.currentTarget.checked },
              source,
            ),
          )
        }
      />
    </Stack>
  );
}

function SourceBlock({
  template,
  source,
  busy,
  onRequest,
}: {
  readonly template: TemplateView;
  readonly source: DocumentSource | undefined;
  readonly busy: boolean;
  readonly onRequest: (pending: PendingChange) => void;
}): JSX.Element | null {
  const label = useTemplateLabel();
  if (template.consumerCodes.length === 0 && source === undefined) return null;

  return (
    <Stack gap="xs" data-testid={`source-${String(template.id)}`}>
      <Text size="sm" fw={600}>
        {t('dependencyGraph.source')}
      </Text>
      <Text size="xs" c="dimmed">
        {template.consumerCodes.length === 0
          ? t('dependencyGraph.source.noConsumers')
          : t('dependencyGraph.source.consumers', { consumers: template.consumerCodes.map(label).join(', ') })}
      </Text>
      {source === undefined ? null : <SourceControls source={source} busy={busy} onRequest={onRequest} />}
    </Stack>
  );
}

function ReadsBlock({
  reads,
  openEvidence = false,
}: {
  readonly reads: readonly ReadLink[];
  /** Arrow details: «Proven by» is expanded right away — the person clicked exactly this link. */
  readonly openEvidence?: boolean;
}): JSX.Element | null {
  const label = useTemplateLabel();
  if (reads.length === 0) return null;

  return (
    <Stack gap="xs">
      <Text size="sm" fw={600}>
        {t('dependencyGraph.reads')}
      </Text>
      <List listStyleType="none" spacing="sm" withPadding={false}>
        {reads.map((read) => (
          <List.Item key={`${String(read.link.consumerTemplateId)}-${String(read.link.sourceTemplateId)}`}>
            <Group gap="xs" wrap="wrap">
              <Text size="sm">
                {t('dependencyGraph.reads.from', { source: label(read.sourceCode) })}
              </Text>
              <Badge variant="light" color="gray" size="sm">
                {scopeLabel(read.link)}
              </Badge>
              {read.link.viaTemplateFormula ? (
                <Badge variant="outline" color="gray" size="sm">
                  {t('dependencyGraph.via.formula')}
                </Badge>
              ) : null}
              {read.link.viaMethodology ? (
                <Badge variant="outline" color="gray" size="sm">
                  {t('dependencyGraph.via.methodology')}
                </Badge>
              ) : null}
            </Group>
            <details open={openEvidence}>
              <summary>{t('dependencyGraph.evidence.summary')}</summary>
              <Stack gap="xs" mt="xs">
                {read.formulaEvidence.length > 0 ? (
                  <List size="xs" spacing="xs">
                    {read.formulaEvidence.map((evidence) => (
                      <List.Item key={`${evidence.source}-${String(evidence.id)}-${evidence.detail ?? ''}`}>
                        {evidenceSourceLabel(evidence.source)}
                        {evidence.detail === null || evidence.detail === undefined ? '' : ` · ${evidence.detail}`}
                      </List.Item>
                    ))}
                  </List>
                ) : null}
                {read.formulaTotal > read.formulaEvidence.length ? (
                  <Text size="xs" c="dimmed">
                    {t('dependencyGraph.evidence.more', { count: read.formulaTotal - read.formulaEvidence.length })}
                  </Text>
                ) : null}
                {read.methodologies.length > 0 ? (
                  <List size="xs" spacing="xs">
                    {read.methodologies.map((methodology) => (
                      <List.Item key={methodology.code}>
                        {methodology.direct
                          ? t('dependencyGraph.evidence.methodologyDirect', {
                              code: methodology.code,
                              formulas: methodology.formulas.join(', '),
                            })
                          : t('dependencyGraph.evidence.methodologyResult', {
                              code: methodology.code,
                              via: methodology.via ?? '',
                            })}
                      </List.Item>
                    ))}
                  </List>
                ) : null}
                {read.formulaEvidence.length === 0 && read.methodologies.length === 0 ? (
                  <Text size="xs" c="dimmed">
                    {t('dependencyGraph.evidence.none')}
                  </Text>
                ) : null}
              </Stack>
            </details>
          </List.Item>
        ))}
      </List>
    </Stack>
  );
}

/** Value of `?panel=`: template details (`t-<id>`) or arrow details (`l-<source>-<consumer>`). */
function parsePanel(panel: string | null): DiagramSelection | null {
  if (panel === null) return null;
  const template = /^t-(\d+)$/.exec(panel);
  if (template !== null) return { kind: 'template', id: Number(template[1]) };
  const link = /^l-(\d+-\d+)$/.exec(panel);

  return link === null ? null : { kind: 'link', key: link[1] as string };
}

const templatePanel = (id: number): string => `t-${String(id)}`;
const linkPanel = (key: string): string => `l-${key}`;

/** How the consumer reads the source — short, for the arrow text. */
function howLabel(read: ReadLink): string {
  return [
    scopeLabel(read.link),
    ...(read.link.viaTemplateFormula ? [t('dependencyGraph.via.formula')] : []),
    ...(read.link.viaMethodology ? [t('dependencyGraph.via.methodology')] : []),
  ].join(', ');
}

/** Template details: level, source with toggles, what it reads and how it is proven. */
function TemplateDetails({
  template,
  source,
  busy,
  onRequest,
}: {
  readonly template: TemplateView;
  readonly source: DocumentSource | undefined;
  readonly busy: boolean;
  readonly onRequest: (pending: PendingChange) => void;
}): JSX.Element {
  return (
    <Stack gap="md" data-testid={`template-${template.code}`}>
      <Text size="sm" c="dimmed">
        {t('dependencyGraph.level', { level: template.level + 1 })}
        {' · '}
        {template.level === 0 ? t('dependencyGraph.level.first') : t('dependencyGraph.level.next')}
      </Text>
      <SourceBlock template={template} source={source} busy={busy} onRequest={onRequest} />
      <ReadsBlock reads={template.reads} />
      <CollectedBlock items={template.collectedFrom} />
      {template.consumerCodes.length === 0 && source === undefined && template.reads.length === 0 && template.collectedFrom.length === 0 ? (
        <Text size="sm" c="dimmed">
          {t('dependencyGraph.noLinks')}
        </Text>
      ) : null}
    </Stack>
  );
}

/** Arrow details: how the consumer reads the source, how it is proven, and the source's own toggles. */
function LinkDetails({
  link,
  source,
  sourceTemplate,
  busy,
  onRequest,
}: {
  readonly link: DiagramLink;
  readonly source: DocumentSource | undefined;
  readonly sourceTemplate: TemplateView;
  readonly busy: boolean;
  readonly onRequest: (pending: PendingChange) => void;
}): JSX.Element {
  return (
    <Stack gap="md" data-testid={`link-${link.key}`}>
      <ReadsBlock reads={[link.read]} openEvidence />
      <SourceBlock template={sourceTemplate} source={source} busy={busy} onRequest={onRequest} />
    </Stack>
  );
}

function GraphBody({
  view,
  sources,
}: {
  readonly view: GraphView;
  readonly sources: ReadonlyMap<number, DocumentSource>;
}): JSX.Element {
  const label = useTemplateLabel();
  const names = useContext(NamesContext);
  const toggle = useSwitchSource();
  const [pending, setPending] = useState<PendingChange | null>(null);
  const [search, setSearch] = useState('');
  const [onlyLinked, setOnlyLinked] = useState(false);
  const query = useDebouncedFilter(search.trim().toLowerCase());
  const [panel, setPanel] = useDetailPanel();

  const model = useMemo(() => buildDiagramModel(view), [view]);
  const selection = parsePanel(panel);
  const nameOf = useCallback((code: string): string | undefined => names.get(code), [names]);

  const found = useMemo(() => {
    if (query === '') return 0;
    const pool = onlyLinked ? model.linked : [...model.linked, ...model.unlinked];

    return pool.filter((tpl) => matchesQuery(tpl, names.get(tpl.code), query)).length;
  }, [query, onlyLinked, model, names]);

  const unlinked = useMemo(
    () => (query === '' ? model.unlinked : model.unlinked.filter((tpl) => matchesQuery(tpl, names.get(tpl.code), query))),
    [model.unlinked, query, names],
  );

  const confirm = (): void => {
    if (pending === null) return;

    toggle.mutate(pending.change, {
      onSuccess: () => {
        setPending(null);
        showDone(t('dependencyGraph.saved'));
      },
      onError: (error) => {
        setPending(null);
        showApiError(error);
      },
    });
  };

  const openTemplate = (id: number): void => setPanel(templatePanel(id));
  const openLink = (key: string): void => setPanel(linkPanel(key));

  const selectedTemplate = selection?.kind === 'template' ? model.byId.get(selection.id) : undefined;
  const selectedLink = selection?.kind === 'link' ? model.links.find((l) => l.key === selection.key) : undefined;
  const linkSource = selectedLink === undefined ? undefined : model.byId.get(selectedLink.sourceId);
  const linkConsumer = selectedLink === undefined ? undefined : model.byId.get(selectedLink.consumerId);

  return (
    <Stack gap="lg">
      {view.cycles.length > 0 ? (
        <Banner
          tone="warning"
          testId="dependency-graph-cycles"
          title={t('dependencyGraph.cycles.title')}
          text={
            <>
              <Text size="sm">{t('dependencyGraph.cycles.text')}</Text>
              <List size="sm" mt="xs">
                {view.cycles.map((cycle) => (
                  <List.Item key={cycle.codes.join('|')}>{cycle.codes.map(label).join(' ⇄ ')}</List.Item>
                ))}
              </List>
            </>
          }
        />
      ) : null}

      {/* B-15: with no link at all the «graph» is only the «No links» group; we explain why nothing is connected. */}
      {view.linkCount === 0 ? (
        <Banner tone="info" testId="dependency-graph-no-links" title={t('dependencyGraph.noLinksPage')} />
      ) : null}

      {view.truncated ? (
        <Banner tone="info" testId="dependency-graph-truncated" title={t('dependencyGraph.truncated')} />
      ) : null}

      {view.diagnostics.length > 0 ? (
        <section aria-labelledby="dependency-graph-diagnostics">
          <Title order={2} size="h3" id="dependency-graph-diagnostics">
            {t('dependencyGraph.diagnostics')}
          </Title>
          <List size="sm" mt="xs" data-testid="dependency-graph-diagnostics">
            {view.diagnostics.map((diagnostic) => (
              <List.Item key={`${diagnostic.key}-${diagnostic.detail}`}>
                {diagnosticLabel(diagnostic.key)}
                {` · ${diagnostic.detail}`}
              </List.Item>
            ))}
          </List>
        </section>
      ) : null}

      <div className="ecr-dg-toolbar">
        <TextInput
          label={t('dependencyGraph.search.label')}
          placeholder={t('dependencyGraph.search.placeholder')}
          value={search}
          onChange={(event) => setSearch(event.currentTarget.value)}
          miw={260}
          data-testid="dependency-graph-search"
        />
        <Switch
          label={t('dependencyGraph.onlyLinked')}
          checked={onlyLinked}
          onChange={(event) => setOnlyLinked(event.currentTarget.checked)}
          mb="xs"
          data-testid="dependency-graph-only-linked"
        />
        {query === '' ? null : (
          <Text size="sm" c="dimmed" mb="xs" role="status" data-testid="dependency-graph-found">
            {found === 0 ? t('dependencyGraph.search.none') : t('dependencyGraph.search.found', { count: found })}
          </Text>
        )}
        {model.links.length === 0 ? null : (
          <div className="ecr-dg-legend" aria-hidden="true">
            <span className="ecr-dg-edge">
              <svg width="28" height="8">
                <line x1="0" y1="4" x2="28" y2="4" className="ecr-dg-edge-line" />
              </svg>
              {t('dependencyGraph.via.formula')}
            </span>
            <span className="ecr-dg-edge" data-dashed="true">
              <svg width="28" height="8">
                <line x1="0" y1="4" x2="28" y2="4" className="ecr-dg-edge-line" />
              </svg>
              {t('dependencyGraph.via.methodology')}
            </span>
          </div>
        )}
      </div>

      {model.linked.length > 0 ? (
        <DependencyDiagram
          model={model}
          sources={sources}
          nameOf={nameOf}
          scopeLabel={scopeLabel}
          query={query}
          selection={selection}
          onOpenTemplate={openTemplate}
          onOpenLink={openLink}
        />
      ) : null}

      {onlyLinked || model.unlinked.length === 0 ? null : (
        <section aria-labelledby="dependency-graph-unlinked" data-testid="dependency-graph-unlinked">
          <Title order={2} size="h4" id="dependency-graph-unlinked">
            {t('dependencyGraph.unlinked.title', { count: model.unlinked.length })}
          </Title>
          <Text size="sm" c="dimmed" mb="xs">
            {t('dependencyGraph.unlinked.hint')}
          </Text>
          <div className="ecr-dg-unlinked">
            {unlinked.map((tpl) => {
              const name = names.get(tpl.code);
              const selected = selection?.kind === 'template' && selection.id === tpl.id;

              return (
                <button
                  key={tpl.id}
                  type="button"
                  className="ecr-dg-chip"
                  data-testid={`dg-node-${tpl.code}`}
                  data-template-id={tpl.id}
                  data-selected={selected ? 'true' : 'false'}
                  aria-haspopup="dialog"
                  title={name === undefined ? tpl.code : `${name} (${tpl.code})`}
                  onClick={() => openTemplate(tpl.id)}
                >
                  <span className="ecr-dg-chip-name">{name ?? tpl.code}</span>
                  {name === undefined ? null : <span className="ecr-dg-chip-code">{tpl.code}</span>}
                </button>
              );
            })}
          </div>
        </section>
      )}

      {/* Text alternative of the diagram for the screen reader: each arrow is one line. */}
      {model.links.length === 0 ? null : (
        <VisuallyHidden>
          <section aria-labelledby="dependency-graph-text">
            <h2 id="dependency-graph-text">{t('dependencyGraph.textList.title')}</h2>
            <ul data-testid="dependency-graph-text-list">
              {model.links.map((link) => (
                <li key={link.key}>
                  {t('dependencyGraph.textList.item', {
                    source: label(link.read.sourceCode),
                    consumer: label((model.byId.get(link.consumerId) as TemplateView).code),
                    how: howLabel(link.read),
                  })}
                </li>
              ))}
            </ul>
          </section>
        </VisuallyHidden>
      )}

      {selectedTemplate !== undefined && panel !== null ? (
        <DetailDrawer
          panelId={panel}
          title={names.get(selectedTemplate.code) ?? selectedTemplate.code}
          subtitle={names.has(selectedTemplate.code) ? selectedTemplate.code : undefined}
          badge={
            selectedTemplate.onCycle ? (
              <Badge color="statusWarning" variant="light">
                {t('dependencyGraph.onCycle')}
              </Badge>
            ) : undefined
          }
          closeLabel={t('dependencyGraph.details.close')}
          closeOnEscape={pending === null}
          size="lg"
        >
          <TemplateDetails
            template={selectedTemplate}
            source={sources.get(selectedTemplate.id)}
            busy={toggle.isPending}
            onRequest={setPending}
          />
        </DetailDrawer>
      ) : null}

      {selectedLink !== undefined && linkSource !== undefined && linkConsumer !== undefined && panel !== null ? (
        <DetailDrawer
          panelId={panel}
          title={t('dependencyGraph.link.title', { source: label(linkSource.code), consumer: label(linkConsumer.code) })}
          closeLabel={t('dependencyGraph.details.close')}
          closeOnEscape={pending === null}
          size="lg"
        >
          <LinkDetails
            link={selectedLink}
            source={sources.get(linkSource.id)}
            sourceTemplate={linkSource}
            busy={toggle.isPending}
            onRequest={setPending}
          />
        </DetailDrawer>
      ) : null}

      <ConfirmModal
        opened={pending !== null}
        title={t('dependencyGraph.confirm.title', { code: pending?.source.templateCode ?? '' })}
        text={t('dependencyGraph.confirm.text')}
        consequences={pending?.consequences ?? []}
        verb={t('dependencyGraph.confirm.verb')}
        danger={pending?.danger ?? false}
        isPending={toggle.isPending}
        onConfirm={confirm}
        onClose={() => {
          if (!toggle.isPending) setPending(null);
        }}
      />
    </Stack>
  );
}

/**
 * «Dependency graph» (`B179 L5`): which documents read data of which source documents.
 *
 * ⚠ The graph is built by the server from what publication already writes (template and methodology formulas); the screen computes nothing, only
 * shows calculation-order levels, edge evidence, cycles and remarks — and provides source link toggles (`any` /
 * `approvedOnly`, «read from document», «recalculate dependents»). Each toggle goes through a confirmation with consequences.
 *
 * ✎ P-1208-DEPGRAPH-A (mockup A): levels are diagram columns, templates are compact nodes, links are arrows. Details,
 * evidence and toggles are in the right drawer (`?panel=t-<id>` / `?panel=l-<source>-<consumer>`); endpoints and rights are the same.
 */
export function DependencyGraphPage(): JSX.Element {
  const graph = useDependencyGraph();
  const sources = useDocumentSources();

  // B-15: template names are for the person (the code stays alongside); the list does not block the screen: without it we show codes.
  const templates = useQuery(templatesListQuery);
  const names = useMemo(() => {
    const map = new Map<string, string>();
    const items = (templates.data as { items?: readonly TemplateSummary[] } | undefined)?.items;
    for (const item of Array.isArray(items) ? items : []) {
      const name = localized(item.nameL10n);
      if (name.length > 0 && name !== item.code) map.set(item.code, name);
    }

    return map;
  }, [templates.data]);
  const view = useMemo(() => (graph.data === undefined ? undefined : buildGraphView(graph.data)), [graph.data]);
  const byId = useMemo(() => new Map((sources.data ?? []).map((s) => [s.templateId, s] as const)), [sources.data]);

  return (
    <>
      <PageHeader
        title={t('dependencyGraph.title')}
        {...(view === undefined
          ? {}
          : { meta: t('dependencyGraph.summary', { templates: view.templateCount, links: view.linkCount }) })}
      />
      <AsyncBoundary
        isPending={graph.isPending || sources.isPending}
        error={joinedError(graph, sources)}
        data={view}
        skeleton="table"
        isEmpty={(data) => data.templateCount === 0}
        emptyTitle={t('dependencyGraph.empty.title')}
        emptyHint={t('dependencyGraph.empty.hint')}
        emptyHeadingOrder={2}
        onRetry={() => {
          void graph.refetch();
          void sources.refetch();
        }}
      >
        {(data) => (
          <NamesContext.Provider value={names}>
            <GraphBody view={data} sources={byId} />
          </NamesContext.Provider>
        )}
      </AsyncBoundary>
    </>
  );
}
