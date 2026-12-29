import type { JSX } from 'react';
import { Anchor, Group, Stack, Text, VisuallyHidden } from '@mantine/core';
import { Link } from 'react-router-dom';
import type { SourceEntityStatus } from '@/api/types';
import { t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { InfoMark } from './AddSourceEntityModal';
import type { DataSource } from './dataSourceApi';
import { SourceEntityActiveToggle } from './SourceEntityActiveToggle';
import { sourceEntityLabel } from './sourceEntityKind';
import { writesTo } from './sourcesPage/model';
import { Tag } from './sourcesPage/parts';
import { itemHref } from './sourcesPage/place';
import { kindText } from './sourcesPage/ReadCells';
import { KeyAttributeCell, MissingPolicyCell, RegistryCell, useBindRegistry, useRegistries, useRegistryOptions } from './sourcesPage/SetupCells';

/**
 * The setup of all items of a connection at once (`FR-13.11`, `FR-8.11`; F294): key attribute, registry, "if the element disappears in PI",
 * on and off. The state of the same rows is the other set of columns (`ReadsPane`).
 */
export function SourceEntitiesTab({
  source,
  rows,
  readOnly = false,
}: {
  readonly source: DataSource;
  /** Items of this connection, filtered and in the order of the list. */
  readonly rows: readonly SourceEntityStatus[];
  /** L9-18: view only (simulation) - without the buttons, and the registry cannot be changed. */
  readonly readOnly?: boolean;
}): JSX.Element {
  const registries = useRegistries();
  const options = useRegistryOptions(registries.data);
  const bind = useBindRegistry();

  return (
    <Stack gap="xs" data-entities-tab={source.code}>
      <Text size="xs" c="dimmed" maw={760}>
        {t('sources.registryHint')}
        {rows.some((row) => row.registryDefId == null) && (
          <Text span size="xs" c="dimmed" data-entities-unbound-note="">
            {` ${t('piflow.registryNotBoundNote')}`}
          </Text>
        )}
      </Text>
      {/* ⛔ L10: a refusal to read the registries is visible, and the choice is disabled. */}
      {registries.isError && <ErrorAlert error={registries.error} onRetry={() => void registries.refetch()} />}
      {bind.error !== null && <ErrorAlert error={bind.error} />}

      <table className="ecr-src-table" data-entities="" data-setup="">
        <caption><VisuallyHidden>{t('sources.page.columnsSetup')}</VisuallyHidden></caption>
        <thead>
          <tr>
            <Head name={t('sources.page.whatIsRead')} hint={t('piflow.colWhatHint')} />
            <Head name={t('piflow.keyAttribute')} hint={t('piflow.keyAttributeHint')} />
            <Head name={t('piflow.colRegistry')} hint={`${t('piflow.colRegistryHint')} ${t('piflow.registryNotBoundNote')}`} />
            <Head name={t('piflow.colMissing')} hint={`${t('piflow.colMissingHint')} (${t('piflow.missingPolicyUnbound')})`} />
            <th scope="col">{t('sources.state')}</th>
          </tr>
        </thead>
        <tbody>
          {rows.map((entity) => {
            const label = sourceEntityLabel(entity);
            const target = writesTo(entity);

            return (
              <tr
                key={entity.id}
                data-entity-row={entity.code}
                data-entity-active={entity.isActive ? 'true' : 'false'}
                data-inactive={entity.isActive ? undefined : ''}
                aria-label={entity.isActive ? undefined : `${label} — ${t('sources.inactive')}`}
              >
                <td>
                  <Anchor
                    component={Link}
                    to={itemHref(entity.id)}
                    size="sm"
                    className="ecr-src-wrap"
                    title={entity.entityPath ?? label}
                    data-entity-open={entity.code}
                  >
                    {label}
                  </Anchor>
                  {!entity.isActive && (
                    <>
                      {' '}
                      <span data-entity-inactive={entity.code}>
                        <Tag tone="muted">{t('sources.inactive')}</Tag>
                      </span>
                    </>
                  )}
                  <span className="ecr-src-two ecr-src-wrap">
                    {kindText(entity)}
                    {label !== entity.code && ` · ${entity.code}`}
                  </span>
                </td>
                <td>
                  <KeyAttributeCell entity={entity} readOnly={readOnly} />
                </td>
                <td>
                  <RegistryCell entity={entity} options={options} disabled={readOnly || !registries.isSuccess} bind={bind} />
                </td>
                <td>
                  <MissingPolicyCell entity={entity} readOnly={readOnly} />
                </td>
                <td>
                  {readOnly ? (
                    <Tag {...(entity.isActive ? {} : { tone: 'muted' as const })}>{entity.isActive ? t('sources.active') : t('sources.inactive')}</Tag>
                  ) : (
                    <SourceEntityActiveToggle entity={entity} calcLabel={target.kind === 'Calculation' ? (target.label ?? '') : null} />
                  )}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </Stack>
  );
}

function Head({ name, hint }: { readonly name: string; readonly hint: string }): JSX.Element {
  return (
    <th scope="col">
      <Group gap="xs" wrap="nowrap">
        {name}
        <InfoMark name={name} hint={hint} />
      </Group>
    </th>
  );
}
