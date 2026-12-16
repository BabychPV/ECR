import { Fragment, Suspense, lazy, memo, useId, useState, type JSX } from 'react';
import { Badge, Button, Group, SegmentedControl, Text } from '@mantine/core';
import type { DocumentTableDto, ValidationFindingDto } from '@/api/types';
import { formatDateTime } from '@/shared/format/datetime';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { DisabledReason } from '@/features/common/DisabledReason';
import type { IssueRecalcAction } from './issueRecalcAction';
import { issueOnSheet, type DocumentIssues, type IssueItem, type IssueKind, type IssueTarget, type IssueTotals } from './documentIssuesModel';
import './issues.css';

/** Технічні панелі причин розрахунку (формули, коди, кроки) — лише в «Details» і лише на запит (`D-132`). */
const CalculationIssuesPanel = lazy(async () => ({
  default: (await import('../CalculationIssuesPanel')).CalculationIssuesPanel,
}));

/** ✎ (j): правило «місяць поділено між двома дозволами» — пункт має дію «Split <month>». */
export const PermitSplitRule = 'PERMIT-SPLIT';

/** Скільки пунктів розділу й рядків пункту малювати одразу (`C1-02`: тисячі вузлів DOM — секунди зависання). */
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
   * ✎ P-1204-ISSUES-FINAL (issues-year-actions AC-2): відкрити аркуш пункту (ключ вкладки). Кожен показаний пункт має ≥ 1 дію:
   * пункт ІНШОГО аркуша без переходу в комірку й без «Перерахувати» (дія — активного аркуша) веде на свій аркуш.
   */
  readonly onGoSheet?: ((sheetKey: string) => void) | undefined;
  readonly onSplit: (finding: ValidationFindingDto) => void;
  /**
   * ✎ issue-recalc-action: «Перерахувати» для пункту «результати застаріли» — дія рядка дій сторінки; null/немає — права немає,
   * кнопки немає (як і в рядку дій).
   */
  readonly recalc?: IssueRecalcAction | null | undefined;
  /** «Check document» — перевірити документ зараз; немає — кнопки немає. */
  readonly onValidate?: (() => void) | undefined;
  readonly checkedPeriod: string;
  readonly checkedAt: Date | null;
  /**
   * ✎ fx-issues-counters-1215: місяць активного аркуша ПОДАНО чи ЗАТВЕРДЖЕНО — порожні входи не рахуються (рішення людини
   * 02.12), і порожній «This sheet» каже це, а не голе «Nothing to fix» поруч із порожніми «*».
   */
  readonly lockedSheet?: boolean | undefined;
  /** Технічні деталі розрахунку (право `Calculation.View`): `documentId` для кроків; немає — лише рядки деталей. */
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

