import type { JSX } from 'react';
import { Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { PickedObject, WizardColumn } from './wizardModel';

/**
 * Пробне читання по місяцях (екран 5, AC-4): нічого не зберігає. Контракт `POST sources/{id}/dry-run` — ланка 4;
 * до нього панель лише пояснює, що побачить людина.
 */
export function TestReadPanel(_props: {
  readonly dataSourceId: number;
  readonly picked: PickedObject;
  readonly columns: readonly WizardColumn[];
}): JSX.Element {
  return (
    <Text size="sm" c="dimmed" data-wizard-test-read-pending="">
      {t('piWizard.testReadPending')}
    </Text>
  );
}
