import type { JSX, ReactNode } from 'react';
import { Alert, Anchor, List, Stack, Text } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { LeftColumnsDto, MixedUnitsDto, TemplateConnectionsDto } from '@/api/types';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

/** How many lines of a kind are shown; the counts above them are always full. */
const LinesShown = 6;

/**
 * What the publication will connect (fx-publish-connects-columns), for the publish dialog: how many result columns get a methodology by
 * themselves and which stay empty, why and what to do; and which formulas combine amounts in different units. It does not block the
 * publication: an empty column is a normal step while the methodology is still being written.
 */
export function TemplateConnectionsNote({
  templateVersionId,
  enabled,
}: {
  readonly templateVersionId: number;
  /** Ask only while the dialog is open. */
  readonly enabled: boolean;
}): JSX.Element | null {
  const plan = useQuery({
    queryKey: queryKeys.templates.publishConnections(templateVersionId),
    queryFn: () => apiFetch<TemplateConnectionsDto>(`/api/v1/template-versions/${String(templateVersionId)}/publish-connections`),
    enabled,
    staleTime: 0,
    gcTime: 0,
    retry: false,
  });

  if (plan.error !== null) {
    return (
      <Text size="sm" c="dimmed" mb="sm" data-template-connections="failed">
        {t('templates.connections.failed')}
      </Text>
    );
  }

  return isEmpty(plan.data) ? null : (
    <Alert color={needsAttention(plan.data) ? 'statusWarning' : 'brand'} mb="sm" title={titleOf(plan.data)} data-template-connections="before">
      <Connections connections={plan.data} connectedText={t('templates.connections.willConnect', { count: formatNumber(plan.data.connectedColumns) })} />
    </Alert>
  );
}

/** What the publication has done: its own answer, which may differ from what the dialog said a minute before. Stays until it is closed. */
export function TemplateConnectionsAnswer({
  connections,
  onClose,
}: {
  readonly connections: TemplateConnectionsDto;
  readonly onClose: () => void;
}): JSX.Element | null {
  return isEmpty(connections) ? null : (
    <Alert
      color={needsAttention(connections) ? 'statusWarning' : 'statusSuccess'}
      title={titleOf(connections)}
      withCloseButton
      closeButtonLabel={t('common.close')}
      onClose={onClose}
      role="status"
      data-template-connections="after"
    >
      <Connections
        connections={connections}
        connectedText={t('templates.connections.connected', { count: formatNumber(connections.connectedColumns) })}
      >
        <Text size="sm">
          {t('templates.connections.later')}{' '}
          <Anchor component={Link} to="/admin/consistency" size="sm">
            {t('nav.consistency')}
          </Anchor>
        </Text>
      </Connections>
    </Alert>
  );
}

/** An old server answers a publication without a body: nothing to say. */
function isEmpty(connections: TemplateConnectionsDto | undefined): connections is undefined {
  return connections === undefined || (!hasColumns(connections) && mixedUnitsOf(connections).length === 0);
}

function hasColumns(connections: TemplateConnectionsDto): boolean {
  return (connections.connectedColumns ?? 0) > 0 || (connections.leftColumns ?? 0) > 0;
}

/** An old server does not send the list. */
function mixedUnitsOf(connections: TemplateConnectionsDto): readonly MixedUnitsDto[] {
  return (connections as Partial<TemplateConnectionsDto>).mixedUnits ?? [];
}

function needsAttention(connections: TemplateConnectionsDto): boolean {
  return connections.leftColumns > 0 || mixedUnitsOf(connections).length > 0;
}

function titleOf(connections: TemplateConnectionsDto): string {
  return t(hasColumns(connections) ? 'templates.connections.title' : 'templates.mixedUnits.title');
}

