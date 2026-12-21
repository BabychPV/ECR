import { useMemo, useState, type JSX } from 'react';
import { t } from '@/shared/i18n';
import type { DocumentSource } from './api';
import {
  nodeFacts,
  pathOfLink,
  pathThrough,
  pillRows,
  type DiagramLink,
  type DiagramModel,
  type NodeFacts,
  type PathHighlight,
} from './diagramModel';
import type { ReadLink, TemplateView } from './graphView';
import { DefaultLayoutOptions, layoutGraph } from './layout';
import './dependencyDiagram.css';

/** Label of the read scope (the same as in the details). */
export type ScopeLabel = (link: ReadLink['link']) => string;

/** What is selected on the diagram (opened in the details). */
export type DiagramSelection = { readonly kind: 'template'; readonly id: number } | { readonly kind: 'link'; readonly key: string };

export interface DependencyDiagramProps {
  readonly model: DiagramModel;
  readonly sources: ReadonlyMap<number, DocumentSource>;
  /** Template name by code (without a name — `undefined`). */
  readonly nameOf: (code: string) => string | undefined;
  readonly scopeLabel: ScopeLabel;
  /** Deferred search query, already lowercased; empty — no search. */
  readonly query: string;
  readonly selection: DiagramSelection | null;
  readonly onOpenTemplate: (id: number) => void;
  readonly onOpenLink: (key: string) => void;
}

/** Height of the band with column names above the nodes. */
const HeadHeight = 56;

/** Node height: name and code + pill rows (`dependencyDiagram.css`: 56 + 24 per row, × font scale). */
export function nodeHeight(rows: number, scale = 1): number {
  return Math.ceil((56 + rows * 24) * scale);
}

/** The user's font scale (`--ecr-fs`, "text size"): node heights grow together with the text. */
function fontScale(): number {
  if (typeof document === 'undefined') return 1;
  const value = Number.parseFloat(getComputedStyle(document.documentElement).getPropertyValue('--ecr-fs'));

  return Number.isFinite(value) && value > 0 ? value : 1;
}

/** Whether the template matches the search (name or code). */
export function matchesQuery(template: TemplateView, name: string | undefined, query: string): boolean {
  if (query === '') return false;

  return template.code.toLowerCase().includes(query) || (name ?? '').toLowerCase().includes(query);
}

function Pills({ facts, scopeLabel }: { readonly facts: NodeFacts; readonly scopeLabel: ScopeLabel }): JSX.Element {
  return (
    <>
      {facts.isSource ? (
        <span className="ecr-dg-pills">
          <span className="ecr-dg-pill ecr-dg-pill--role">{t('dependencyGraph.pill.source')}</span>
          {facts.source === undefined ? null : (
            <span className="ecr-dg-pill">
              {t(facts.source.sourceState === 'approvedOnly' ? 'dependencyGraph.state.approvedOnly' : 'dependencyGraph.state.any')}
            </span>
          )}
        </span>
      ) : null}
      {facts.isSource && facts.source !== undefined ? (
        <span className="ecr-dg-pills">
          <span className={facts.source.recalculateDependents ? 'ecr-dg-pill' : 'ecr-dg-pill ecr-dg-pill--warn'}>
            {t(facts.source.recalculateDependents ? 'dependencyGraph.pill.autoRecalcOn' : 'dependencyGraph.pill.autoRecalcOff')}
          </span>
        </span>
      ) : null}
      {facts.isConsumer ? (
        <span className="ecr-dg-pills">
          {facts.scopes.map((scope) => (
            <span key={`${scope.scope}:${String(scope.monthMask)}`} className="ecr-dg-pill">
              {scopeLabel(scope)}
            </span>
          ))}
          {facts.viaFormula ? <span className="ecr-dg-pill">{t('dependencyGraph.pill.formulas')}</span> : null}
          {facts.viaMethodology ? <span className="ecr-dg-pill">{t('dependencyGraph.pill.methodologies')}</span> : null}
        </span>
      ) : null}
    </>
  );
}

/**
 * Diagram of links by levels (mockup A): columns — levels of calculation order, nodes — templates, arrows "source →
 * consumer". Hover (or focus) on a node highlights its path — all sources upward and consumers downward.
 *
 * ⚠ Nodes are buttons in DOM order "column by column, top to bottom": Tab goes through the diagram the way it is read, Enter
 * opens the details. Arrows are for the mouse only (`aria-hidden`): a screen reader takes the same information from the text list
 * of links under the diagram and from the node details.
 */
