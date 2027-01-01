import type { JSX } from 'react';
import { List, Stack, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import { Banner } from '@/shared/ui/Banner';
import type { StoredNow } from './changedMeanwhile';

/** The most lines of the list; the rest are counted. */
const Shown = 10;

const shownValue = (value: string): string => (value === '' ? '—' : value);

function line(item: StoredNow): string {
  if (item.field === null) return t('registries.changed.gone', { entry: item.entry });
  const params = { entry: item.entry, field: item.field, now: shownValue(item.now) };
  return item.mine === undefined ? t('registries.changed.now', params) : t('registries.changed.both', { ...params, mine: shownValue(item.mine) });
}

/**
 * F445: somebody else has changed entries that are being edited here. First the way out - load what is stored now and keep the edits; then what is
 * stored now in the fields that both have changed, because the next save writes over it.
 */
export function ChangedMeanwhileNotice({
  count,
  loaded,
  onLoad,
  onDismiss,
}: {
  /** Entries refused as changed by somebody else. */
  readonly count: number;
  /** What the last loading has found; `null` - nothing was loaded. */
  readonly loaded: readonly StoredNow[] | null;
  readonly onLoad: () => void;
  readonly onDismiss: () => void;
}): JSX.Element | null {
  if (count > 0) {
    return (
      <Banner
        tone="warning"
        testId="registry-changed-meanwhile"
        text={t('registries.changed.text', { count })}
        actions={[{ label: t('registries.changed.load'), onClick: onLoad }]}
      />
    );
  }
  if (loaded === null) return null;

  return (
    <Banner
      tone={loaded.length > 0 ? 'warning' : 'info'}
      testId="registry-changed-loaded"
      dismiss={{ label: t('common.close'), onDismiss }}
      text={
        loaded.length === 0 ? (
          t('registries.changed.none')
        ) : (
          <Stack gap="xs">
            <Text size="sm">{t('registries.changed.loaded')}</Text>
            <List size="sm">
              {loaded.slice(0, Shown).map((item) => (
                <List.Item key={`${item.entry} ${item.field ?? ''}`}>{line(item)}</List.Item>
              ))}
            </List>
            {loaded.length > Shown && <Text size="sm">{t('registries.changed.more', { count: loaded.length - Shown })}</Text>}
          </Stack>
        )
      }
    />
  );
}
