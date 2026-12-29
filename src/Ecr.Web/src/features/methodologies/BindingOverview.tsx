import { Fragment, useEffect, useRef, useState, type JSX } from 'react';
import { Badge, Button, Group, Stack, Table, Text, TextInput } from '@mantine/core';
import { useInfiniteQuery } from '@tanstack/react-query';
import type {
  BindingCountsDto,
  BindingIssueDto,
  BindingPageDto,
  BindingState,
  BindingSummaryDto,
  BindingTemplateVersionDto,
  CalculationBindingDto,
} from '@/api/types';
import { queryKeys } from '@/api/queryKeys';
import { InfiniteListFooter } from '@/features/common/infiniteList/InfiniteListFooter';
import { mergePages, nextCursorOf } from '@/features/common/infiniteList/mergePages';
import { formatMonthName, formatNumber } from '@/shared/format';
import { formatCount } from '@/shared/format/plural';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { StatusBadge } from '@/shared/ui/StatusBadge';
import { useDebouncedFilter } from '@/shared/ui/useDebouncedFilter';
import { calculationBindings, type BindingFilter } from './api';

/** How many codes a line names; the rest stands in the hint of the cell. */
const NamesShown = 4;

/** A binding without a condition is stored as an empty object. */
const NoCondition = /^\s*\{\s*\}\s*$/;

/** What is written about a kind of bindings: its name and what the author of the methodology can do next. */
interface KindText {
  readonly title: string;
  readonly next: string;
}

function kindText(state: BindingState, months: readonly number[] = []): KindText {
  switch (state) {
    case 'Automatic':
      return { title: t('methodologies.bindKind.automatic'), next: '' };
    case 'ColumnDeleted':
      return { title: t('methodologies.bindKind.columnDeleted'), next: t('methodologies.bindNext.columnDeleted') };
    case 'OutputMissing':
      return { title: t('methodologies.bindKind.outputMissing'), next: t('methodologies.bindNext.outputMissing') };
    case 'OutputWithoutColumn':
      return { title: t('methodologies.bindKind.outputWithoutColumn'), next: t('methodologies.bindNext.outputWithoutColumn') };
    case 'NotConnected':
      return { title: t('methodologies.bindKind.notConnected'), next: t('methodologies.bindNext.notConnected') };
    case 'MonthNotLinked':
      return {
        title: t('methodologies.bindKind.monthNotLinked'),
        next: t('methodologies.bindNext.monthNotLinked', { months: months.map(formatMonthName).join(', ') }),
      };
    case 'OtherUnit':
      return { title: t('methodologies.bindKind.otherUnit'), next: t('methodologies.bindNext.otherUnit') };
    case 'SeveralUnits':
      return { title: t('methodologies.bindKind.severalUnits'), next: t('methodologies.bindNext.severalUnits') };
    case 'SwitchedOff':
      return { title: t('methodologies.bindKind.switchedOff'), next: t('methodologies.bindNext.switchedOff') };
    case 'Condition':
      return { title: t('methodologies.bindKind.condition'), next: t('methodologies.bindNext.condition') };
    case 'OtherTable':
      return { title: t('methodologies.bindKind.otherTable'), next: t('methodologies.bindNext.otherTable') };
    case 'FormulaColumn':
      return { title: t('methodologies.bindKind.formulaColumn'), next: t('methodologies.bindNext.formulaColumn') };
    case 'OtherName':
      return { title: t('methodologies.bindKind.otherName'), next: t('methodologies.bindNext.otherName') };
    case 'NotCompared':
      return { title: t('methodologies.bindKind.notCompared'), next: t('methodologies.bindNext.notCompared') };
  }
}

/** A result is lost; the other kinds are decisions of a person. */
const Problems: ReadonlySet<BindingState> = new Set<BindingState>([
  'ColumnDeleted',
  'OutputMissing',
  'OutputWithoutColumn',
  'NotConnected',
  'MonthNotLinked',
  'OtherUnit',
  'SeveralUnits',
]);

/** Kinds that are about a result without a binding: there are no rows to show. */
const WithoutRows: ReadonlySet<BindingState> = new Set<BindingState>(['OutputWithoutColumn', 'NotConnected', 'MonthNotLinked']);

/** «9 tables × 6 outputs», or the plain counts when not every table has every output. */
function sizeText(counts: BindingCountsDto): string {
  const tables = formatCount(counts.tables, 'methodologies.bindCount.tables');
  const outputs = formatCount(counts.outputs, 'methodologies.bindCount.outputs');

  return counts.pairs === counts.tables * counts.outputs ? `${tables} × ${outputs}` : `${tables}, ${outputs}`;
}

function versionName(version: BindingTemplateVersionDto): string {
  const name = localized(version.templateNameL10n);

  return `${name === '' ? version.templateCode : name} ${version.version}`;
}

