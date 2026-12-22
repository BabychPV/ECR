import type { JSX } from 'react';
import { useState } from 'react';
import { Badge, Group, Stack, Table, Text, Title } from '@mantine/core';
import type { MappingPreview } from '@/api/types';
import { DeleteMappingAction } from './DeleteMappingAction';
import { target } from './MappingGaps';
import { outcomeColor, outcomeLabel } from './outcome';
import { PauseResumeAction } from './PauseResumeAction';
import { PausedBadge, mappingCounts } from './paused';
import { UnitChangeAction } from './UnitChangeAction';
import { toneFills } from '@/shared/ui/StatusBadge';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';
import { ListPartNote } from '@/shared/ui/ListPartNote';

/**
 * Key for "the unit-change banner for this mapping was dismissed in this session".
 *
 * ⚠ `detectedAt`, and not only `fieldMapId`: if collection notices a unit change
 * AGAIN AFTER the person dismissed the previous banner ("No, this is a source
 * error"), it is a NEW event with a new detection time — and it has the right to its
 * own banner, not a silent hiding through an id match.
 */
function pendingBannerKey(fieldMapId: number, detectedAtUtc: string): string {
  return `${String(fieldMapId)}:${detectedAtUtc}`;
}

/**
 * Mappings and the real rows of the source (`FR-13.14`).
 *
 * ⛔ First — what will land in the cell, then — the rows this number came from.
 * The order is not cosmetic: the question "why exactly this in the cell" cannot be closed without the folded
 * value next to the series without downloading the data by hand.
 *
 * ⚠ The values are shown **in the SOURCE unit** — that is how they are stored
 * (`FR-16.10`, `D-79`). So both units are shown: the discrepancy between them is the
 * most frequent source of silent divergences in numbers (`FR-16.9`).
 */
