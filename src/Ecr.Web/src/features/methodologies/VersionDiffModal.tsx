import { useState, type JSX } from 'react';
import { Badge, Group, Select, Stack, Table, Text } from '@mantine/core';
import { ResizableModal } from '@/shared/ui/ResizableModal';
import { useQuery } from '@tanstack/react-query';
import type { MethodologyDraftVersionDto } from '@/api/types';
import { methodologyVersionDiff } from '@/features/methodologies/api';
import { DiffFieldLabel } from '@/features/methodologies/DiffFieldLabel';
import {
  defaultBaseVersion,
  DiffKinds,
  groupDiff,
  type DiffKind,
  type MethodologyDiffItem,
} from '@/features/methodologies/versionDiff';
import { t } from '@/shared/i18n';
import '@/features/templates/versionDiff.css';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { toneFills, type StatusTone } from '@/shared/ui/StatusBadge';

interface VersionDiffModalProps {
  readonly methodologyId: number;
  readonly versions: readonly MethodologyDraftVersionDto[];

  /** The "after" version; `null` — the dialog is closed. */
  readonly target: MethodologyDraftVersionDto | null;
  readonly onClose: () => void;
}

/**
 * Comparison of two methodology versions (`BE-25`, mockup `mv-compare`).
 *
 * ⛔ Only formulas, constants and test cases — exactly what the server compares.
 * Binding rules and numeric mode are not in the response, so they are not here either:
 * an empty "rules" group would read as "rules are identical", and that is untrue.
 */
export function VersionDiffModal({
  methodologyId,
  versions,
  target,
  onClose,
}: VersionDiffModalProps): JSX.Element {
  return (
    <ResizableModal
      sizeKey="methodology.versionDiff"
      opened={target !== null}
      onClose={onClose}
      title={t('methodologies.compareTitle', { version: target?.versionNumber ?? '' })}
      size="min(95vw, 1800px)"
    >
      {/* ⚠ `key`: the default base is computed anew for each version. */}
      {target !== null && (
        <DiffBody key={target.id} methodologyId={methodologyId} versions={versions} target={target} />
      )}
    </ResizableModal>
  );
}

function DiffBody({
  methodologyId,
  versions,
  target,
}: {
  methodologyId: number;
  versions: readonly MethodologyDraftVersionDto[];
  target: MethodologyDraftVersionDto;
}): JSX.Element {
  const [baseId, setBaseId] = useState<string | null>(() => {
    const base = defaultBaseVersion(versions, target.id);
    return base === undefined ? null : String(base.id);
  });

  const diff = useQuery({
    // ⚠ The `methodologies` prefix — so that invalidating the domain affects this too.
    queryKey: ['methodologies', 'versionDiff', methodologyId, target.id, baseId],
    queryFn: () => methodologyVersionDiff(methodologyId, target.id, Number(baseId)),
    enabled: baseId !== null,
  });

  return (
    <Stack gap="sm">
      <Select
        label={t('methodologies.compareBase')}
        description={t('methodologies.compareBaseHint')}
        allowDeselect={false}
        value={baseId}
        data={versions
          .filter((version) => version.id !== target.id)
          .map((version) => ({
            value: String(version.id),
            label: `${version.versionNumber} · ${versionStateLabel(version.status)}`,
          }))}
        onChange={setBaseId}
      />

      <Text size="sm" c="dimmed">
        {t('methodologies.compareScope')}
      </Text>

      {/* ⛔ A refusal — separately, not as an empty result (L10): "no changes" on
          a server refusal would mean "safe to publish, nothing changed". */}
      {baseId !== null && (
        <AsyncBoundary<MethodologyDiffItem[]>
          isPending={diff.isPending}
          error={diff.error}
          data={diff.data?.items}
          isEmpty={() => false}
          skeleton="table"
          onRetry={() => void diff.refetch()}
        >
          {(items) => <DiffResult items={items} />}
        </AsyncBoundary>
      )}
    </Stack>
  );
}