/** Заголовок розділу — ключі літералами (сторож каталогу). */
function kindTitle(kind: IssueKind): string {
  switch (kind) {
    case 'header':
      return t('inspector.issues.kind.header');
    case 'gate':
      return t('inspector.issues.kind.gate');
    case 'source':
      return t('inspector.issues.kind.source');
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
      // ✎ validation-after-recalc AC-3: один рядок у кількох місяцях рахується по місяцях — це «рядко-місяці», не «N рядків».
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
 * ✎ D-584 (людина 28.11): вкладка Issues — «що виправити» одним переліком: перемикач «This sheet (N) | Whole document
 * (M)», розділи (аркуш → вид), кожен пункт — ЩО · ДЕ · ЧОМУ і «Перейти». Однакові причини багатьох рядків — один пункт
 * «N rows» з розгортанням; технічне — лише в «Details». Виправили — пункт зникає сам (живі дані, тиха перевірка).
 *
 * ⛔ `memo` (`C1-02`): інспектор рендериться на кожен рух курсора в сітці; пропи тут між ними стабільні.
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
  onValidate,
  checkedPeriod,
  checkedAt,
  lockedSheet = false,
  technical,
}: IssuesPanelProps): JSX.Element {
  // Умовчання — цей аркуш; на ньому чисто, а в документі є — увесь документ (людина не бачить «0» поруч із проблемами).
  const [chosen, setChosen] = useState<IssuesScope | null>(null);
  const scope: IssuesScope = chosen ?? (totals.sheet === 0 && totals.document > 0 ? 'document' : 'sheet');
  const shown = issues.items.filter((item) => scope === 'document' || issueOnSheet(item, activeSheet));
  const single = totals.sheet === totals.document && issues.items.every((item) => issueOnSheet(item, activeSheet));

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

      {/* ✎ integ-issues-freshness AC-0/AC-3: проблеми розрахунку — з останнього прогону; поки він іде або застарів, перелік
          позначений, а не мовчки старий. */}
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
        <Sections items={shown} bySheet={scope === 'document'} activeSheet={activeSheet} onGo={onGo} onGoSheet={onGoSheet} onSplit={onSplit} recalc={recalc} technical={technical} />
      )}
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
  /** Лічильники документа, коли показано аркуш (`null` — показано документ). */
  elsewhere: IssueTotals | null;
  onShowDocument: () => void;
}): JSX.Element {
  // ✎ UAT 08.11 (d4): порожній перелік каже, ЩО перевірено і КОЛИ.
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
      {/* ✎ fx-issues-counters-1215: чому порожні «*» аркуша тут не пункти — місяць подано (рішення людини 02.12). */}
      {scope === 'sheet' && lockedSheet && (
        <span className="ecr-issues-note" data-issues-sheet-locked="">
          {t('inspector.issues.sheetLocked')}
        </span>
      )}
      {/* ✎ fx-issues-counters-1215: «0» аркуша поруч із проблемами деінде — названо, скільки їх у документі, і як до них дійти. */}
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

/** Розділи: (увесь документ) аркуш → вид; (аркуш) лише вид. Порядок — як у моделі. */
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
}: {
  items: readonly IssueItem[];
  bySheet: boolean;
  activeSheet: string | null;
  onGo: (target: IssueTarget) => void;
  onGoSheet: ((sheetKey: string) => void) | undefined;
  onSplit: (finding: ValidationFindingDto) => void;
  recalc: IssueRecalcAction | null;
  technical: IssuesPanelProps['technical'];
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
                  <span>{kindTitle(kind)}</span>
                  <span>{list.reduce((sum, item) => sum + item.count, 0)}</span>
                </h4>
                {list.slice(0, limit).map((item) => (
                  <IssueRow
                    key={item.id}
                    item={item}
                    onGo={onGo}
                    onGoSheet={item.sheetKey !== null && item.sheetKey !== activeSheet ? onGoSheet : undefined}
                    onSplit={onSplit}
                    recalc={issueOnSheet(item, activeSheet) ? recalc : null}
                    technical={technical}
                  />
                ))}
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
  onGo,
  onGoSheet,
  onSplit,
  recalc,
  technical,
}: {
  item: IssueItem;
  onGo: (target: IssueTarget) => void;
  /** Перехід на аркуш пункту; `undefined` — пункт цього аркуша (чи рівня документа) або переходу немає. */
  onGoSheet: ((sheetKey: string) => void) | undefined;
  onSplit: (finding: ValidationFindingDto) => void;
  /** Дія перерахунку цього аркуша; null — немає права або пункт не активного аркуша. */
  recalc: IssueRecalcAction | null;
  technical: IssuesPanelProps['technical'];
}): JSX.Element {
  const [expanded, setExpanded] = useState(false);
  const [details, setDetails] = useState(false);
  const [limit, setLimit] = useState(IssuesPageSize);
  const rowsId = useId();
  const detailsId = useId();
  const pendingAll = item.count === 0 && item.entries.length > 0 && item.entries.every((entry) => entry.pending);
  // Одне місце — розгортати нічого: «Перейти» веде саме туди.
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
          {item.count > 0 && (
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
              {item.targetLabel === 'openHse400' ? t('document.calcIssues.openHse400') : t('inspector.issues.goTo')}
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

        {/* ✎ (j): одне місце правила PERMIT-SPLIT — «Split <month>» одразу, без розгортання. */}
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

/** Підпис кнопки над сіткою: «3 on this sheet · 12 in document», «12 issues», «No issues», «Issues» (не перевіряли). */
export function triggerLabel(totals: IssueTotals, checked: boolean, single: boolean): string {
  if (totals.document === 0) return checked ? t('inspector.noIssues') : t('inspector.tabIssues');
  if (single || totals.sheet === totals.document) return formatCount(totals.document, 'document.issuesCount');

  return t('inspector.issues.trigger', { sheet: totals.sheet, document: totals.document });
}