export function MappingRows({
  preview,
  allowed = false,
}: {
  readonly preview: MappingPreview;

  /**
   * Whether the session has the `Integration.Manage` right — the same right under which the
   * page hides the "Add mapping" button (`MappingPreviewPage.tsx`).
   *
   * ⚠ `false` by default, not a required prop: the existing tests and the
   * `MappingGaps` neighbour render the table without a session at all, and without a default
   * every call would have to be touched for a prop they do not need.
   */
  readonly allowed?: boolean;
}): JSX.Element {
  const counts = mappingCounts(preview.fields);

  // ⚠ The state lives HERE, not in `UnitChangeAction`: the dismissed banner determines which
  // OF THE TWO ROWS to draw for a field (the banner or an ordinary paused row), not how
  // the banner itself looks.
  const [dismissedPending, setDismissedPending] = useState<ReadonlySet<string>>(new Set());

  return (
    <Stack gap="lg">
      <Stack gap="xs">
        <Title order={2} size="h4">
          {t('mapping.maps')}
        </Title>

        {/* ⚠ Only when there is a pause: "0 paused" under every healthy
            mapping is noise, and the ones in effect by the server are counted the same as here. */}
        {counts.paused > 0 && (
          <Text size="sm" c="dimmed" data-testid="mapping-counts">
            {t('mapping.mapsSummary', { active: counts.active, paused: counts.paused })}
          </Text>
        )}

        <Table striped highlightOnHover className="ecr-sticky-head">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('mapping.field')}</Table.Th>
              <Table.Th>{t('mapping.target')}</Table.Th>
              <Table.Th>{t('mapping.aggregation')}</Table.Th>
              <Table.Th>{t('mapping.units')}</Table.Th>
              <Table.Th>{t('mapping.points')}</Table.Th>
              <Table.Th>{t('mapping.folded')}</Table.Th>
              <Table.Th>{t('mapping.outcome')}</Table.Th>
              {/* ⚠ Without a label, like "actions" in `SourcesPage.tsx`: the column
                  is visible only to those with the `Integration.Manage` right, and
                  it needs no name — the button itself names its action. */}
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {preview.fields.map((field) => {
              const pending = field.pendingSourceUnitChange;
              const bannerKey = pending === null ? null : pendingBannerKey(field.fieldMapId, pending.detectedAt);

              if (bannerKey !== null && !dismissedPending.has(bannerKey)) {
                return (
                  <Table.Tr key={field.fieldMapId} data-mapping-state="pending-unit-change">
                    <Table.Td>{field.sourceField}</Table.Td>
                    {/* ⚠ `colSpan={7}`: `1` (field) + `7` = all eight columns of the
                        header. One cell, not separate empty ones — the banner
                        shows ITS OWN thing, and does not imitate the rest of the row with data that
                        a paused field has right now. */}
                    <Table.Td colSpan={7}>
                      <UnitChangeAction
                        field={field}
                        allowed={allowed}
                        onDismiss={() =>
                          setDismissedPending((prev) => new Set(prev).add(bannerKey))
                        }
                      />
                    </Table.Td>
                  </Table.Tr>
                );
              }

              return field.isActive ? (
                <Table.Tr key={field.fieldMapId}>
                  <Table.Td>{field.sourceField}</Table.Td>
                  <Table.Td>{target(field.targetRowKey, field.targetColumnCode)}</Table.Td>
                  <Table.Td>{field.aggregation ?? '—'}</Table.Td>
                  <Table.Td>
                    {field.sourceUnitCode ?? '—'} → {field.targetUnitCode ?? '—'}
                  </Table.Td>
                  <Table.Td>{field.pointCount}</Table.Td>
                  <Table.Td>{field.foldedValue ?? '—'}</Table.Td>
                  <Table.Td>
                    <Badge color={outcomeColor(field.outcome)} variant="light">
                      {outcomeLabel(field.outcome)}
                    </Badge>
                  </Table.Td>
                  <Table.Td>
                    {allowed && (
                      <Group gap="xs" wrap="nowrap" align="flex-start">
                        <PauseResumeAction field={field} />
                        <DeleteMappingAction field={field} />
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              ) : (
                /* ⛔ A paused one (`BE-27`) writes nowhere: no address, no
                   "value in the cell", no "lands in the cell" state — all of this
                   would read as an active mapping. What remain are the field, the fold,
                   units and points: they explain what has already been collected. Dimming is
                   by token only. */
                <Table.Tr
                  key={field.fieldMapId}
                  data-mapping-state="paused"
                  c={toneFills.muted.text}
                >
                  <Table.Td>{field.sourceField}</Table.Td>
                  <Table.Td>—</Table.Td>
                  <Table.Td>{field.aggregation ?? '—'}</Table.Td>
                  <Table.Td>
                    {field.sourceUnitCode ?? '—'} → {field.targetUnitCode ?? '—'}
                  </Table.Td>
                  <Table.Td>{field.pointCount}</Table.Td>
                  <Table.Td>—</Table.Td>
                  <Table.Td>
                    <PausedBadge />
                  </Table.Td>
                  <Table.Td>
                    {allowed && (
                      <Group gap="xs" wrap="nowrap" align="flex-start">
                        <PauseResumeAction field={field} />
                        <DeleteMappingAction field={field} />
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>
      </Stack>

      <Stack gap="xs">
        <Title order={2} size="h4">
          {t('mapping.rows')}
        </Title>
        <Text size="sm" c="dimmed">
          {t('mapping.rowsHint')}
        </Text>

        <Table striped highlightOnHover className="ecr-sticky-head">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t('mapping.timestamp')}</Table.Th>
              <Table.Th>{t('mapping.field')}</Table.Th>
              <Table.Th>{t('mapping.value')}</Table.Th>
              <Table.Th>{t('mapping.quality')}</Table.Th>
              <Table.Th>{t('mapping.target')}</Table.Th>
              <Table.Th>{t('mapping.outcome')}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {preview.rows.map((row, index) => (
              <Table.Tr key={`${row.sourcePath}|${row.timestamp}|${index}`}>
                {/* ⚠ `precise`: the label of the TELEMETRY POINT. It differs from its neighbour
                    precisely by the seconds, and without them two different measurements in
                    one minute look identical — i.e. the mapping preview
                    stops showing what it is opened for.
                    ⚠ The row `key` still takes the RAW `row.timestamp`: the key is for
                    React, not for the eye, and tying it to the formatted
                    text would recreate the rows on a language change. */}
                <Table.Td>
                  <Timestamp value={row.timestamp} precise />
                </Table.Td>
                <Table.Td>{row.sourcePath}</Table.Td>
                <Table.Td>{row.valueNumeric ?? row.valueString ?? '—'}</Table.Td>
                <Table.Td>{row.quality ?? '—'}</Table.Td>
                <Table.Td>{target(row.targetRowKey, row.targetColumnCode)}</Table.Td>
                <Table.Td>
                  <Badge color={outcomeColor(row.outcome)} variant="light">
                    {outcomeLabel(row.outcome)}
                  </Badge>
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
        <ListPartNote part={preview.rowsPart} />
      </Stack>
    </Stack>
  );
}