export function DependencyDiagram({
  model,
  sources,
  nameOf,
  scopeLabel,
  query,
  selection,
  onOpenTemplate,
  onOpenLink,
}: DependencyDiagramProps): JSX.Element {
  const [hover, setHover] = useState<PathHighlight | null>(null);

  const facts = useMemo(
    () => new Map(model.linked.map((tpl) => [tpl.id, nodeFacts(tpl, sources.get(tpl.id))] as const)),
    [model.linked, sources],
  );

  const layout = useMemo(() => {
    const scale = fontScale();

    return layoutGraph(
      model.linked.map((tpl) => ({ id: tpl.id, level: tpl.level, height: nodeHeight(pillRows(facts.get(tpl.id) as NodeFacts), scale) })),
      model.links.map((l) => ({ key: l.key, from: l.sourceId, to: l.consumerId })),
    );
  }, [model.linked, model.links, facts]);

  const linkByKey = useMemo(() => new Map(model.links.map((l) => [l.key, l] as const)), [model.links]);
  const selectedPath = useMemo((): PathHighlight | null => {
    if (selection === null) return null;
    if (selection.kind === 'template') return model.byId.has(selection.id) ? pathThrough(model.links, selection.id) : null;
    const link = linkByKey.get(selection.key);

    return link === undefined ? null : pathOfLink(link);
  }, [selection, model, linkByKey]);

  // Hover matters more than selection: the person looks where the mouse is.
  const active = hover ?? selectedPath;

  const hoverNode = (id: number): void => setHover(pathThrough(model.links, id));
  const hoverLink = (link: DiagramLink): void => setHover(pathOfLink(link));
  const leave = (): void => setHover(null);

  return (
    <div className="ecr-dg-scroll" data-testid="dependency-diagram">
      <div className="ecr-dg-canvas" style={{ width: layout.width, height: layout.height + HeadHeight }}>
        <svg
          className="ecr-dg-svg"
          aria-hidden="true"
          focusable="false"
          width={layout.width}
          height={layout.height}
          style={{ top: HeadHeight }}
        >
          <defs>
            <marker id="ecr-dg-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="8" markerHeight="8" orient="auto">
              <path className="ecr-dg-arrow" d="M 0 0 L 10 5 L 0 10 z" />
            </marker>
            <marker id="ecr-dg-arrow-active" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto">
              <path className="ecr-dg-arrow ecr-dg-arrow--active" d="M 0 0 L 10 5 L 0 10 z" />
            </marker>
            <marker id="ecr-dg-arrow-back" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="8" markerHeight="8" orient="auto">
              <path className="ecr-dg-arrow ecr-dg-arrow--back" d="M 0 0 L 10 5 L 0 10 z" />
            </marker>
          </defs>
          {layout.edges.map((edge) => {
            const link = linkByKey.get(edge.key) as DiagramLink;
            const on = active?.links.has(edge.key) === true;
            const dim = active !== null && !on;
            const dashed = !link.read.link.viaTemplateFormula && link.read.link.viaMethodology;
            const marker = on ? 'ecr-dg-arrow-active' : edge.back ? 'ecr-dg-arrow-back' : 'ecr-dg-arrow';

            return (
              <g
                key={edge.key}
                className="ecr-dg-edge"
                data-testid={`dg-link-${edge.key}`}
                data-active={on ? 'true' : 'false'}
                data-dim={dim ? 'true' : 'false'}
                data-dashed={dashed ? 'true' : 'false'}
                data-back={edge.back ? 'true' : 'false'}
              >
                <path className="ecr-dg-edge-line" d={edge.path} markerEnd={`url(#${marker})`} />
                <path
                  className="ecr-dg-edge-hit"
                  d={edge.path}
                  onClick={() => onOpenLink(edge.key)}
                  onMouseEnter={() => hoverLink(link)}
                  onMouseLeave={leave}
                />
              </g>
            );
          })}
        </svg>

        {layout.columns.map((column, c) => {
          const headingId = `dependency-level-${String(column.level)}`;

          return (
            <section key={column.level} aria-labelledby={headingId}>
              <h2 id={headingId} className="ecr-dg-column-head" style={{ left: column.x, width: DefaultLayoutOptions.nodeWidth }}>
                {t('dependencyGraph.level', { level: column.level + 1 })}
                <span>
                  {column.level === 0
                    ? t('dependencyGraph.level.calculatedFirst')
                    : t('dependencyGraph.level.after', { level: column.level })}
                </span>
              </h2>
              {(layout.order[c] ?? []).map((id) => {
                const tpl = model.byId.get(id) as TemplateView;
                const node = layout.nodes.get(id);
                if (node === undefined) return null;
                const name = nameOf(tpl.code);
                const matched = matchesQuery(tpl, name, query);
                const selected = selection?.kind === 'template' && selection.id === id;
                const dim = (active !== null && !active.nodes.has(id)) || (query !== '' && !matched && active === null);

                return (
                  <button
                    key={id}
                    type="button"
                    className="ecr-dg-node"
                    data-testid={`dg-node-${tpl.code}`}
                    data-template-id={id}
                    data-selected={selected ? 'true' : 'false'}
                    data-match={matched ? 'true' : 'false'}
                    data-dim={dim ? 'true' : 'false'}
                    aria-haspopup="dialog"
                    title={name === undefined ? tpl.code : `${name} (${tpl.code})`}
                    style={{ left: node.x, top: node.y + HeadHeight, width: node.width, height: node.height }}
                    onClick={() => onOpenTemplate(id)}
                    onMouseEnter={() => hoverNode(id)}
                    onMouseLeave={leave}
                    onFocus={() => hoverNode(id)}
                    onBlur={leave}
                  >
                    <span className="ecr-dg-node-name">{name ?? tpl.code}</span>
                    <span className="ecr-dg-node-code">
                      {/* Without a name the code is already on the line above — here only the cycle mark. */}
                      {name === undefined ? null : tpl.code}
                      {tpl.onCycle ? <span className="ecr-dg-pill ecr-dg-pill--warn">{t('dependencyGraph.onCycle')}</span> : null}
                    </span>
                    <Pills facts={facts.get(id) as NodeFacts} scopeLabel={scopeLabel} />
                  </button>
                );
              })}
            </section>
          );
        })}
      </div>
    </div>
  );
}
