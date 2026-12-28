import type { JSX } from 'react';
import { Skeleton, Stack, Text, TextInput } from '@mantine/core';
import { useLanguages } from '@/shared/i18n/useLanguages';
import { t } from '@/shared/i18n';
import { keptRead } from './keptRead';

/** A name in the catalog languages: language code → text. */
export type LocalizedValue = Record<string, string>;

/**
 * A localized name field - one row for each registry language.
 *
 * ⛔ Languages come from `GET /api/v1/languages`, not from a constant. The
 * `…L10n` column is an object exactly because «adding a language = a registry entry, not a
 * column in twenty tables» (`FR-2.2`); a hard-coded list in the form would bring back
 * the same rigidity one step earlier.
 *
 * ⚠ Empty languages **do not go into the request**: `{"en":"Water","ru":""}` does not mean
 * «there is no Russian», but «in Russian it is called empty», and `localized()`
 * will return English for such a name only because it checks the length.
 * Not sending empty is more honest than relying on that.
 */
export function LocalizedInput({
  label,
  description,
  value,
  onChange,
  required = false,
}: {
  label: string;
  description?: string | undefined;
  value: LocalizedValue;
  onChange: (next: LocalizedValue) => void;
  /**
   * Mark the name as required (`U-13`).
   *
   * ⚠ Only the default language field gets the asterisk, not every one: the form
   * requires a name in AT LEAST ONE language (`hasAnyText`), and three asterisks in a row
   * would read as «fill in all three». The default language field is the same
   * one that already carries `description`, i.e. the main field of the group.
   */
  required?: boolean;
}): JSX.Element {
  const languages = useLanguages();

  /*
   * ⛔ There used to be `(languages.data ?? []).map(…)` here - and this is exactly the pattern
   * `AsyncBoundary` exists against: «a failed request turns into
   * „no data“». The consequence here is worse than an empty list. When
   * `GET /api/v1/languages` failed, the component drew ZERO fields - while the form next to it
   * stayed with a blocked button and the hint «still needed: Name»
   * (`CreateProjectModal.tsx`). So the app required filling in a field
   * that does not exist on screen, and the person concluded «the form is broken», not
   * «the server did not respond».
   *
   * ⚠ The error is shown by `ErrorAlert`, not `AsyncBoundary`. The difference is not
   * stylistic: `AsyncBoundary` draws the empty and error state through
   * `<Title order={4}>`, while this component lives INSIDE a dialog that already
   * has its own heading - and a nested `h4` after it would give `heading-order`
   * in `axe`. The neighbouring `CreateDocumentModal` shows the structure
   * refusal through `ErrorAlert` too, for the same reason.
   */
  // F322: the languages as they were read do for the field; what is typed stays. No notice: there is a field like this in every form, often several.
  const { lost } = keptRead(languages);
  if (lost !== null) return lost;

  /*
   * ⚠ A skeleton, not emptiness: while the language registry is loading, the form must show what
   * will appear here. One row - because there are usually three languages, and a strip for three
   * fields would lie about the height just as zero fields do.
   */
  if (languages.data === undefined) {
    return <Skeleton height={60} radius="sm" data-localized-input="pending" />;
  }

  /*
   * ⛔ An EMPTY language registry is not the same as a refusal, and staying silent about it
   * is not allowed either: a form without a single name field cannot be filled in, and the cause
   * (an empty registry `FR-2.2`) lies in administration, not in this form.
   *
   * ⚠ `?? []` STAYED here - and this is not an oversight. The defect was not in the fallback but in the
   * ORDER: while it stood first, it swallowed both the refusal and the waiting. After
   * the two checks above, emptiness means exactly emptiness - the same order
   * as in `AsyncBoundary` («the error comes FIRST: a failed request also leaves
   * `data` empty»).
   *
   * ⛔ The first edition of this change read `languages.data.length` directly - and
   * failed on two neighbouring suites: their stubs return `null` for an
   * unknown address, i.e. `data` is not `undefined` but `null`, and `.length` threw
   * `TypeError`, taking down the whole dialog. Exactly what the change was meant to guard against,
   * it did itself - only louder.
   */
  const list = languages.data ?? [];

  if (list.length === 0) {
    return (
      <Text size="sm" c="dimmed" data-localized-input="empty">
        {t('state.emptyTitle')}
      </Text>
    );
  }

  return (
    <Stack gap="xs">
      {list.map((language) => (
        <TextInput
          key={language.code}
          label={`${label} · ${language.nameNative}`}
          description={language.isDefault ? description : undefined}
          required={required && language.isDefault}
          value={value[language.code] ?? ''}
          onChange={(event) => {
            const next = { ...value };
            const text = event.currentTarget.value;

            if (text.length === 0) {
              delete next[language.code];
            } else {
              next[language.code] = text;
            }

            onChange(next);
          }}
        />
      ))}
    </Stack>
  );
}

/** Whether the name is filled in in at least one language. */
export function hasAnyText(value: LocalizedValue): boolean {
  return Object.values(value).some((text) => text.trim().length > 0);
}