/** Comparison result; an empty list — a separate sentence, without any badge. */
function DiffResult({ items }: { items: readonly MethodologyDiffItem[] }): JSX.Element {
  if (items.length === 0) {
    return (
      <Text size="sm" data-testid="version-diff-same">
        {t('methodologies.compareSame')}
      </Text>
    );
  }

  const groups = groupDiff(items);

  return (
    <Stack gap="md" className="ecr-version-diff-scroll" data-testid="version-diff-scroll">
      {DiffKinds.filter((kind) => groups[kind].length > 0).map((kind) => (
        <section key={kind} aria-label={kindLabel(kind)} data-diff-kind={kind}>
          <Text fw={600} mb="xs">
            {kindLabel(kind)}
          </Text>

          <Table striped withTableBorder className="ecr-sticky-head">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t('methodologies.code')}</Table.Th>
                <Table.Th>{t('methodologies.change')}</Table.Th>
                <Table.Th>{t('methodologies.changedFields')}</Table.Th>
                <Table.Th>{t('methodologies.before')}</Table.Th>
                <Table.Th>{t('methodologies.after')}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {groups[kind].map((item) => (
                <Table.Tr key={itemKey(item)} data-change={item.change}>
                  <Table.Td>
                    <Text size="sm">{item.code}</Text>
                    <ConstantScope item={item} />
                  </Table.Td>
                  <Table.Td>
                    <ChangeBadge change={item.change} />
                  </Table.Td>
                  <Table.Td>
                    {item.changedFields.length === 0 ? (
                      '—'
                    ) : (
                      <Group gap="xs" data-testid="diff-changed-fields">
                        {item.changedFields.map((field) => (
                          <Text key={field} span size="sm" data-diff-field={field}>
                            <DiffFieldLabel field={field} />
                          </Text>
                        ))}
                      </Group>
                    )}
                  </Table.Td>
                  <Table.Td>
                    <Value kind={kind} value={item.before} />
                  </Table.Td>
                  <Table.Td>
                    <Value kind={kind} value={item.after} />
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </section>
      ))}
    </Stack>
  );
}

/** A constant is code + category + substance + date (`ФВ-16.5`); without them two variants cannot be told apart. */
function ConstantScope({ item }: { item: MethodologyDiffItem }): JSX.Element | null {
  const parts = [
    item.category === null ? null : `${t('methodologies.category')}: ${item.category}`,
    item.substanceEntryId === null ? null : `#${String(item.substanceEntryId)}`,
    item.validFrom === null ? null : `${t('methodologies.validFrom')}: ${item.validFrom}`,
  ].filter((part): part is string => part !== null);

  if (parts.length === 0) return null;

  return (
    <Text size="xs" c="dimmed">
      {parts.join(' · ')}
    </Text>
  );
}

/** The main value; a formula in monospace, because every character matters in an expression. */
function Value({ kind, value }: { kind: DiffKind; value: string | null }): JSX.Element {
  if (value === null) return <>—</>;

  return kind === 'Formula' ? (
    <Text size="sm" ff="monospace" data-testid="diff-formula">
      {value}
    </Text>
  ) : (
    <Text size="sm">{value}</Text>
  );
}

const ChangeTones: Readonly<Record<MethodologyDiffItem['change'], StatusTone>> = {
  Added: 'info',
  Removed: 'danger',
  Changed: 'warning',
};

function ChangeBadge({ change }: { change: MethodologyDiffItem['change'] }): JSX.Element {
  const fill = toneFills[ChangeTones[change]];

  return (
    <Badge size="sm" miw="fit-content" variant="default" c={fill.text} bg={fill.bg} data-change-badge={change}>
      {changeLabel(change)}
    </Badge>
  );
}

// ⚠ Each key as a separate literal: the catalogue guard (`EndpointCoverageTests`)
// sees only literals, while a key in a variable would require an entry in its list.
function changeLabel(change: MethodologyDiffItem['change']): string {
  switch (change) {
    case 'Added':
      return t('methodologies.changeAdded');
    case 'Removed':
      return t('methodologies.changeRemoved');
    case 'Changed':
      return t('methodologies.changeChanged');
  }
}

function kindLabel(kind: DiffKind): string {
  switch (kind) {
    case 'Formula':
      return t('methodologies.formulas');
    case 'Constant':
      return t('methodologies.constants');
    case 'TestCase':
      return t('methodologies.tests');
  }
}

function versionStateLabel(status: MethodologyDraftVersionDto['status']): string {
  switch (status) {
    case 'Published':
      return t('status.version.Published');
    case 'Deprecated':
      return t('status.version.Deprecated');
    default:
      return t('status.version.Draft');
  }
}

function itemKey(item: MethodologyDiffItem): string {
  return [
    item.kind,
    item.code,
    item.category ?? '',
    String(item.substanceEntryId ?? ''),
    item.validFrom ?? '',
  ].join('|');
}