function Names({ codes, total }: { readonly codes: readonly string[]; readonly total: number }): JSX.Element {
  const rest = total - Math.min(codes.length, NamesShown);

  return (
    <Text size="sm" title={codes.join(', ')}>
      {codes.length === 0 && '—'}
      {codes.slice(0, NamesShown).map((code, index) => (
        <Fragment key={code}>
          {index > 0 && ' '}
          {/* A line may end between two codes, never inside one: the column is as wide as its longest code. */}
          <span data-code="" style={{ whiteSpace: 'nowrap' }}>
            {index < Math.min(codes.length, NamesShown) - 1 ? `${code},` : code}
          </span>
        </Fragment>
      ))}
      {rest > 0 && ` ${t('methodologies.bindMore', { count: rest })}`}
    </Text>
  );
}

/** Equal problems with equal outputs are one line, so the kind and the codes name it. */
function issueKey(issue: BindingIssueDto): string {
  return [issue.state, ...issue.tableCodes, '|', ...issue.outputCodes, '|', ...issue.months].join(' ');
}

/** The part of the full list a line stands for. */
interface Narrowed {
  readonly state: BindingState;
  readonly versionId: number;
  readonly versionName: string;
}

interface IssuesProps {
  readonly version: BindingTemplateVersionDto;
  readonly onShow: (narrowed: Narrowed) => void;
}

function ShowButton({ version, issue, onShow }: IssuesProps & { readonly issue: BindingIssueDto }): JSX.Element | null {
  if (WithoutRows.has(issue.state)) return null;
  const { title } = kindText(issue.state);
  const name = versionName(version);

  return (
    <Button
      size="xs"
      variant="subtle"
      aria-label={t('methodologies.bindShowOf', { what: title, version: name })}
      onClick={() => onShow({ state: issue.state, versionId: version.templateVersionId, versionName: name })}
    >
      {t('methodologies.bindShow')}
    </Button>
  );
}

function IssuesTable({ version, onShow }: IssuesProps): JSX.Element {
  return (
    <Table.ScrollContainer minWidth={760} type="native">
      <Table withTableBorder data-testid="binding-issues">
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t('methodologies.bindWhat')}</Table.Th>
            <Table.Th>{t('methodologies.tableDefId')}</Table.Th>
            <Table.Th>{t('methodologies.outputCode')}</Table.Th>
            <Table.Th ta="right">{t('methodologies.bindColumns')}</Table.Th>
            <Table.Th>{t('methodologies.bindNextStep')}</Table.Th>
            <Table.Th />
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {version.issues.map((issue) => {
            const text = kindText(issue.state, issue.months);
            const problem = Problems.has(issue.state);

            return (
              <Table.Tr key={issueKey(issue)} data-binding-issue={issue.state}>
                <Table.Td>
                  <Stack gap="xs" align="flex-start">
                    <Text size="sm" fw={500}>
                      {text.title}
                    </Text>
                    {issue.state !== 'NotCompared' && (
                      <Badge size="xs" variant="outline" color={problem ? 'statusWarning' : 'gray'} miw="fit-content">
                        {problem ? t('methodologies.bindProblem') : t('methodologies.bindByHand')}
                      </Badge>
                    )}
                  </Stack>
                </Table.Td>
                <Table.Td>
                  <Names codes={issue.tableCodes} total={issue.counts.tables} />
                </Table.Td>
                <Table.Td>
                  <Names codes={issue.outputCodes} total={issue.counts.outputs} />
                </Table.Td>
                <Table.Td ta="right">{issue.counts.columns === 0 ? '—' : issue.counts.columns}</Table.Td>
                <Table.Td>
                  <Text size="sm">{text.next}</Text>
                </Table.Td>
                <Table.Td>
                  <ShowButton version={version} issue={issue} onShow={onShow} />
                </Table.Td>
              </Table.Tr>
            );
          })}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}

function CurrentVersion({
  version,
  scriptVersion,
  onShow,
}: IssuesProps & { readonly scriptVersion: string | null }): JSX.Element {
  const automatic = version.automatic.columns > 0;

  return (
    <Stack gap="xs" data-testid="binding-current-version">
      <div>
        <Text fw={600} data-testid="binding-automatic">
          {automatic
            ? t('methodologies.bindAutomatic', { size: sizeText(version.automatic) })
            : t('methodologies.bindNothingAutomatic')}
        </Text>
        <Text size="sm" c="dimmed">
          {versionName(version)}
          {automatic && `, ${formatCount(version.automatic.columns, 'methodologies.bindCount.columns')}`}
          {scriptVersion !== null && `. ${t('methodologies.bindCompared', { version: scriptVersion })}`}
        </Text>
      </div>
      {version.issues.length === 0 ? (
        <Text size="sm">{t('methodologies.bindAllFine')}</Text>
      ) : (
        <IssuesTable version={version} onShow={onShow} />
      )}
    </Stack>
  );
}

