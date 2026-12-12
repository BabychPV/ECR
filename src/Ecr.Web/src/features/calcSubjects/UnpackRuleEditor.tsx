import type { JSX } from 'react';
import { Select, Stack, Switch, TextInput, Text } from '@mantine/core';
import { t } from '@/shared/i18n';
import type { CalcSubjectSlot, CalcSubjectStream } from './api';
import { RuleListEditor } from './RuleListEditor';
import { DATA_TYPES } from './streamModel';

interface UnpackRuleEditorProps {
  readonly stream: CalcSubjectStream;
  readonly onChange: (patch: Partial<CalcSubjectStream>) => void;
  /** Помилка валідації сервера біля поля (`unpackKind`, `unpackColumnPattern`, …). */
  readonly errorOf: (...fields: string[]) => string | undefined;
  readonly columnHints: readonly string[];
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

/** Розпакування: колонки з упакованими значеннями → слоти (імена й типи) за роздільником; ключові слоти. */
export function UnpackRuleEditor({ stream, onChange, errorOf, columnHints }: UnpackRuleEditorProps): JSX.Element {
  const split = stream.unpackKind === 'SplitSlots';
  return (
    <Stack gap="sm" data-testid="extcalc-unpack">
      <Select
        label={t('extcalc.unpack.kind')}
        allowDeselect={false}
        data={[
          { value: 'None', label: t('extcalc.unpack.none') },
          { value: 'SplitSlots', label: t('extcalc.unpack.split') },
        ]}
        value={stream.unpackKind}
        error={errorOf('unpackKind')}
        onChange={(v) => onChange({ unpackKind: v ?? 'None' })}
      />
      {split && (
        <>
          <TextInput
            label={t('extcalc.unpack.pattern')}
            description={t('extcalc.unpack.patternHint')}
            value={stream.unpackColumnPattern ?? ''}
            error={errorOf('unpackColumnPattern')}
            onChange={(e) => onChange({ unpackColumnPattern: e.currentTarget.value })}
          />
          <TextInput
            label={t('extcalc.unpack.separator')}
            value={stream.unpackSeparator ?? ''}
            maxLength={4}
            miw={160}
            error={errorOf('unpackSeparator')}
            onChange={(e) => onChange({ unpackSeparator: e.currentTarget.value })}
          />
          <Switch
            label={t('extcalc.unpack.dropWithout')}
            checked={stream.unpackDropWithoutSeparator}
            onChange={(e) => onChange({ unpackDropWithoutSeparator: e.currentTarget.checked })}
          />
          <TextInput
            label={t('extcalc.unpack.keySlots')}
            description={t('extcalc.unpack.keySlotsHint')}
            value={stream.unpackKeySlots ?? ''}
            error={errorOf('unpackKeySlots')}
            onChange={(e) => onChange({ unpackKeySlots: e.currentTarget.value })}
          />
          <Text size="sm" fw={600}>
            {t('extcalc.unpack.slots')}
          </Text>
          <RuleListEditor<CalcSubjectSlot>
            testId="extcalc-slots"
            rows={stream.slots}
            onChange={(slots) => onChange({ slots })}
            columnHints={columnHints}
            fields={[
              {
                kind: 'text',
                key: 'name',
                label: t('extcalc.unpack.slotName'),
              },
              {
                kind: 'select',
                key: 'dataType',
                label: t('extcalc.unpack.slotType'),
                options: DATA_TYPES.map((d) => ({
                  value: d,
                  label: dataTypeText(d),
                })),
              },
            ]}
            newRow={() => ({ name: '', dataType: 'Text' })}
            addLabel={t('extcalc.unpack.addSlot')}
            emptyLabel={t('extcalc.unpack.noSlots')}
          />
        </>
      )}
    </Stack>
  );
}
