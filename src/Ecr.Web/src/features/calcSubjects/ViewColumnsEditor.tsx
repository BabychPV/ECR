import type { JSX } from 'react';
import { Button, Group, Stack } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { CalcSubjectStream, CalcSubjectViewColumn } from './api';
import { RuleListEditor } from './RuleListEditor';
import { DATA_TYPES, VIEW_KINDS, fillViewColumns } from './streamModel';

function kindText(kind: string): string {
  switch (kind) {
    case 'Output':
      return t('extcalc.vk.Output');
    case 'Permit':
      return t('extcalc.vk.Permit');
    case 'Service':
      return t('extcalc.vk.Service');
    default:
      return t('extcalc.vk.Input');
  }
}
function dataTypeText(type: string): string {
  switch (type) {
    case 'Number':
      return t('extcalc.dt.Number');
    case 'Date':
      return t('extcalc.dt.Date');
    default:
      return t('extcalc.dt.Text');
  }
}

interface ViewColumnsEditorProps {
  readonly stream: CalcSubjectStream;
  readonly onChange: (columns: CalcSubjectViewColumn[]) => void;
  /** Columns of the last view preview; empty — no preview has been made yet. */
  readonly previewColumns: readonly string[];
}

/** Output columns of the stream's wide view (input / output / permit / service); «Fill» takes the view columns and slots. */
export function ViewColumnsEditor({ stream, onChange, previewColumns }: ViewColumnsEditorProps): JSX.Element {
  return (
    <Stack gap="sm" data-testid="extcalc-view-columns">
      <Group>
        <Button
          size="xs"
          variant="default"
          disabled={previewColumns.length === 0 && stream.slots.length === 0}
          data-testid="extcalc-fill-columns"
          onClick={() => onChange(fillViewColumns(stream, previewColumns))}
        >
          {t('extcalc.vc.fill')}
        </Button>
      </Group>
      <RuleListEditor<CalcSubjectViewColumn>
        testId="extcalc-view-column-rows"
        rows={stream.viewColumns}
        onChange={onChange}
        columnHints={previewColumns}
        fields={[
          {
            kind: 'select',
            key: 'kind',
            label: t('extcalc.vc.kind'),
            options: VIEW_KINDS.map((k) => ({ value: k, label: kindText(k) })),
          },
          { kind: 'column', key: 'sourceName', label: t('extcalc.vc.source') },
          { kind: 'text', key: 'columnName', label: t('extcalc.vc.name') },
          {
            kind: 'select',
            key: 'dataType',
            label: t('extcalc.vc.type'),
            options: DATA_TYPES.map((d) => ({
              value: d,
              label: dataTypeText(d),
            })),
          },
          { kind: 'bool', key: 'isVisible', label: t('extcalc.vc.visible') },
        ]}
        newRow={() => ({
          columnName: '',
          dataType: 'Text',
          isVisible: true,
          kind: 'Input',
          sourceName: '',
        })}
        addLabel={t('extcalc.vc.add')}
        emptyLabel={t('extcalc.vc.empty')}
      />
    </Stack>
  );
}
