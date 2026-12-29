import { useState, type JSX } from 'react';
import { Anchor, Badge, Group, List, Modal, Skeleton, Stack, Text, Title } from '@mantine/core';
import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { RegistryEntryDto } from '@/api/types';
import { todayDateOnly } from '@/shared/format';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import {
  hasNamedReferences,
  loadEntryUsage,
  type EntryUsageReport,
  type FieldReferences,
} from './entryUsage';

/** The address of the registry entry list with search by code — the entry is opened there. */
function entryLink(registryCode: string, entryCode: string): string {
  const params = new URLSearchParams({ code: registryCode, q: entryCode });

  return `/admin/registries?${params.toString()}`;
}

/**
 * The cache key of the entry report.
 *
 * ⚠ Here, not in `api/queryKeys.ts` (a shared file). The shape is under `['registries', …]`, so
 * `queryKeys.registries.all()` invalidates this entry too — after a registry edit the report is re-read.
 */
function entryUsageKey(code: string, id: number, asOf: string): readonly unknown[] {
  return ['registries', 'entry-usage', code, id, asOf] as const;
}

export interface EntryUsageModalProps {
  /** The code of the registry the entry belongs to. */
  readonly registryCode: string;
  /** The entry; `null` — the dialog is closed. */
  readonly entry: RegistryEntryDto | null;
  /** Already loaded entries of this registry — child ones are taken from them. */
  readonly siblings: readonly RegistryEntryDto[];
  readonly onClose: () => void;
}

/**
 * "Where used" of a registry entry (FR-8.14).
 *
 * ⚠ `export default` is a `React.lazy()` requirement: the dialog loads as a separate chunk only on click.
 */
export default function EntryUsageModal({
  registryCode,
  entry,
  siblings,
  onClose,
}: EntryUsageModalProps): JSX.Element {
  return (
    <Modal
      opened={entry !== null}
      onClose={onClose}
      size="lg"
      title={t('registries.entryUsage.title', { code: entry?.code ?? '' })}
    >
      {entry !== null && (
        <EntryUsageBody registryCode={registryCode} entry={entry} siblings={siblings} />
      )}
    </Modal>
  );
}

function EntryUsageBody({
  registryCode,
  entry,
  siblings,
}: {
  registryCode: string;
  entry: RegistryEntryDto;
  siblings: readonly RegistryEntryDto[];
}): JSX.Element {
  // ⚠ The date is fixed at dialog opening: otherwise crossing midnight would change the key and
  // re-read the report in the middle of reading. ⛔ L9-42: exactly `useState` — a call of `todayDateOnly()` in the body
  // was evaluated on EVERY render and fixed nothing.
  const [asOf] = useState(todayDateOnly);

  const report = useQuery({
    queryKey: entryUsageKey(registryCode, entry.id, asOf),
    queryFn: () => loadEntryUsage(registryCode, entry, siblings, asOf),
  });

  // ⛔ Branch order: `error` → `isPending` → data. A refusal is NOT "used nowhere" (`L10`).
  const { lost, notice } = keptRead(report);
  if (lost !== null) return lost;

  if (report.data === undefined) {
    return <Skeleton height={160} radius="sm" data-entry-usage="pending" />;
  }

  return (
    <>
      {notice}
      <EntryUsageReportView registryCode={registryCode} report={report.data} asOf={asOf} />
    </>
  );
}

