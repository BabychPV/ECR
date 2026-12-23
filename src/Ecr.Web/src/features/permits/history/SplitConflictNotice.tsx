import type { JSX } from 'react';
import { Alert, Button, Group, Stack, Text } from '@mantine/core';
import { formatDecimal } from '@/shared/format/number';
import { t } from '@/shared/i18n';
import { storedParts } from './splitConflict';
import { shortDecimal, wireDecimal, type SplitCellValue } from './splitModel';

function joined(parts: readonly (string | null)[]): string {
  return parts.map((part) => (part === null ? '—' : (formatDecimal(part) ?? part))).join(' + ');
}

export interface SplitConflictNoticeProps {
  /** The cell as it is stored now. */
  readonly saved: SplitCellValue | null;
  /** The parts typed in this dialog. */
  readonly mine: readonly (string | null)[];
  readonly onTakeSaved: () => void;
  readonly onKeepMine: () => void;
}

/** Somebody saved the month while the dialog was open: what is saved, what was typed, and the choice. Nothing is saved yet. */
export function SplitConflictNotice({ saved, mine, onTakeSaved, onKeepMine }: SplitConflictNoticeProps): JSX.Element {
  const parts = storedParts(saved, mine.length);
  const single = shortDecimal(wireDecimal(saved?.total));
  // A month that is not split has one value; the parts say nothing about it.
  const stored = parts.every((part) => part === null) ? (single === null ? '—' : (formatDecimal(single) ?? single)) : joined(parts);

  return (
    <Alert color="statusWarning" variant="light" role="alert" title={t('permits.split.conflictTitle')} data-split-conflict="">
      <Stack gap="xs">
        <Text size="sm" data-split-conflict-saved="">{t('permits.split.conflictSaved', { value: stored })}</Text>
        <Text size="sm" data-split-conflict-mine="">{t('permits.split.conflictMine', { value: joined(mine) })}</Text>
        <Group gap="xs">
          <Button size="xs" variant="default" onClick={onTakeSaved}>{t('permits.split.conflictTakeSaved')}</Button>
          <Button size="xs" variant="default" onClick={onKeepMine}>{t('permits.split.conflictKeepMine')}</Button>
        </Group>
      </Stack>
    </Alert>
  );
}
