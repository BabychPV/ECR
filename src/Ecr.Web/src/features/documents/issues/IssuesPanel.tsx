import { Fragment, Suspense, memo, useId, useMemo, useState, type JSX } from 'react';
import { Badge, Button, Group, SegmentedControl, Text } from '@mantine/core';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { formatDateTime } from '@/shared/format/datetime';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { DisabledReason } from '@/features/common/DisabledReason';
import type { IssueRecalcAction } from './issueRecalcAction';
import { issueOnSheet, type DocumentIssues, type IssueItem, type IssueKind, type IssueTarget, type IssueTotals } from './documentIssuesModel';
import type { IssueReopenAction } from './issueReopenAction';
import { waitingSheetKeys, waitingSheetName } from './waitingIssues';
import { LeftAsApproved, WaitingIssueRow, type WaitingContext } from './WaitingIssueRow';
import './issues.css';
import { PanelNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/** Technical calculation-cause panels (formulas, codes, steps) — only in "Details" and only on request (`D-132`). */
const CalculationIssuesPanel = lazyPart(async () => ({
  default: (await import('../CalculationIssuesPanel')).CalculationIssuesPanel,
}), PanelNotLoaded);

/** ✎ (j): rule "month split between two permits" — the item has the action "Split <month>". */
export const PermitSplitRule = 'PERMIT-SPLIT';

/** How many section items and item rows to draw at once (`C1-02`: thousands of DOM nodes — seconds of freezing). */
export const IssuesPageSize = 100;
export const ItemsPageSize = 50;

export type IssuesScope = 'sheet' | 'document';

export interface IssuesPanelProps {
  readonly issues: DocumentIssues;
  readonly totals: IssueTotals;
  readonly activeSheet: string | null;
  readonly activeSheetName: string;
  readonly onGo: (target: IssueTarget) => void;
  /**
   * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-2): open the item's sheet (tab key). Every shown item has ≥ 1 action:
   * an item of ANOTHER sheet without a jump to a cell and without "Recalculate" (the action belongs to the active sheet) leads to its own sheet.
   */
  readonly onGoSheet?: ((sheetKey: string) => void) | undefined;
  readonly onSplit: (finding: ValidationFindingDto) => void;
  /**
   * ✎ issue-recalc-action: "Recalculate" for the item "results are stale" — an action of the page action bar; null/absent — no right,
   * no button (as in the action bar).
   */
  readonly recalc?: IssueRecalcAction | null | undefined;
  /** Reopening of the sheet on the screen, for values that wait for its approved month; null/absent — no such action. */
  readonly reopen?: IssueReopenAction | null | undefined;
  /** What the values that wait need; absent — they are not drawn. */
  readonly waiting?: Omit<WaitingContext, 'names' | 'onGo'> | undefined;
  /** "Check document" — check the document now; absent — no button. */
  readonly onValidate?: (() => void) | undefined;
  readonly checkedPeriod: string;
  readonly checkedAt: Date | null;
  /**
   * ✎ fx-issues-counters-1215: the month of the active sheet is SUBMITTED or APPROVED — empty inputs are not counted (decision of the person
   * 02.12), and an empty "This sheet" says so, not a bare "Nothing to fix" next to empty "*".
   */
  readonly lockedSheet?: boolean | undefined;
  /** Technical calculation details (right `Calculation.View`): `documentId` for steps; absent — only the detail rows. */
  readonly technical?:
    | {
        readonly documentId: number;
        readonly userId: number | undefined;
        readonly onOpenSourceDocument?: ((periodKey: number, templateCode: string | null) => Promise<boolean>) | undefined;
        readonly onOpenSource?: ((documentId: number, periodKey: number) => void) | undefined;
        readonly tables: readonly DocumentTableDto[];
        readonly onOpenCell: (tableInstanceId: number, rowKey: string, columnCode: string | null) => void;
      }
    | undefined;
}

/** Section title — keys as literals (catalog guard). */
function kindTitle(kind: IssueKind): string {
  switch (kind) {
    case 'header':
      return t('inspector.issues.kind.header');
    case 'gate':
      return t('inspector.issues.kind.gate');
    case 'source':
      return t('inspector.issues.kind.source');
    case 'waiting':
      return t('inspector.issues.kind.waiting');
    case 'required':
      return t('inspector.issues.kind.required');
    case 'rule':
      return t('inspector.issues.kind.rule');
    case 'calc':
      return t('inspector.issues.kind.calc');
    case 'link':
      return t('inspector.issues.kind.link');
  }
}

function countText(item: IssueItem): string {
  const count = item.atLeast ? `${String(item.count)}+` : undefined;
  const params = count === undefined ? undefined : { count };
  switch (item.unit) {
    case 'rows':
      // ✎ validation-after-recalc AC-3: one row in several months is counted per month — these are "row-months", not "N rows".
      if (item.kind === 'calc' && item.calcMonths.length > 1) return formatCount(item.count, 'inspector.issues.rowMonths', params);
      return formatCount(item.count, 'inspector.issues.rows', params);
    case 'cells':
      return formatCount(item.count, 'inspector.issues.cells', params);
    case 'months':
      return formatCount(item.count, 'inspector.issues.months', params);
    case 'issues':
      return formatCount(item.count, 'document.issuesCount', params);
  }
}

/**
 * ✎ D-584 (person 28.11): the Issues tab — "what to fix" as one list: toggle "This sheet (N) | Whole document
 * (M)", sections (sheet → kind), each item — WHAT · WHERE · WHY and "Go to". Identical causes of many rows — one item
 * "N rows" with expansion; technical — only in "Details". Fixed — the item disappears by itself (live data, silent check).
 *
 * ⛔ `memo` (`C1-02`): the inspector renders on every cursor move in the grid; the props here are stable between them.
 */
export const IssuesPanel = memo(function IssuesPanel({
  issues,
  totals,
  activeSheet,
  activeSheetName,
  onGo,
  onGoSheet,
  onSplit,
  recalc = null,
  reopen = null,
  waiting,
  onValidate,
  checkedPeriod,
  checkedAt,
  lockedSheet = false,
  technical,
}: IssuesPanelProps): JSX.Element {
  // Default — this sheet; if it is clean but the document has issues — the whole document (the person does not see "0" next to problems).
  const [chosen, setChosen] = useState<IssuesScope | null>(null);
  const scope: IssuesScope = chosen ?? (totals.sheet === 0 && totals.document > 0 ? 'document' : 'sheet');
  const shown = issues.items.filter((item) => scope === 'document' || issueOnSheet(item, activeSheet));
  const noted = (issues.noted ?? []).filter((item) => scope === 'document' || issueOnSheet(item, activeSheet));
  const single = totals.sheet === totals.document && [...issues.items, ...(issues.noted ?? [])].every((item) => issueOnSheet(item, activeSheet));

  const names = issues.names;
  const context = useMemo(() => (waiting === undefined || names === undefined ? null : { ...waiting, names, onGo }), [waiting, names, onGo]);
  const left = (issues.left ?? []).filter((issue) => scope === 'document' || (activeSheet !== null && waitingSheetKeys(issue).includes(activeSheet)));

  return (
    <div data-inspector-issues-list="" data-issues-scope={scope}>
      {!single && (
        <div className="ecr-issues-scope">
          <SegmentedControl
            size="xs"
            fullWidth
            aria-label={t('inspector.issues.scopeLabel')}
            value={scope}
            onChange={(value) => setChosen(value === 'document' ? 'document' : 'sheet')}
            data={[
              { value: 'sheet', label: t('inspector.issues.scopeSheet', { count: totals.sheet }) },
              { value: 'document', label: t('inspector.issues.scopeDocument', { count: totals.document }) },
            ]}
            data-testid="issues-scope"
          />
        </div>
      )}

      {/* ✎ integ-issues-freshness AC-0/AC-3: calculation problems — from the last run; while it is running or stale, the list
          is marked, not silently old. */}
      {(issues.calcState ?? null) !== null && (
        <div className="ecr-issues-note" role="status" aria-live="polite" data-issues-calc-state={issues.calcState}>
          <Text size="xs" c="dimmed">
            {issues.calcState === 'pending' ? t('inspector.issues.calcPending') : t('inspector.issues.calcStale')}
          </Text>
        </div>
      )}

      {!issues.checked && (
        <div className="ecr-issues-note" data-issues-not-checked="">
          <Text size="xs" c="dimmed">
            {t('inspector.issues.notChecked')}
          </Text>
          {onValidate !== undefined && (
            <Button size="xs" variant="light" onClick={onValidate} data-testid="issues-check-now">
              {t('inspector.issues.checkNow')}
            </Button>
          )}
        </div>
      )}

      {shown.length === 0 ? (
        <EmptyIssues
          scope={scope}
          checked={issues.checked}
          sheetName={activeSheetName}
          checkedPeriod={checkedPeriod}
          checkedAt={checkedAt}
          lockedSheet={lockedSheet}
          elsewhere={scope === 'sheet' ? totals : null}
          onShowDocument={() => setChosen('document')}
        />
      ) : (
        <Sections items={shown} bySheet={scope === 'document'} activeSheet={activeSheet} onGo={onGo} onGoSheet={onGoSheet} onSplit={onSplit} recalc={recalc} technical={technical} reopen={reopen} waiting={context} />
      )}

      {noted.length > 0 && (
        <section aria-label={t('inspector.issues.noted')} data-issues-noted="">
          <h3 className="ecr-issues-sheet">
            <span>{t('inspector.issues.noted')}</span>
          </h3>
          {noted.map((item) => (
            <IssueRow
              key={item.id}
              item={item}
              counted={false}
              onGo={onGo}
              onGoSheet={item.sheetKey !== null && item.sheetKey !== activeSheet ? onGoSheet : undefined}
              onSplit={onSplit}
              recalc={null}
              technical={technical}
            />
          ))}
        </section>
      )}

      {context !== null && <LeftAsApproved left={left} sheetNameOf={(issue) => waitingSheetName(issue, context.tables)} {...context} />}
    </div>
  );
});

function EmptyIssues({
  scope,
  checked,
  sheetName,
  checkedPeriod,
  checkedAt,
  lockedSheet,
  elsewhere,
  onShowDocument,
}: {
  scope: IssuesScope;
  checked: boolean;
  sheetName: string;
  checkedPeriod: string;
  checkedAt: Date | null;
  lockedSheet: boolean;
  /** Document counters when the sheet is shown (`null` — the document is shown). */
  elsewhere: IssueTotals | null;
  onShowDocument: () => void;
}): JSX.Element {
  // ✎ UAT 08.11 (d4): an empty list says WHAT was checked and WHEN.
  const hint = checked
    ? [
        t('inspector.noIssuesHint'),
        t('inspector.noIssuesChecked', { period: checkedPeriod }),
        checkedAt === null ? null : t('inspector.checkedAt', { time: formatDateTime(checkedAt) }),
      ]
        .filter((part) => part !== null)
        .join(' ')
    : t('inspector.notValidatedHint');

  return (
    <div className="ecr-insp-empty" data-issues-empty={scope}>
      <b>{scope === 'sheet' ? t('inspector.issues.noneOnSheet', { sheet: sheetName }) : t('inspector.noIssuesTitle')}</b>
      <span>{hint}</span>
      {/* ✎ fx-issues-counters-1215: why the empty "*" of the sheet are not items here — the month is submitted (decision of the person 02.12). */}
      {scope === 'sheet' && lockedSheet && (
        <span className="ecr-issues-note" data-issues-sheet-locked="">
          {t('inspector.issues.sheetLocked')}
        </span>
      )}
      {/* ✎ fx-issues-counters-1215: the sheet's "0" next to problems elsewhere — it is named how many there are in the document and how to reach them. */}
      {elsewhere !== null && elsewhere.document > 0 && (
        <span data-issues-document-still="">
          {t('inspector.issues.documentStill', { errors: elsewhere.documentErrors, warnings: elsewhere.document - elsewhere.documentErrors })}{' '}
          <Button size="xs" variant="subtle" onClick={onShowDocument} data-issues-show-document="">
            {t('inspector.issues.showDocument')}
          </Button>
        </span>
      )}
    </div>
  );
}

interface Section {
  readonly key: string;
  readonly sheetName: string | null;
  readonly kinds: { readonly kind: IssueKind; readonly items: IssueItem[] }[];
  readonly count: number;
}

/** Sections: (whole document) sheet → kind; (sheet) only kind. Order — as in the model. */
function sectionsOf(items: readonly IssueItem[], bySheet: boolean): Section[] {
  const sections: { key: string; sheetName: string | null; kinds: Map<IssueKind, IssueItem[]>; count: number }[] = [];
  for (const item of items) {
    const key = item.sheetKey === null ? '#document' : bySheet ? item.sheetKey : '#sheet';
    let section = sections.find((candidate) => candidate.key === key);
    if (section === undefined) {
      section = {
        key,
        sheetName: item.sheetKey === null ? t('inspector.issues.wholeDocument') : bySheet ? item.sheetName : null,
        kinds: new Map(),
        count: 0,
      };
      sections.push(section);
    }
    const list = section.kinds.get(item.kind) ?? [];
    list.push(item);
    section.kinds.set(item.kind, list);
    section.count += item.count;
  }

  return sections.map((section) => ({
    key: section.key,
    sheetName: section.sheetName,
    count: section.count,
    kinds: [...section.kinds].map(([kind, list]) => ({ kind, items: list })),
  }));
}

function Sections({
  items,
  bySheet,
  activeSheet,
  onGo,
  onGoSheet,
  onSplit,
  recalc,
  technical,
  reopen,
  waiting,
}: {
  items: readonly IssueItem[];
  bySheet: boolean;
  activeSheet: string | null;
  onGo: (target: IssueTarget) => void;
  onGoSheet: ((sheetKey: string) => void) | undefined;
  onSplit: (finding: ValidationFindingDto) => void;
  recalc: IssueRecalcAction | null;
  technical: IssuesPanelProps['technical'];
  reopen: IssueReopenAction | null;
  waiting: WaitingContext | null;
}): JSX.Element {
  const [limits, setLimits] = useState<Readonly<Record<string, number>>>({});

  return (
    <>
      {sectionsOf(items, bySheet).map((section) => (
        <section key={section.key} aria-label={section.sheetName ?? undefined} data-issues-section={section.key}>
          {section.sheetName !== null && (
            <h3 className="ecr-issues-sheet">
              <span>{section.sheetName}</span>
              <span>{section.count}</span>
            </h3>
          )}
          {section.kinds.map(({ kind, items: list }) => {
            const key = `${section.key}|${kind}`;
            const limit = limits[key] ?? ItemsPageSize;
            return (
              <Fragment key={kind}>
                <h4 className="ecr-insp-group" data-issues-kind={kind}>
                  {/* After the reopening no month holds the values back any more; values that are being written are not counted. */}
                  <span>{kind === 'waiting' && list.every((item) => item.waiting?.state !== 'Waiting') ? t('issues.waiting.kindReopened') : kindTitle(kind)}</span>
                  <span>{list.reduce((sum, item) => sum + item.count, 0) || null}</span>
                </h4>
                {list.slice(0, limit).map((item) => {
                  const other = item.sheetKey !== null && item.sheetKey !== activeSheet;
                  if (item.waiting !== undefined) {
                    return waiting === null ? null : (
                      <WaitingIssueRow
                        key={item.id}
                        issue={item.waiting}
                        problem={item.problem}
                        sheetName={item.sheetName}
                        activeSheet={activeSheet}
                        reopen={reopen}
                        onGoSheet={other && onGoSheet !== undefined ? () => onGoSheet(item.sheetKey!) : undefined}
                        {...waiting}
                      />
                    );
                  }

                  return (
                  <IssueRow
                    key={item.id}
                    item={item}
                    onGo={onGo}
                    onGoSheet={other ? onGoSheet : undefined}
                    onSplit={onSplit}
                    recalc={issueOnSheet(item, activeSheet) ? recalc : null}
                    technical={technical}
                  />
                  );
                })}
                {list.length > limit && (
                  <Button
                    size="xs"
                    variant="subtle"
                    data-inspector-more={key}
                    onClick={() => setLimits({ ...limits, [key]: limit + ItemsPageSize })}
                  >
                    {t('inspector.showMoreIssues', { count: Math.min(ItemsPageSize, list.length - limit), left: list.length - limit })}
                  </Button>
                )}
              </Fragment>
            );
          })}
        </section>
      ))}
    </>
  );
}

function IssueRow({
  item,
  counted = true,
  onGo,
  onGoSheet,
  onSplit,
  recalc,
  technical,
}: {
  item: IssueItem;
  /** `false` — shown for information: no number on it. */
  counted?: boolean;
  onGo: (target: IssueTarget) => void;
  /** Jump to the item's sheet; `undefined` — the item of this sheet (or document level) or there is no jump. */
  onGoSheet: ((sheetKey: string) => void) | undefined;
  onSplit: (finding: ValidationFindingDto) => void;
  /** Recalculation action of this sheet; null — no right or the item is not of the active sheet. */
  recalc: IssueRecalcAction | null;
  technical: IssuesPanelProps['technical'];
}): JSX.Element {
  const [expanded, setExpanded] = useState(false);
  const [details, setDetails] = useState(false);
  const [limit, setLimit] = useState(IssuesPageSize);
  const rowsId = useId();
  const detailsId = useId();
  const pendingAll = item.count === 0 && item.entries.length > 0 && item.entries.every((entry) => entry.pending);
  // One place — nothing to expand: "Go to" leads exactly there.
  const expandable = item.entries.length > 1 || (item.entries.length === 1 && item.entries[0]!.text !== null);
  const months = technical === undefined ? [] : item.technical;
  const hasDetails = item.details.length > 0 || months.length > 0;
  const go = item.target;
  const severity = item.severity === 'error' ? 'Error' : 'Warning';

  return (
    <div
      className="ecr-issue"
      data-severity={severity}
      data-issue-id={item.id}
      data-issue-kind={item.kind}
      data-issue-cause={item.causeKind ?? undefined}
      data-issue-table={item.tableDefId ?? undefined}
      data-issue-periods={item.periods.length === 0 ? undefined : item.periods.join(' ')}
      data-issue-keys={item.focusKeys.join('\n')}
      data-issue-pending={pendingAll ? '' : undefined}
      data-issue-at-least={item.atLeast ? '' : undefined}
      tabIndex={-1}
    >
      <span className="ecr-insp-sev" aria-hidden="true">
        <svg width={16} height={16} viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth={1.75} strokeLinecap="round" strokeLinejoin="round" focusable="false">
          <path d={item.severity === 'error' ? 'M12 21a9 9 0 1 0 0-18 9 9 0 0 0 0 18zM12 7.5v5.5M12 16v.5' : 'M12 4l9 16H3zM12 10v4M12 17v.5'} />
        </svg>
      </span>
      <div className="ecr-issue-text">
        <Text size="sm" fw={500} className="ecr-issue-problem" data-issue-problem="">
          {item.problem}
        </Text>
        {item.where.length > 0 && (
          <Text size="xs" c="dimmed" data-issue-where="">
            {item.where}
          </Text>
        )}
        {item.why !== null && item.why.length > 0 && (
          <Text size="xs" data-issue-why="">
            {item.why}
          </Text>
        )}
        {pendingAll && (
          <Text size="xs" c="dimmed" data-issue-rechecking="">
            {t('inspector.issues.pending')}
          </Text>
        )}
        <Group gap="xs" mt="xs" wrap="wrap" className="ecr-issue-actions">
          {counted && item.count > 0 && (
            <Badge size="sm" variant="light" color={item.severity === 'error' ? 'statusError' : 'statusWarning'} tt="none" data-issue-count={item.count}>
              {countText(item)}
            </Badge>
          )}
          {(item.dependent ?? 0) > 0 && (
            <Text size="xs" c="dimmed" data-issue-dependent={item.dependent}>
              {t('inspector.issues.dependent', { count: item.dependent ?? 0 })}
            </Text>
          )}
          {item.targetLabel === 'recalculate' && recalc !== null && (
            <DisabledReason reason={recalc.blockedReason}>
              <Button size="xs" variant="light" loading={recalc.loading} disabled={recalc.running} onClick={recalc.run} data-issue-recalculate="">
                {recalc.running ? t('workflow.recalcRunning') : t('inspector.issues.recalculate')}
              </Button>
            </DisabledReason>
          )}
          {go === null && onGoSheet !== undefined && item.sheetKey !== null && (
            <Button size="xs" variant="light" onClick={() => onGoSheet(item.sheetKey!)} data-issue-go-sheet="">
              {t('inspector.issues.goToSheet')}
            </Button>
          )}
          {go !== null && (
            <Button size="xs" variant="light" onClick={() => onGo(go)} data-issue-go="">
              {item.targetLabel === 'openSource' ? t('document.calcIssues.openHse400') : t('inspector.issues.goTo')}
            </Button>
          )}
          {item.secondary !== null && (
            <Button size="xs" variant="subtle" onClick={() => item.secondary !== null && onGo(item.secondary)} data-issue-show="">
              {item.unit === 'cells' ? t('document.calcIssues.showCells') : t('document.calcIssues.showRows')}
            </Button>
          )}
          {expandable && (
            <Button size="xs" variant="subtle" aria-expanded={expanded} aria-controls={rowsId} onClick={() => setExpanded((value) => !value)} data-issue-expand="">
              {expanded ? `▴ ${t('inspector.issues.hidePlaces')}` : `▾ ${t('inspector.issues.showPlaces', { count: item.entries.length })}`}
            </Button>
          )}
          {hasDetails && (
            <Button size="xs" variant="subtle" aria-expanded={details} aria-controls={detailsId} onClick={() => setDetails((value) => !value)} data-issue-details="">
              {details ? `▴ ${t('inspector.issues.details')}` : `▾ ${t('inspector.issues.details')}`}
            </Button>
          )}
        </Group>

        {expanded && (
          <ul className="ecr-issue-places" id={rowsId} data-issue-places="">
            {item.entries.slice(0, limit).map((entry) => (
              <li key={entry.key}>
                <button
                  type="button"
                  className="ecr-issue-place"
                  disabled={entry.target === null}
                  onClick={() => entry.target !== null && onGo(entry.target)}
                  data-issue-place={entry.key}
                  {...(entry.focusKey === undefined ? {} : { 'data-inspector-finding': entry.focusKey })}
                  {...(entry.pending ? { 'data-issue-pending': '' } : {})}
                >
                  <span>{entry.where.length > 0 ? entry.where : item.where}</span>
                  {entry.text !== null && <span className="ecr-issue-place-text">{entry.text}</span>}
                  {entry.pending && <span className="ecr-issue-place-text">{t('inspector.issues.pending')}</span>}
                </button>
                {entry.finding?.ruleCode === PermitSplitRule && entry.finding.rowKey !== null && entry.finding.columnCode !== null && (
                  <Button size="xs" variant="subtle" data-inspector-split={entry.finding.columnCode} onClick={() => entry.finding !== undefined && onSplit(entry.finding)}>
                    {t('permits.split.action', { column: entry.finding.columnCode })}
                  </Button>
                )}
              </li>
            ))}
            {item.entries.length > limit && (
              <li>
                <Button size="xs" variant="subtle" onClick={() => setLimit(limit + IssuesPageSize)} data-issue-more="">
                  {t('inspector.showMoreIssues', { count: Math.min(IssuesPageSize, item.entries.length - limit), left: item.entries.length - limit })}
                </Button>
              </li>
            )}
          </ul>
        )}

        {/* ✎ (j): one place of the PERMIT-SPLIT rule — "Split <month>" right away, without expansion. */}
        {!expandable &&
          item.entries.length === 1 &&
          item.entries[0]!.finding?.ruleCode === PermitSplitRule &&
          item.entries[0]!.finding.rowKey !== null &&
          item.entries[0]!.finding.columnCode !== null && (
            <Button size="xs" variant="subtle" data-inspector-split={item.entries[0]!.finding.columnCode} onClick={() => onSplit(item.entries[0]!.finding!)}>
              {t('permits.split.action', { column: item.entries[0]!.finding.columnCode })}
            </Button>
          )}

        {details && (
          <div id={detailsId} className="ecr-issue-details" data-issue-details-body="">
            {item.details.map((line) => (
              <Text key={line} size="xs" c="dimmed">
                {line}
              </Text>
            ))}
            {technical !== undefined && months.length > 0 && (
              <Suspense fallback={null}>
                {months.map((month) => (
                  <CalculationIssuesPanel
                    key={month.periodKey}
                    userId={technical.userId}
                    documentId={technical.documentId}
                    periodKey={month.periodKey}
                    rows={month.rows}
                    tables={technical.tables}
                    onOpenCell={technical.onOpenCell}
                    onOpenSourceDocument={
                      technical.onOpenSourceDocument === undefined
                        ? undefined
                        : (templateCode) => technical.onOpenSourceDocument!(month.periodKey, templateCode)
                    }
                    onOpenSource={technical.onOpenSource}
                  />
                ))}
              </Suspense>
            )}
          </div>
        )}
      </div>
    </div>
  );
}

/** Button caption above the grid: "3 on this sheet · 12 in document", "12 issues", "No issues", "Issues" (not checked). */
export function triggerLabel(totals: IssueTotals, checked: boolean, single: boolean): string {
  if (totals.document === 0) return checked ? t('inspector.noIssues') : t('inspector.tabIssues');
  if (single || totals.sheet === totals.document) return formatCount(totals.document, 'document.issuesCount');

  return t('inspector.issues.trigger', { sheet: totals.sheet, document: totals.document });
}
