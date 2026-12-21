import type { JSX } from 'react';
import { Alert, ColorInput, Fieldset, Group, Select, Switch, TextInput } from '@mantine/core';
import { t } from '@/shared/i18n';
import { normalizeDecimal } from '@/shared/format';
import { type BorderWeight, type StyleDraft, whyCannotSaveStyle } from './style';

/**
 * The column styling panel (directive
 * `docs/build/directive-registry-lookup-and-cell-style.md`, Part B, PR
 * B1) — Bold/Italic, font size and name, text/background colour, border thickness
 * on four sides, alignment, text wrapping, number format.
 *
 * ⚠ Showing this same style outside editing in the live grid is a separate layer
 * (`DocumentGrid.tsx`, `cellProperties`, PR B2), not this form: here is only
 * the AUTHORING of the style, template level, ONCE at structure construction
 * (`B.0` of the directive, "Human decision" — deliberately not an Excel-like arbitrary
 * formatting of an arbitrary range by the filling user).
 */

const BorderOptions: readonly { value: string; label: string }[] = [
  { value: '0', label: t('styles.borderNone') },
  { value: '1', label: t('styles.borderThin') },
  { value: '2', label: t('styles.borderMedium') },
  { value: '3', label: t('styles.borderThick') },
];

const HorizontalAlignOptions: readonly { value: string; label: string }[] = [
  { value: '0', label: t('styles.alignLeft') },
  { value: '1', label: t('styles.alignCenter') },
  { value: '2', label: t('styles.alignRight') },
  { value: '3', label: t('styles.alignJustify') },
];

const VerticalAlignOptions: readonly { value: string; label: string }[] = [
  { value: '0', label: t('styles.alignTop') },
  { value: '1', label: t('styles.alignMiddle') },
  { value: '2', label: t('styles.alignBottom') },
];