/** The report — separate from the request, so tests check the presentation without the network. */
export function EntryUsageReportView({
  registryCode,
  report,
  asOf,
}: {
  registryCode: string;
  report: EntryUsageReport;
  asOf: string;
}): JSX.Element {
  return (
    <Stack gap="md" data-entry-usage="report">
      {/* Always and to everybody: shown only when something was left out, it would tell the reader that there is something. */}
      <Text size="sm" data-usage-closed="">
        {t('usage.closedNotCounted')}
      </Text>

      {!hasNamedReferences(report) && (
        <Text size="sm" fw={600} data-entry-usage="none-named">
          {t('registries.entryUsage.noneNamed')}
        </Text>
      )}

      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('registries.entryUsage.fieldsTitle')}
        </Title>
        <Text size="xs" c="dimmed">
          {t('registries.entryUsage.asOfNote', { date: asOf })}
        </Text>
        {report.fields.length === 0 ? (
          <Text size="sm" data-entry-usage="fields-none">
            {t('registries.entryUsage.noFields')}
          </Text>
        ) : (
          report.fields.map((group) => (
            <FieldGroup key={`${group.field.registryCode}.${group.field.fieldCode}`} group={group} />
          ))
        )}
      </Stack>

      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('registries.entryUsage.childrenTitle')}
        </Title>
        {report.children.length === 0 ? (
          <Text size="sm" data-entry-usage="children-none">
            {t('registries.entryUsage.none')}
          </Text>
        ) : (
          <List listStyleType="none" spacing="xs" data-entry-usage="children">
            {report.children.map((child) => (
              <List.Item key={child.id}>
                <Anchor component={Link} to={entryLink(registryCode, child.code)} size="sm">
                  {child.code}
                </Anchor>{' '}
                <Text span size="sm" c="dimmed">
                  {child.display}
                </Text>
              </List.Item>
            ))}
          </List>
        )}
      </Stack>

      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('registries.entryUsage.substancesTitle')}
        </Title>
        {report.substances.length === 0 ? (
          <Text size="sm" data-entry-usage="substances-none">
            {t('registries.entryUsage.none')}
          </Text>
        ) : (
          <List listStyleType="none" spacing="xs" data-entry-usage="substances">
            {report.substances.map((substance) => (
              <List.Item key={substance.id}>
                {substance.route === null ? (
                  <Text size="sm">{t('registries.entryUsage.substanceLink')}</Text>
                ) : (
                  <Anchor component={Link} to={substance.route} size="sm">
                    {t('registries.entryUsage.substanceLink')}
                  </Anchor>
                )}{' '}
                <Text span size="xs" c="dimmed">
                  {substance.id}
                </Text>
              </List.Item>
            ))}
          </List>
        )}
      </Stack>

      <Stack gap="xs">
        <Title order={3} size="h5">
          {t('registries.entryUsage.documentsTitle')}
        </Title>
        <Text size="xs" c="dimmed">
          {t('registries.entryUsage.documentsHint')}
        </Text>
        {report.documents.length === 0 ? (
          <Text size="sm" data-entry-usage="documents-none">
            {t('registries.entryUsage.none')}
          </Text>
        ) : (
          <List listStyleType="none" spacing="xs" data-entry-usage="documents">
            {report.documents.map((use) => (
              <List.Item key={use.id}>
                {use.route === null ? (
                  <Text span size="sm">
                    {use.label}
                  </Text>
                ) : (
                  <Anchor component={Link} to={use.route} size="sm">
                    {use.label}
                  </Anchor>
                )}{' '}
                {use.name !== null && (
                  <Text span size="sm" c="dimmed">
                    {use.name}
                  </Text>
                )}
              </List.Item>
            ))}
          </List>
        )}
        {report.documentsTotal > report.documents.length && (
          <Text size="xs" c="dimmed" data-entry-usage="documents-truncated">
            {t('registries.entryUsage.fieldShown', {
              shown: report.documents.length,
              total: report.documentsTotal,
            })}
          </Text>
        )}
      </Stack>

      {(report.columns.length > 0 || report.dataInDocuments) && (
        <Stack gap="xs">
          <Title order={3} size="h5">
            {t('registries.entryUsage.columnsTitle')}
          </Title>
          <Text size="xs" c="dimmed">
            {t('registries.entryUsage.columnsHint')}
          </Text>
          {report.dataInDocuments && (
            <Text size="sm" data-entry-usage="data">
              {t('registries.usageDataInDocuments')}
            </Text>
          )}
          <List listStyleType="none" spacing="xs" data-entry-usage="columns">
            {report.columns.map((column) => (
              <List.Item key={column.id}>
                {column.route === null ? (
                  <Text size="sm">{column.label}</Text>
                ) : (
                  <Anchor component={Link} to={column.route} size="sm">
                    {column.label}
                  </Anchor>
                )}
              </List.Item>
            ))}
          </List>
        </Stack>
      )}

      {report.truncated && (
        <Text size="sm" c="statusWarning" data-entry-usage="truncated">
          {t('registries.entryUsage.truncated')}
        </Text>
      )}

      {/* ⛔ The report boundary is named directly: the server counts these kinds of references (deletion refusal), but
          does not list them by name per entry. Silence here would read as "there are none". Cells and headers
          of documents from ФВ-8.14 are listed above (the documents section). */}
      <Text size="sm" c="dimmed" data-entry-usage="not-listed">
        {t('registries.entryUsage.notListed')}
      </Text>
    </Stack>
  );
}

function FieldGroup({ group }: { group: FieldReferences }): JSX.Element {
  const { field } = group;

  return (
    <Stack gap="xs" data-entry-usage-field={`${field.registryCode}.${field.fieldCode}`}>
      <Group gap="xs">
        {field.route === null ? (
          <Text size="sm" fw={600}>
            {field.registryCode}
          </Text>
        ) : (
          <Anchor component={Link} to={field.route} size="sm" fw={600}>
            {field.registryCode}
          </Anchor>
        )}
        <Badge size="xs" variant="light">
          {field.fieldCode}
        </Badge>
        {group.status === 'ok' && (
          <Text size="xs" c="dimmed">
            {t('registries.entryUsage.fieldCount', { count: group.total })}
          </Text>
        )}
      </Group>

      {group.status === 'error' ? (
        <ErrorAlert error={group.error} />
      ) : group.rows.length === 0 ? (
        <Text size="sm">{t('registries.entryUsage.none')}</Text>
      ) : (
        <>
          <List listStyleType="none" spacing="xs">
            {group.rows.map((row) => (
              <List.Item key={row.id}>
                <Anchor component={Link} to={entryLink(field.registryCode, row.code)} size="sm">
                  {row.code}
                </Anchor>{' '}
                <Text span size="sm" c="dimmed">
                  {row.display}
                </Text>
              </List.Item>
            ))}
          </List>
          {group.total > group.rows.length && (
            <Text size="xs" c="dimmed" data-entry-usage="field-truncated">
              {t('registries.entryUsage.fieldShown', { shown: group.rows.length, total: group.total })}
            </Text>
          )}
        </>
      )}
    </Stack>
  );
}
