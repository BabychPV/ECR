import type { JSX } from 'react';
import { Badge, Button, Stack } from '@mantine/core';
import { Link } from 'react-router-dom';
import { RegistryUsagePanel } from '@/features/registries/RegistryUsage';
import { formatNumber } from '@/shared/format';
import { t } from '@/shared/i18n';
import { DetailDrawer } from '@/shared/ui/DetailDrawer';
import { Banner } from '@/shared/ui/Banner';
import { KeyValue } from '@/shared/ui/KeyValue';
import { Timestamp } from '@/shared/ui/Timestamp';
import { isSynced, registryName, sourceKindLabel, type RegistryListItem } from './registryList';

interface RegistryDetailDrawerProps {
  readonly registry: RegistryListItem;

  /** "Where used" — only with `Registry.EditDefinition` (the right of `GET …/usage`, `BE-24`). */
  readonly canSeeUsage: boolean;

  /** Return focus to the row the drawer was opened from. */
  readonly onClose: () => void;
}

/**
 * The registry drawer (`UI-35`; mockup `screens-data.js`, the `drawer` of the `/admin/registries` list).
 *
 * ⚠ A separate module deliberately: `RegistriesList` loads it as a lazy chunk, so
 * `Drawer` and "where used" do not get into the route chunk until the drawer
 * is opened.
 *
 * ⛔ The mockup rows are only those that have data: Entries, Fields, Used in (columns and
 * templates + the `GET {code}/usage` list), Definition vN, the date of entry changes,
 * flags, master (D-211). "Updated by" and "cells" are not returned by the server (`D15-06`).
 */
export function RegistryDetailDrawer({
  registry,
  canSeeUsage,
  onClose,
}: RegistryDetailDrawerProps): JSX.Element {
  const code = encodeURIComponent(registry.code);

  const traits = [
    registry.isTemporal ? t('registries.temporal') : null,
    registry.isHierarchical ? t('registries.hierarchical') : null,
  ].filter((trait): trait is string => trait !== null);

  // "N columns in M templates": columns and header fields of templates only. Zero is not "used nowhere" (F84): fields of other registries,
  // methodologies and sources are in the list below, which counts every kind. `null` — no row (no right).
  const usedIn =
    registry.usedInColumns === null || registry.usedInColumns === undefined
      ? null
      : registry.usedInColumns === 0
        ? t('registries.list.usedInNone')
        : t('registries.list.usedInValue', {
            columns: registry.usedInColumns,
            templates: registry.usedInTemplates ?? 0,
          });

  return (
    <DetailDrawer
      panelId={registry.code}
      title={registryName(registry)}
      subtitle={registry.code}
      badge={
        isSynced(registry) ? (
          <Badge variant="light" size="sm" tt="none">
            {sourceKindLabel(registry.sourceKind)}
          </Badge>
        ) : undefined
      }
      closeLabel={t('common.close')}
      onClose={onClose}
      footer={
        <>
          <Button component={Link} to={`/admin/registries/${code}/definition`} variant="default">
            {t('registries.constructor')}
          </Button>
          <Button component={Link} to={`/admin/registries?code=${code}`} variant="default">
            {t('registries.list.manage')}
          </Button>
          <Button component={Link} to={`/admin/registries/${code}/entries`}>
            {t('registries.data.open')}
          </Button>
        </>
      }
    >
      <KeyValue
        items={[
          {
            label: t('registries.list.entries'),
            // ⚠ `null`/a missing field — no row (`KeyValue` does not draw an empty value).
            value: registry.entryCount === null || registry.entryCount === undefined ? null : formatNumber(registry.entryCount),
            hint: t('registries.list.entriesHint'),
          },
          {
            label: t('registries.fields'),
            value: String(registry.fields.length),
            hint:
              registry.fields.length === 0
                ? undefined
                : registry.fields.map((field) => field.code).join(', '),
          },
          {
            label: t('registries.list.usedIn'),
            value: usedIn,
          },
          {
            label: t('registries.list.definition'),
            value:
              registry.definitionVersion === null || registry.definitionVersion === undefined
                ? null
                : registry.hasDraft === true
                  ? t('registries.list.definitionDraft', { version: registry.definitionVersion })
                  : t('registries.list.definitionValue', { version: registry.definitionVersion }),
          },
          {
            label: t('registries.list.updated'),
            value: registry.dataChangedAt === null || registry.dataChangedAt === undefined ? null : (
              <Timestamp value={registry.dataChangedAt} />
            ),
          },
          {
            label: t('registries.list.traits'),
            value: traits.length === 0 ? null : traits.join(' · '),
          },
          {
            label: t('registries.list.source'),
            value: sourceKindLabel(registry.sourceKind),
            // D-211: entries cannot be edited only in External; Hybrid is edited here too.
            hint: registry.sourceKind === 'External' ? t('registries.externalReadOnly') : undefined,
          },
        ]}
      />

      {registry.hasDraft === true && (
        <Banner
          tone="info"
          title={t('registries.list.draftTitle')}
          text={t('registries.list.draftText')}
        />
      )}

      {canSeeUsage && (
        // ⚠ Without its own heading: the "Used in" label is already in the row above in `KeyValue`.
        <Stack gap="xs" data-registry-drawer-usage="">
          <RegistryUsagePanel code={registry.code} />
        </Stack>
      )}
    </DetailDrawer>
  );
}