export function StyleEditor({
  draft,
  disabled,
  onChange,
}: {
  draft: StyleDraft;
  disabled: boolean;
  onChange: (next: StyleDraft) => void;
}): JSX.Element {
  const blocker = whyCannotSaveStyle(draft);

  return (
    <Fieldset legend={t('styles.legend')} disabled={disabled}>
      <TextInput
        label={t('styles.code')}
        description={t('styles.codeHint')}
        value={draft.code}
        onChange={(event) => onChange({ ...draft, code: event.currentTarget.value })}
      />

      {blocker !== null && (
        <Alert color="statusWarning" mt="xs">
          {blocker === 'CodeEmpty' ? t('styles.errCode') : t('styles.errCodeInvalid')}
        </Alert>
      )}

      <Group grow mt="sm">
        <Switch
          label={t('styles.bold')}
          checked={draft.isBold}
          onChange={(event) => onChange({ ...draft, isBold: event.currentTarget.checked })}
        />
        <Switch
          label={t('styles.italic')}
          checked={draft.isItalic}
          onChange={(event) => onChange({ ...draft, isItalic: event.currentTarget.checked })}
        />
        <Switch
          label={t('styles.wrapText')}
          checked={draft.wrapText}
          onChange={(event) => onChange({ ...draft, wrapText: event.currentTarget.checked })}
        />
      </Group>

      <Group grow mt="sm">
        <TextInput
          label={t('styles.fontName')}
          description={t('styles.fontNameHint')}
          value={draft.fontName}
          onChange={(event) => onChange({ ...draft, fontName: event.currentTarget.value })}
        />
        {/* ⛔ `TextInput`, not `NumberInput`; `String(value)` on top of
            `NumberInput` did NOT save this — it printed an already corrupted number.
            The font size is a contract `decimal`
            (`SaveStyleDefRequest.fontSize`, `Format: decimal`), and `decimal`
            goes as a string (`e470777a`), so here it is not turned into a number
            at all.

            ⚠ The mechanism is named precisely, because it is NOT what it seems (taken by a probe
            on `@mantine/core` 7.15.2, not from the documentation). There is no loss in
            `onChange` itself: `isValidNumber` returns the RAW string as soon as
            the value has ≥ 14 digits — `getDecimalPlaces` counts all digits there, not
            only the fractional ones. The FOCUS LOSS breaks it: `trimLeadingZeroesOnBlur`
            for a value with < 15 digits after the point does `parseFloat` and
            puts a NUMBER into the state (`NumberInput.mjs:324`). I.e.
            `12345678901234.567` survived typing and died on moving to the
            next field — `12345678901234.566`, silently and without any user
            action. By the same road `11.0000000000` from the server became
            `11`.

            ⚠ Empty is `null`, and it is `null` that the contract calls "the theme
            default size": here an empty field has a value of its own, unlike
            the unit multiplier, where it would be an invented zero.
            But unparsable text does NOT silently become `null` — it blocks
            saving (`whyCannotSaveColumn`, `column.ts`), because "theme font"
            instead of "you entered not a number" is the same plausible untruth,
            just with another value. */}
        <TextInput
          label={t('styles.fontSize')}
          inputMode="decimal"
          error={draft.fontSize !== null && normalizeDecimal(draft.fontSize) === null}
          value={draft.fontSize ?? ''}
          onChange={(event) => {
            // ⚠ `trim` exactly here: the request body is built by `styleBody`, and it carries
            // `fontSize` as is, so spaces at the edges would reach the server.
            const next = event.currentTarget.value.trim();

            onChange({ ...draft, fontSize: next.length === 0 ? null : next });
          }}
        />
      </Group>

      <Group grow mt="sm">
        <ColorInput
          label={t('styles.foreground')}
          value={draft.foregroundHex}
          onChange={(value) => onChange({ ...draft, foregroundHex: value })}
        />
        <ColorInput
          label={t('styles.background')}
          value={draft.backgroundHex}
          onChange={(value) => onChange({ ...draft, backgroundHex: value })}
        />
      </Group>

      <Group grow mt="sm">
        <Select
          label={t('styles.horizontalAlign')}
          data={HorizontalAlignOptions}
          value={String(draft.horizontalAlign)}
          allowDeselect={false}
          onChange={(value) => {
            if (value !== null) onChange({ ...draft, horizontalAlign: Number(value) as StyleDraft['horizontalAlign'] });
          }}
        />
        <Select
          label={t('styles.verticalAlign')}
          data={VerticalAlignOptions}
          value={String(draft.verticalAlign)}
          allowDeselect={false}
          onChange={(value) => {
            if (value !== null) onChange({ ...draft, verticalAlign: Number(value) as StyleDraft['verticalAlign'] });
          }}
        />
      </Group>

      <Fieldset legend={t('styles.borderLegend')} mt="sm">
        <Group grow>
          <BorderSelect
            label={t('styles.borderTop')}
            value={draft.borderTop}
            onChange={(weight) => onChange({ ...draft, borderTop: weight })}
          />
          <BorderSelect
            label={t('styles.borderRight')}
            value={draft.borderRight}
            onChange={(weight) => onChange({ ...draft, borderRight: weight })}
          />
        </Group>
        <Group grow mt="xs">
          <BorderSelect
            label={t('styles.borderBottom')}
            value={draft.borderBottom}
            onChange={(weight) => onChange({ ...draft, borderBottom: weight })}
          />
          <BorderSelect
            label={t('styles.borderLeft')}
            value={draft.borderLeft}
            onChange={(weight) => onChange({ ...draft, borderLeft: weight })}
          />
        </Group>
      </Fieldset>

      <TextInput
        mt="sm"
        label={t('styles.numberFormat')}
        description={t('styles.numberFormatHint')}
        value={draft.numberFormat}
        onChange={(event) => onChange({ ...draft, numberFormat: event.currentTarget.value })}
      />
    </Fieldset>
  );
}

function BorderSelect({
  label,
  value,
  onChange,
}: {
  label: string;
  value: BorderWeight;
  onChange: (weight: BorderWeight) => void;
}): JSX.Element {
  return (
    <Select
      label={label}
      data={BorderOptions}
      value={String(value)}
      allowDeselect={false}
      onChange={(next) => {
        if (next !== null) onChange(Number(next) as BorderWeight);
      }}
    />
  );
}