/** Versions that are not in use any more, and drafts: closed, one row each. */
function OtherVersions({
  versions,
  onShow,
}: {
  readonly versions: readonly BindingTemplateVersionDto[];
  readonly onShow: (narrowed: Narrowed) => void;
}): JSX.Element {
  const [opened, setOpened] = useState(false);
  const attention = versions.reduce(
    (sum, version) => sum + version.issues.reduce((columns, issue) => columns + issue.counts.columns, 0),
    0,
  );

  return (
    <Stack gap="xs" align="stretch" data-testid="binding-other-versions">
      <Group gap="xs">
        <Button size="xs" variant="default" aria-expanded={opened} onClick={() => setOpened(!opened)}>
          {t('methodologies.bindOtherVersions', { count: versions.length })}
        </Button>
        {attention > 0 && (
          <Text size="sm" c="dimmed">
            {t('methodologies.bindOtherAttention', { columns: formatCount(attention, 'methodologies.bindCount.columns') })}
          </Text>
        )}
      </Group>
      {opened && (
        <Table.ScrollContainer minWidth={640} type="native">
          <Table withTableBorder>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('methodologies.bindTemplateVersion')}</Table.Th>
                <Table.Th>{t('methodologies.status')}</Table.Th>
                <Table.Th>{t('methodologies.bindKind.automatic')}</Table.Th>
                <Table.Th>{t('methodologies.bindNotAutomatic')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {versions.map((version) => (
                <Table.Tr key={version.templateVersionId}>
                  <Table.Td>{versionName(version)}</Table.Td>
                  <Table.Td>
                    <StatusBadge kind="version" state={version.status} />
                  </Table.Td>
                  <Table.Td>{version.automatic.columns === 0 ? '—' : sizeText(version.automatic)}</Table.Td>
                  <Table.Td>
                    {version.issues.length === 0
                      ? '—'
                      : version.issues.map((issue) => (
                          <Group key={issueKey(issue)} gap="xs">
                            <Text size="sm" title={kindText(issue.state, issue.months).next}>
                              {`${kindText(issue.state).title}: ${sizeText(issue.counts)}`}
                            </Text>
                            <ShowButton version={version} issue={issue} onShow={onShow} />
                          </Group>
                        ))}
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
    </Stack>
  );
}

/** The full list, read from the server in pages only when somebody opens it; the search goes over all bindings. */
function FullList({
  methodologyId,
  total,
  narrowed,
  editable,
  onWiden,
  onEdit,
}: {
  readonly methodologyId: number;
  readonly total: number;
  readonly narrowed: Narrowed | null;
  readonly editable: boolean;
  readonly onWiden: () => void;
  readonly onEdit: (binding: CalculationBindingDto) => void;
}): JSX.Element {
  const [text, setText] = useState('');
  const search = useDebouncedFilter(text).trim();
  const input = useRef<HTMLInputElement | null>(null);

  // The list opens below the button that was pressed: the focus says where, and «Show» of another line moves it here again.
  useEffect(() => input.current?.focus(), [narrowed]);

  const filter: BindingFilter = {
    search,
    state: narrowed?.state ?? null,
    templateVersionId: narrowed?.versionId ?? null,
  };
  const list = useInfiniteQuery({
    queryKey: queryKeys.methodologies.bindingList(methodologyId, filter),
    queryFn: ({ pageParam }: { pageParam: string | null }) => calculationBindings(methodologyId, filter, pageParam),
    initialPageParam: null as string | null,
    getNextPageParam: (last, _pages, lastParam) => nextCursorOf(last, lastParam),
    // The rows stay while the next search is on its way.
    placeholderData: (previous) => previous,
  });
  const page = mergePages<BindingPageDto>(list.data?.pages, (row) => row.binding.id);
  const count = page?.totalCount ?? 0;
  const whole = search === '' && narrowed === null;

  return (
    <Stack gap="xs" data-testid="binding-list">
      <Group gap="xs" align="flex-end">
        <TextInput
          ref={input}
          type="search"
          size="xs"
          style={{ flex: 1 }}
          label={t('methodologies.bindingSearch')}
          value={text}
          onChange={(event) => setText(event.currentTarget.value)}
        />
        {text !== '' && (
          <Button
            size="xs"
            variant="default"
            onClick={() => {
              setText('');
              input.current?.focus();
            }}
          >
            {t('methodologies.bindingSearchClear')}
          </Button>
        )}
      </Group>
      {narrowed !== null && (
        <Group gap="xs">
          <Text size="sm">
            {t('methodologies.bindOnly', { what: kindText(narrowed.state).title, version: narrowed.versionName })}
          </Text>
          <Button size="xs" variant="subtle" onClick={onWiden}>
            {t('methodologies.bindWiden')}
          </Button>
        </Group>
      )}
      <AsyncBoundary<BindingPageDto>
        isPending={list.isPending}
        error={list.isFetchNextPageError ? null : list.error}
        data={page}
        skeleton="table"
        onRetry={() => void list.refetch()}
      >
        {(data) =>
          data.items.length === 0 ? (
            <Text size="sm" c="dimmed" role="status">
              {narrowed === null
                ? t('methodologies.bindingSearchNone', { count: formatNumber(total), text: search })
                : t('methodologies.bindNoneLeft')}
            </Text>
          ) : (
            <>
              <Table.ScrollContainer minWidth={760} type="native">
                <Table striped withTableBorder>
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t('methodologies.bindTemplateVersion')}</Table.Th>
                      <Table.Th>{t('methodologies.tableDefId')}</Table.Th>
                      <Table.Th>{t('methodologies.columnDefId')}</Table.Th>
                      <Table.Th>{t('methodologies.outputCode')}</Table.Th>
                      <Table.Th>{t('methodologies.matchJson')}</Table.Th>
                      <Table.Th>{t('methodologies.bindHow')}</Table.Th>
                      <Table.Th />
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {data.items.map((row) => (
                      <Table.Tr key={row.binding.id} data-binding-state={row.state}>
                        <Table.Td>{`${row.templateCode} ${row.templateVersion}`}</Table.Td>
                        <Table.Td>{row.binding.tableCode}</Table.Td>
                        <Table.Td>{row.binding.columnCode}</Table.Td>
                        <Table.Td>{row.binding.outputCode}</Table.Td>
                        <Table.Td>
                          {NoCondition.test(row.binding.matchJson) ? (
                            <Text size="sm" c="dimmed">
                              {t('methodologies.bindNoCondition')}
                            </Text>
                          ) : (
                            <Text size="sm" ff="monospace">
                              {row.binding.matchJson}
                            </Text>
                          )}
                        </Table.Td>
                        <Table.Td>{kindText(row.state).title}</Table.Td>
                        <Table.Td>
                          {/* A binding to a deleted column cannot be saved: there is nothing to edit. */}
                          {editable && row.state !== 'ColumnDeleted' && (
                            <Button size="xs" variant="subtle" onClick={() => onEdit(row.binding)}>
                              {t('methodologies.editFormula')}
                            </Button>
                          )}
                        </Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
              <InfiniteListFooter
                key={`${search}|${String(narrowed?.state)}|${String(narrowed?.versionId)}`}
                pager={list}
                shown={data.items.length}
                total={count}
                found={whole ? undefined : t('methodologies.bindingSearchFound', { found: count, count: total })}
              />
            </>
          )
        }
      </AsyncBoundary>
    </Stack>
  );
}

/**
 * ms-bindings-summary: the bindings of a methodology as its author needs them. Nearly all are created by the program when the
 * methodology is published, by the table and the outputs of the script: they are one line with numbers. Below it stands only what
 * is not so, equal cases of several tables as one line, each with the next step.
 */
export function BindingOverview({
  methodologyId,
  summary,
  editable,
  onEdit,
}: {
  readonly methodologyId: number;
  readonly summary: BindingSummaryDto;
  readonly editable: boolean;
  readonly onEdit: (binding: CalculationBindingDto) => void;
}): JSX.Element {
  const [listed, setListed] = useState(false);
  const [narrowed, setNarrowed] = useState<Narrowed | null>(null);
  const current = summary.templateVersions.filter((version) => version.isCurrent);
  const others = summary.templateVersions.filter((version) => !version.isCurrent);

  const show = (next: Narrowed): void => {
    setNarrowed(next);
    setListed(true);
  };

  return (
    <Stack gap="md">
      {current.map((version) => (
        <CurrentVersion key={version.templateVersionId} version={version} scriptVersion={summary.scriptVersion} onShow={show} />
      ))}
      {current.length === 0 && <Text size="sm">{t('methodologies.bindNoCurrent')}</Text>}
      {others.length > 0 && <OtherVersions versions={others} onShow={show} />}
      {summary.total > 0 && (
        <Group gap="xs">
          <Button
            size="xs"
            variant="default"
            aria-expanded={listed}
            onClick={() => {
              setNarrowed(null);
              setListed(!listed);
            }}
          >
            {listed ? t('methodologies.bindHideAll') : t('methodologies.bindShowAll', { count: formatNumber(summary.total) })}
          </Button>
        </Group>
      )}
      {listed && (
        <FullList
          methodologyId={methodologyId}
          total={summary.total}
          narrowed={narrowed}
          editable={editable}
          onWiden={() => setNarrowed(null)}
          onEdit={onEdit}
        />
      )}
    </Stack>
  );
}