function Connections({
  connections,
  connectedText,
  children,
}: {
  readonly connections: TemplateConnectionsDto;
  readonly connectedText: string;
  /** Shown only with columns that stay empty. */
  readonly children?: ReactNode;
}): JSX.Element {
  const { connected, connectedColumns, left, leftColumns } = connections;
  const mixedUnits = mixedUnitsOf(connections);
  return (
    <Stack gap="xs">
      {connectedColumns > 0 && (
        <div data-connected={connectedColumns}>
          <Text size="sm" fw={600}>
            {connectedText}
          </Text>
          <List size="sm">
            {connected.slice(0, LinesShown).map((line, index) => (
              <List.Item key={index}>
                {t('templates.connections.connectedLine', {
                  table: tableName(line),
                  methodology: localized(line.methodologyNameL10n),
                  count: formatNumber(line.columns),
                })}
              </List.Item>
            ))}
          </List>
          <More count={connected.length - LinesShown} />
        </div>
      )}
      {leftColumns > 0 && (
        <div data-left={leftColumns}>
          <Text size="sm" fw={600}>
            {t('templates.connections.left', { count: formatNumber(leftColumns) })}
          </Text>
          <List size="sm">
            {left.slice(0, LinesShown).map((line, index) => (
              <List.Item key={index} data-reason={line.reason}>
                <strong>{`${tableName(line)}: ${columnNames(line)}`}</strong>
                <Text size="sm">{reasonText(line)}</Text>
              </List.Item>
            ))}
          </List>
          <More count={left.length - LinesShown} />
          {children}
        </div>
      )}
      {mixedUnits.length > 0 && (
        <div data-mixed-units={mixedUnits.length}>
          <Text size="sm" fw={600}>
            {t('templates.mixedUnits.count', { count: formatNumber(mixedUnits.reduce((sum, line) => sum + line.formulas, 0)) })}
          </Text>
          <List size="sm">
            {mixedUnits.slice(0, LinesShown).map((line, index) => (
              <List.Item key={index}>
                <strong>{`${tableName(line)}: ${namesWithRest(line.namesL10n, line.formulas)}`}</strong>
                <Text size="sm">{unitsText(line)}</Text>
              </List.Item>
            ))}
          </List>
          <More count={mixedUnits.length - LinesShown} />
          <Text size="sm">{t('templates.mixedUnits.whatToDo')}</Text>
        </div>
      )}
    </Stack>
  );
}

function More({ count }: { readonly count: number }): JSX.Element | null {
  return count > 0 ? (
    <Text size="sm" c="dimmed">
      {t('templates.connections.more', { count: formatNumber(count) })}
    </Text>
  ) : null;
}

function tableName(line: Pick<LeftColumnsDto, 'sheetNameL10n' | 'tableNameL10n'>): string {
  const sheet = localized(line.sheetNameL10n);
  const table = localized(line.tableNameL10n);
  return sheet === table ? table : `${sheet} · ${table}`;
}

function columnNames(line: LeftColumnsDto): string {
  return namesWithRest(line.columnNamesL10n, line.columns);
}

/** Which units meet in the formulas. */
function unitsText(line: MixedUnitsDto): string {
  const units = [...new Set(line.unitsL10n.map((name) => localized(name)))].join(', ');
  if (units === '') return t('templates.mixedUnits.chosen');
  return t(line.chosenInRows ? 'templates.mixedUnits.unitsAndChosen' : 'templates.mixedUnits.units', { units });
}

function namesWithRest(shown: LeftColumnsDto['columnNamesL10n'], count: number): string {
  const names = [...new Set(shown.map((name) => localized(name)))].join(', ');
  const rest = count - shown.length;
  return rest > 0 ? `${names}, ${t('templates.connections.more', { count: formatNumber(rest) })}` : names;
}

/** Why the column stays empty and what the author can do next. */
function reasonText(line: LeftColumnsDto): string {
  const methodologies = line.methodologies.map((name) => localized(name)).join(', ');
  switch (line.reason) {
    case 'NoResult':
      return t('templates.connections.noResult');
    case 'SeveralResults':
      return t('templates.connections.severalResults', { methodologies });
    case 'SwitchedOff':
      return t('templates.connections.switchedOff');
    case 'ChangedByPerson':
      return t('templates.connections.changedByPerson', { methodologies });
    case 'SeveralTemplates':
      return t('templates.connections.severalTemplates', { methodologies });
    case 'YearColumn':
      return t('templates.connections.yearColumn');
    case 'Cycle':
      return t('templates.connections.cycle', { methodologies });
    case 'OtherUnit':
      return t('templates.connections.otherUnit', { methodologies });
    case 'SeveralUnits':
      return t('templates.connections.severalUnits', { methodologies });
  }
}
