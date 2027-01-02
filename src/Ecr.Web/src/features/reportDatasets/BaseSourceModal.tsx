import { useState, type JSX } from 'react';
import { Button, Group, Modal, Stack } from '@mantine/core';
import { t } from '@/shared/i18n';
import { StillNeeded } from '@/shared/ui/StillNeeded';
import { useRestoreFocus } from '@/shared/ui/useRestoreFocus';
import { baseMissing, BaseSourceFields } from './BaseSourceFields';
import { newBaseSource, type DatasetBase, type DatasetSourceSpec } from './draftModel';
import { baseTitle } from './sourceBase';

/** The answers of a source that is in the description already: which rows it takes. What it starts from is changed here too. */
export function BaseSourceModal({
  source,
  readOnly,
  onClose,
  onSave,
}: {
  readonly source: DatasetSourceSpec;
  readonly readOnly: boolean;
  readonly onClose: () => void;
  readonly onSave: (base: DatasetBase) => void;
}): JSX.Element {
  useRestoreFocus(true);
  const [base, setBase] = useState<DatasetBase>(source.base ?? {});
  const needed = readOnly ? [] : baseMissing(source.shape, base);
  return (
    <Modal opened onClose={onClose} returnFocus={false} title={baseTitle(source)} size="lg">
      <Stack gap="sm">
        <BaseSourceFields shape={source.shape} base={base} readOnly={readOnly} onChange={setBase} />
        <StillNeeded fields={needed} />
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {readOnly ? t('common.close') : t('common.cancel')}
          </Button>
          {!readOnly && (
            <Button
              disabled={needed.length > 0}
              onClick={() => {
                onSave(newBaseSource(source.shape, base).base ?? base);
                onClose();
              }}
            >
              {t('reportDatasets.base.apply')}
            </Button>
          )}
        </Group>
      </Stack>
    </Modal>
  );
}
