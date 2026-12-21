import type { JSX } from 'react';
import { Badge, Button, Group, List, Modal, Stack, Text, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { sourceEntityLabel } from '@/features/mapping/piafCatalogApi';
import { useColumnChain, type ColumnChainBranch, type ColumnChainCollector } from './api';

/** The «collected from» row: the source, the entity («kind · owner › code») and the source field. */
export function collectorText(c: ColumnChainCollector): string {
  return t('piflow.chainCollected', {
    source: c.sourceCode,
    entity: sourceEntityLabel(c.entityKind, c.ownerCode, c.entityCode),
    field: c.sourceField,
  });
}

/** What the branch does with a column when there are no template columns (constant, empty, service, join). */
function branchNote(branch: ColumnChainBranch): string | null {
  if (branch.joinKind !== null && branch.joinKind !== undefined) return t('piflow.chainJoined', { kind: branch.joinKind });
  switch (branch.mapKind) {
    case 'constant':
      return t('piflow.chainConstant', { value: branch.value ?? '' });
    case 'service':
      return t('piflow.chainService', { value: branch.value ?? '' });
    case 'empty':
      return t('piflow.chainEmpty');
    default:
      return null;
  }
}

/** Flow view column kind (`CalcSubjectViewColumnKind`): input, methodology result, permit, service. */
function calcKindLabel(kind: string): string {
  switch (kind) {
    case 'Input':
      return t('piflow.chainCalcKind.Input');
    case 'Output':
      return t('piflow.chainCalcKind.Output');
    case 'Permit':
      return t('piflow.chainCalcKind.Permit');
    case 'Service':
      return t('piflow.chainCalcKind.Service');
    default:
      return kind;
  }
}

/** The «External calculation» source branch: the flow, its methodology and where in the flow the column comes from. */
function CalcBranch({ branch, calc }: { readonly branch: ColumnChainBranch; readonly calc: NonNullable<ColumnChainBranch['calcSubject']> }): JSX.Element {
  const note = branchNote(branch);
  return (
    <Stack gap="xs" data-chain-branch={branch.sourceOrdinal} data-chain-calc={calc.code}>
      <Title order={3} size="h6">
        {t('piflow.chainCalcBranch', { ordinal: branch.sourceOrdinal, code: calc.code })}
      </Title>
      {!calc.found && (
        <Text size="sm" c="dimmed">
          {t('piflow.chainCalcMissing')}
        </Text>
      )}
      {calc.found && !calc.isActive && (
        <Text size="sm" c="dimmed">
          {t('piflow.chainCalcInactive')}
        </Text>
      )}
      {note !== null && (
        <Text size="sm" c="dimmed">
          {note}
        </Text>
      )}
      {calc.methodologyCode !== null && calc.methodologyCode !== undefined && (
        <Text size="sm">{t('piflow.chainCalcMethodology', { methodology: calc.methodologyCode })}</Text>
      )}
      {calc.columnName !== null && calc.columnName !== undefined && (
        <Stack gap="xs" pl="sm" data-chain-column={calc.columnName}>
          <Text size="sm" fw={600}>
            {t('piflow.chainCalcColumn', { column: calc.columnName })}
          </Text>
          {calc.columnKind !== null && calc.columnKind !== undefined && (
            <Text size="sm">
              {t('piflow.chainCalcColumnFrom', {
                kind: calcKindLabel(calc.columnKind),
                source: calc.sourceName ?? '',
              })}
            </Text>
          )}
        </Stack>
      )}
    </Stack>
  );
}

function Branch({ branch }: { readonly branch: ColumnChainBranch }): JSX.Element {
  const note = branchNote(branch);
  if (branch.calcSubject !== null && branch.calcSubject !== undefined) {
    return <CalcBranch branch={branch} calc={branch.calcSubject} />;
  }

  return (
    <Stack gap="xs" data-chain-branch={branch.sourceOrdinal}>
      <Title order={3} size="h6">
        {t('piflow.chainBranch', {
          ordinal: branch.sourceOrdinal,
          template: branch.templateCode,
          sheet: branch.sheetCode,
          table: branch.tableCode,
        })}
      </Title>
      {note !== null && (
        <Text size="sm" c="dimmed">
          {note}
        </Text>
      )}
      {branch.columns.map((column) => (
        <Stack key={column.columnCode} gap="xs" pl="sm" data-chain-column={column.columnCode}>
          <Text size="sm" fw={600}>
            {t('piflow.chainColumn', { column: column.columnCode })}
          </Text>
          {!column.found && (
            <Text size="sm" c="dimmed">
              {t('piflow.chainNotFound')}
            </Text>
          )}
          {column.found && column.collectedBy.length === 0 && column.writtenBy.length === 0 && (
            <Text size="sm" c="dimmed">
              {t('piflow.chainManual')}
            </Text>
          )}
          <List size="sm" spacing="xs">
            {column.collectedBy.map((c) => (
              <List.Item key={`c-${String(c.entityId)}-${c.sourceField}`}>{collectorText(c)}</List.Item>
            ))}
            {column.writtenBy.map((m) => (
              <List.Item key={`m-${String(m.id)}-${m.outputCode}`}>
                <Group gap="xs">
                  <Badge variant="light" color="gray" size="sm">
                    {t('piflow.chainMethodologyBadge')}
                  </Badge>
                  <Text size="sm">{t('piflow.chainWrittenBy', { methodology: m.code, output: m.outputCode })}</Text>
                </Group>
                <List size="sm" withPadding spacing="xs">
                  {m.inputs.map((input) => (
                    <List.Item key={input.fieldCode} data-chain-input={input.fieldCode}>
                      {input.fieldCode === '*'
                        ? t('piflow.chainInputAll')
                        : input.collectedBy.length === 0
                        ? t('piflow.chainInputEntered', { field: input.fieldCode })
                        : `${t('piflow.chainReads', { field: input.fieldCode })} ← ${input.collectedBy.map(collectorText).join('; ')}`}
                    </List.Item>
                  ))}
                </List>
              </List.Item>
            ))}
          </List>
        </Stack>
      ))}
    </Stack>
  );
}

/**
 * PI-FLOW-B (`D-600`, human's Q4 «Chain from a report column to PI? — of course»): «Show chain» of a report dataset column —
 * for each dataset source: the template table column → the methodology that writes it, → the fields the script reads, → the collection entity →
 * the source. Read-only; based on the saved draft.
 */
export function ColumnChainModal({
  datasetId,
  column,
  dirty,
  onClose,
}: {
  readonly datasetId: number;
  /** Dataset column; `null` — the window is closed. */
  readonly column: string | null;
  /** The screen has unsaved changes — the chain does not see them. */
  readonly dirty: boolean;
  readonly onClose: () => void;
}): JSX.Element {
  const chain = useColumnChain(datasetId, column ?? '', column !== null);

  return (
    <Modal opened={column !== null} onClose={onClose} size="lg" title={t('piflow.chainTitle', { column: column ?? '' })}>
      <Stack gap="md" data-column-chain="">
        <Text size="sm" c="dimmed">
          {chain.data === undefined || chain.data.fromDraft ? t('piflow.chainFromDraft') : t('piflow.chainFromPublished')}
          {dirty ? ` ${t('piflow.chainUnsaved')}` : ''}
        </Text>
        <ErrorAlert error={chain.error} onRetry={() => void chain.refetch()} />
        {chain.isPending && column !== null && (
          <Text size="sm" c="dimmed">
            {t('piflow.chainLoading')}
          </Text>
        )}
        {chain.data?.branches.map((branch) => <Branch key={branch.sourceOrdinal} branch={branch} />)}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t('piflow.chainClose')}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}
