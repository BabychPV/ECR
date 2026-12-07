import type { JSX } from 'react';
import { Alert, Badge, Button, Card, Group, List, Stack, Text, Title } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { DatasetDiagnostic } from './api';
import { diagnosticPlace, diagnosticText } from './diagnosticText';
import type { CellRef } from './draftModel';
import type { DatasetCheckState } from './useDatasetEditor';

function levelColor(level: DatasetDiagnostic['level']): string {
  return level === 'Error' ? 'statusError' : level === 'Warning' ? 'statusWarning' : 'statusInfo';
}

function levelLabel(level: DatasetDiagnostic['level']): string {
  switch (level) {
    case 'Error':
      return t('reportDatasets.check.level.error');
    case 'Warning':
      return t('reportDatasets.check.level.warning');
    case 'Info':
      return t('reportDatasets.check.level.info');
  }
}

/** Результат перевірки: зауваження з місцем; клік по зауваженню з джерелом і колонкою виділяє клітинку матриці. */
export function CheckResult({ checked, onGoTo }: { readonly checked: DatasetCheckState; readonly onGoTo: (cell: CellRef) => void }): JSX.Element {
  const errors = checked.diagnostics.filter((diagnostic) => diagnostic.level === 'Error').length;
  const firstCell =
    checked.stale || errors === 0
      ? null
      : (checked.diagnostics
          .filter((diagnostic) => diagnostic.level === 'Error' && typeof diagnostic.sourceOrdinal === 'number' && typeof diagnostic.columnCode === 'string' && diagnostic.columnCode.length > 0)
          .map((diagnostic) => ({ column: diagnostic.columnCode as string, source: diagnostic.sourceOrdinal as number }))[0] ?? null);
  return (
    <Card withBorder data-dataset-check="" role="status">
      <Stack gap="xs">
        <Group gap="xs">
          <Title order={2} size="h4">
            {t('reportDatasets.check.title')}
          </Title>
          {checked.stale ? (
            <Badge variant="light" color="statusWarning" data-check-stale="">
              {t('reportDatasets.check.staleBadge')}
            </Badge>
          ) : (
            <Badge variant="light" color={checked.canPublish ? 'statusSuccess' : 'statusError'}>
              {checked.canPublish ? t('reportDatasets.check.canPublish') : t('reportDatasets.check.cannotPublish')}
            </Badge>
          )}
          {!checked.stale && checked.diagnostics.length > 0 && (
            <Text size="sm" data-check-summary="">
              {t('reportDatasets.check.summary', { errors: errors, warnings: checked.diagnostics.length - errors })}
            </Text>
          )}
          {firstCell !== null && (
            <Button size="xs" variant="default" onClick={() => onGoTo(firstCell)}>
              {t('reportDatasets.check.goFirst')}
            </Button>
          )}
        </Group>
        {checked.stale && <Alert color="statusWarning">{t('reportDatasets.check.stale')}</Alert>}
        {checked.diagnostics.length === 0 ? (
          <Text size="sm">{t('reportDatasets.check.clean')}</Text>
        ) : (
          <List spacing={4} size="sm" listStyleType="none">
            {checked.diagnostics.map((diagnostic, index) => {
              const place = diagnosticPlace(diagnostic);
              const cell =
                typeof diagnostic.sourceOrdinal === 'number' && typeof diagnostic.columnCode === 'string' && diagnostic.columnCode.length > 0
                  ? { column: diagnostic.columnCode, source: diagnostic.sourceOrdinal }
                  : null;
              return (
                <List.Item key={index}>
                  <Group gap="xs" wrap="nowrap" align="flex-start">
                    <Badge variant="light" size="sm" color={levelColor(diagnostic.level)} style={{ flexShrink: 0 }}>
                      {levelLabel(diagnostic.level)}
                    </Badge>
                    <Text size="sm">
                      {place.length > 0 && <strong>{`${place}: `}</strong>}
                      {diagnosticText(diagnostic)}
                    </Text>
                    {cell !== null && (
                      <Button size="xs" variant="subtle" style={{ flexShrink: 0 }} onClick={() => onGoTo(cell)}>
                        {t('reportDatasets.check.goTo')}
                      </Button>
                    )}
                  </Group>
                </List.Item>
              );
            })}
          </List>
        )}
      </Stack>
    </Card>
  );
}
