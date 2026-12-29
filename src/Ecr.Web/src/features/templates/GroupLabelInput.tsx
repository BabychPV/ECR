import { useState, type JSX } from 'react';
import { Button, Collapse, Skeleton, Stack, Text, TextInput } from '@mantine/core';
import { language as currentLanguage, t } from '@/shared/i18n';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { keptRead } from '@/shared/ui/keptRead';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';

/**
 * The heading group name: the field of the CURRENT interface language in view, the other languages — collapsed under "Other languages".
 * The same language dictionary as in `LocalizedInput` (the `GET /api/v1/languages` registry), but without three or four
 * fields for every tree group: a dialog with six groups would otherwise take several screens.
 *
 * ⚠ An empty language does not get into the value (as in `LocalizedInput`): `{"en":"X","ru":""}` is not "in Russian
 * empty". Collapsed fields that already have text show a counter on the button.
 */
export function GroupLabelInput({
  value,
  onChange,
}: {
  readonly value: LocalizedValue;
  readonly onChange: (next: LocalizedValue) => void;
}): JSX.Element {
  const languages = useLanguages();
  const [open, setOpen] = useState(false);

  // F322: the languages as they were read do for the field; what is typed stays. No notice: there is a field like this in every form, often several.
  const { lost } = keptRead(languages);
  if (lost !== null) return lost;

  if (languages.data === undefined) return <Skeleton height={60} radius="sm" data-localized-input="pending" />;

  const list = languages.data ?? [];

  if (list.length === 0) {
    return (
      <Text size="sm" c="dimmed" data-localized-input="empty">
        {t('state.emptyTitle')}
      </Text>
    );
  }

  const current = list.find((item) => item.code === currentLanguage()) ?? list.find((item) => item.isDefault) ?? list[0];
  const others = list.filter((item) => item.code !== current?.code);
  const filled = others.filter((item) => (value[item.code] ?? '').trim().length > 0).length;

  const field = (code: string, nameNative: string, primary: boolean): JSX.Element => (
    <TextInput
      key={code}
      label={`${t('colgroups.label')} · ${nameNative}`}
      value={value[code] ?? ''}
      data-group-label={primary ? 'current' : code}
      onChange={(event) => {
        const next = { ...value };
        const text = event.currentTarget.value;

        if (text.length === 0) delete next[code];
        else next[code] = text;

        onChange(next);
      }}
    />
  );

  return (
    <Stack gap="xs">
      {current !== undefined && field(current.code, current.nameNative, true)}

      {others.length > 0 && (
        <>
          <Button
            variant="subtle"
            size="xs"
            style={{ alignSelf: 'flex-start' }}
            aria-expanded={open}
            data-testid="group-other-languages"
            onClick={() => setOpen((was) => !was)}
          >
            {t('colgroups.otherLanguages')}
            {filled > 0 ? ` (${String(filled)})` : ''}
          </Button>
          <Collapse in={open}>
            <Stack gap="xs">{others.map((item) => field(item.code, item.nameNative, false))}</Stack>
          </Collapse>
        </>
      )}
    </Stack>
  );
}
