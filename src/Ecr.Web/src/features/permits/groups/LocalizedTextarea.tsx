import type { JSX } from 'react';
import { Skeleton, Stack, Textarea } from '@mantine/core';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { keptRead } from '@/shared/ui/keptRead';

/**
 * Multilingual text in a `Textarea` - one field per language of the `GET /api/v1/languages` registry (group description; `LocalizedInput`
 * from `shared/ui` gives a single-line field, while the description needs several rows). An empty language does not get into the source map.
 * State order - as in `LocalizedInput`: error → waiting → empty registry → fields.
 */
export function LocalizedTextarea({
  label,
  description,
  value,
  maxLength,
  disabled = false,
  error,
  onChange,
}: {
  readonly label: string;
  readonly description?: string | undefined;
  readonly value: Readonly<Record<string, string>>;
  readonly maxLength: number;
  readonly disabled?: boolean;
  readonly error?: string | undefined;
  readonly onChange: (next: Record<string, string>) => void;
}): JSX.Element {
  const languages = useLanguages();

  // F322: the languages as they were read do for the field; what is typed stays. No notice: there is a field like this in every form, often several.
  const { lost } = keptRead(languages);
  if (lost !== null) return lost;
  if (languages.data === undefined) return <Skeleton height={60} radius="sm" data-localized-input="pending" />;

  const list = languages.data ?? [];
  if (list.length === 0) return <></>;

  return (
    <Stack gap="xs">
      {list.map((language, index) => (
        <Textarea
          key={language.code}
          label={`${label} · ${language.nameNative}`}
          description={language.isDefault ? description : undefined}
          value={value[language.code] ?? ''}
          autosize
          minRows={2}
          maxRows={6}
          maxLength={maxLength}
          disabled={disabled}
          error={index === 0 ? error : undefined}
          onChange={(event) => {
            const next = { ...value };
            const text = event.currentTarget.value;
            if (text.length === 0) delete next[language.code];
            else next[language.code] = text;
            onChange(next);
          }}
        />
      ))}
    </Stack>
  );
}
