import { useState, type JSX } from 'react';
import { Button, Group, Loader, Modal, Stack, Text, TextInput } from '@mantine/core';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { normalizeDecimal } from '@/shared/format';
import { language, t } from '@/shared/i18n';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { keptRead } from '@/shared/ui/keptRead';
import { showDone } from '@/shared/ui/notify';
import { problemText } from '@/shared/ui/problemText';
import { getUnit, unitUsage, updateUnit, type UnitDetail, type UsageResponse } from './api';

const UnitChanged = 'err.ECR-UOM-0409.unitChanged';
const FactorInUse = 'err.ECR-UOM-0409.unitFactorInUse';

function messageKeyOf(error: unknown, status: number): string | null {
  if (!(error instanceof EcrApiError) || error.problem.status !== status) return null;
  const key = error.problem.extensions2?.['messageKey'];
  return typeof key === 'string' ? key : null;
}

/** `409 unitChanged` → the current version from the refusal body; `null` — a different refusal. */
function freshUnitVersionOf(error: unknown): string | null {
  if (messageKeyOf(error, 409) !== UnitChanged || !(error instanceof EcrApiError)) return null;
  const rowVersion = error.problem.extensions2?.['rowVersion'];
  return typeof rowVersion === 'string' && rowVersion.length > 0 ? rowVersion : null;
}

/**
 * `409 unitFactorInUse` → the number of references; `null` — a different refusal.
 *
 * ⚠ `total` comes as a string (a message catalog parameter).
 */
function factorInUseOf(error: unknown): number | null {
  if (messageKeyOf(error, 409) !== FactorInUse || !(error instanceof EcrApiError)) return null;
  const total = Number(error.problem.extensions2?.['total']);
  return Number.isFinite(total) ? total : 0;
}

/**
 * The refusal text that belongs to the multiplier field; `null` — the refusal is not about it.
 *
 * ⛔ The distinction is by `messageKey`, not by `errorCode`: under `ECR-UOM-0422`
 * also live reasons unrelated to the field (`incompatibleDimensions`,
 * `explicitConversionMismatch`), and they belong in `ErrorAlert`. `zeroFactor`
 * is thrown only by conversion, not by `PUT`, so it is not here.
 *
 * ⚠ The text is the server's (`detail`, assembled from the catalog in the user's language), not
 * an own key: it already contains both the unit code and the rejected value.
 */
function factorFailureOf(error: unknown): string | null {
  if (messageKeyOf(error, 422) !== 'err.ECR-UOM-0422.factorMustBePositive') return null;
  const shown = problemText(error);
  return shown.detail ?? shown.title;
}

/** The refusal text of the limits, shown at their fields; `null` - the refusal is about something else. */
function limitsFailureOf(error: unknown): string | null {
  if (messageKeyOf(error, 422) !== 'err.ECR-UOM-0422.limits') return null;
  const shown = problemText(error);
  return shown.detail ?? shown.title;
}

/** A limit as it goes to the server; `null` - none, `undefined` - not a number. */
function limitOf(text: string): string | null | undefined {
  return text.trim().length === 0 ? null : (normalizeDecimal(text) ?? undefined);
}

/**
 * The reason why the multiplier and offset are not editable; `null` — editable.
 *
 * ⛔ Degradation is toward PROHIBITION: while the reference list is loading or if
 * it failed, the fields are disabled. Allowing a "blind" edit would lead
 * a person into a known server refusal, and for a server with a defect — into silently
 * recalculated stored values.
 */
function factorLockReason(
  unit: UnitDetail,
  usage: { readonly isPending: boolean; readonly isError: boolean; readonly data: UsageResponse | undefined },
  serverInUse: number | null,
): string | null {
  if (unit.isBase) return t('units.factorLockedBase');
  if (serverInUse !== null) return t('units.factorLockedUsed', { total: serverInUse });
  if (usage.isError) return t('units.factorLockedUnknown');
  if (usage.isPending || usage.data === undefined) return t('units.factorLockedChecking');
  if (usage.data.total > 0) return t('units.factorLockedUsed', { total: usage.data.total });
  return null;
}

/**
 * Editing a unit of measure (BE-15 part 2).
 *
 * ⛔ Code, dimension and the base flag are not editable — they are not in the form as
 * fields. Symbol and name — always; multiplier and offset — only for a non-base
 * unit that nothing references.
 */
export function UnitEditModal({
  unitId,
  code,
  onClose,
}: {
  readonly unitId: number | null;
  readonly code: string;
  readonly onClose: () => void;
}): JSX.Element {
  return (
    <Modal opened={unitId !== null} onClose={onClose} title={t('units.editTitle', { code })}>
      {/* The form is mounted with each opening: the draft of the previous attempt
                    does not carry over into the next one. */}
      {unitId !== null && <UnitEditLoader unitId={unitId} onDone={onClose} />}
    </Modal>
  );
}

function UnitEditLoader({ unitId, onDone }: { readonly unitId: number; readonly onDone: () => void }): JSX.Element {
  const detail = useQuery({
    queryKey: queryKeys.units.detail(unitId),
    queryFn: () => getUnit(unitId),
    staleTime: 0,
  });

  const { lost, notice } = keptRead(detail);
  if (lost !== null) return lost;
  if (detail.data === undefined) return <Loader size="sm" />;

  return (
    <>
      {notice}
      <UnitEditForm unit={detail.data} onDone={onDone} />
    </>
  );
}

interface Draft {
  symbol: string;
  name: string;
  factor: string;
  offset: string;
  min: string;
  max: string;
}

function textIn(values: Record<string, string>): string {
  return values[language()] ?? Object.values(values).find((value) => value.length > 0) ?? '';
}

function UnitEditForm({ unit, onDone }: { readonly unit: UnitDetail; readonly onDone: () => void }): JSX.Element {
  const queryClient = useQueryClient();

  // ⚠ `unit` only STARTS the draft: a unit re-read during editing
  // does not overwrite what was typed.
  const [draft, setDraft] = useState<Draft>(() => ({
    symbol: textIn(unit.symbolL10n),
    name: textIn(unit.nameL10n),
    factor: unit.factorToBase,
    offset: unit.offsetToBase,
    min: unit.limits.min ?? '',
    max: unit.limits.max ?? '',
  }));

  // ⚠ Version for `If-Match`: first — of the displayed unit; after `409` — the one the
  // server named current, and only when the person took it themselves.
  const [rowVersion, setRowVersion] = useState(unit.rowVersion);

  // ⛔ The server refusal `unitFactorInUse` is final: after it nothing in this form
  // unlocks the fields any more.
  const [serverInUse, setServerInUse] = useState<number | null>(null);

  const usage = useQuery({
    queryKey: queryKeys.units.usage(unit.id),
    queryFn: () => unitUsage(unit.id),
    enabled: !unit.isBase,
    staleTime: 0,
  });

  const lock = factorLockReason(unit, usage, serverInUse);

  // ⚠ Locked fields show and send the CURRENT values, not the draft: otherwise
  // editing the symbol would fail on a multiplier that the person cannot change.
  const factor = lock === null ? draft.factor : unit.factorToBase;
  const offset = lock === null ? draft.offset : unit.offsetToBase;

  const min = limitOf(draft.min);
  const max = limitOf(draft.max);

  const save = useMutation({
    meta: { handled: true },
    mutationFn: () =>
      updateUnit(
        unit.id,
        {
          // ⚠ The current language ON TOP of the existing ones, not instead of them.
          symbolL10n: { ...unit.symbolL10n, [language()]: draft.symbol.trim() },
          nameL10n: { ...unit.nameL10n, [language()]: draft.name.trim() },
          // ⛔ As a string: no `Number` — the 20th significant digit of the multiplier gets through.
          factorToBase: normalizeDecimal(factor) ?? factor,
          offsetToBase: normalizeDecimal(offset) ?? offset,
          limits: { min: min ?? null, max: max ?? null },
        },
        rowVersion,
      ),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.units.all() });
      showDone(t('units.saved'));
      onDone();
    },
    onError: (error) => {
      const total = factorInUseOf(error);
      if (total !== null) setServerInUse(total);
    },
  });

  const fresh = freshUnitVersionOf(save.error);
  const inUse = factorInUseOf(save.error);
  const factorFailure = factorFailureOf(save.error);
  const limitsFailure = limitsFailureOf(save.error);
  const general =
    save.error !== null && fresh === null && inUse === null && factorFailure === null && limitsFailure === null ? save.error : null;

  const takeFresh = (version: string): void => {
    setRowVersion(version);
    save.reset();
    void queryClient.invalidateQueries({ queryKey: queryKeys.units.all() });
  };

  const set = <K extends keyof Draft>(key: K, value: Draft[K]): void => {
    setDraft((current) => ({ ...current, [key]: value }));
  };

  const incomplete =
    draft.symbol.trim().length === 0 ||
    draft.name.trim().length === 0 ||
    normalizeDecimal(factor) === null ||
    normalizeDecimal(offset) === null ||
    min === undefined ||
    max === undefined;

  return (
    <Stack gap="sm" data-unit-edit-form="">
      <Text size="sm" c="dimmed">
        {unit.code} · {t('units.codeFixed')}
      </Text>

      <TextInput
        label={t('units.symbol')}
        value={draft.symbol}
        onChange={(event) => set('symbol', event.currentTarget.value)}
        required
        data-autofocus
      />

      <TextInput
        label={t('units.name')}
        value={draft.name}
        onChange={(event) => set('name', event.currentTarget.value)}
        required
      />

      {/* ⛔ `TextInput`, not `NumberInput`: that one runs the input through
                    IEEE-754 and loses the tail of the multiplier. The blocking reason is `description`,
                    i.e. visible and bound to the field via `aria-describedby`. */}
      <TextInput
        label={t('units.factor')}
        inputMode="decimal"
        value={factor}
        onChange={(event) => set('factor', event.currentTarget.value)}
        disabled={lock !== null}
        description={lock ?? t('units.factorHint')}
        error={factorFailure ?? undefined}
        data-field="factor"
      />

      <TextInput
        label={t('units.offset')}
        inputMode="decimal"
        value={offset}
        onChange={(event) => set('offset', event.currentTarget.value)}
        disabled={lock !== null}
        description={lock ?? t('units.offsetHint')}
        data-field="offset"
      />

      {/* Also for a used unit: the limits change no number, only what the check finds. */}
      <Group grow align="flex-start" gap="sm">
        <TextInput
          label={t('units.limitMin')}
          description={t('units.limitHint')}
          inputMode="decimal"
          value={draft.min}
          onChange={(event) => set('min', event.currentTarget.value)}
          error={min === undefined ? t('units.limitNotNumber') : (limitsFailure ?? undefined)}
          data-field="limit-min"
        />
        <TextInput
          label={t('units.limitMax')}
          description={t('units.limitHint')}
          inputMode="decimal"
          value={draft.max}
          onChange={(event) => set('max', event.currentTarget.value)}
          error={max === undefined ? t('units.limitNotNumber') : undefined}
          data-field="limit-max"
        />
      </Group>

      {inUse !== null && (
        <Text size="sm" c="statusError" data-unit-factor-in-use="">
          {t('err.ECR-UOM-0409.unitFactorInUse', { code: unit.code, total: inUse })}
        </Text>
      )}

      {fresh !== null && (
        <Stack gap="xs" data-unit-changed="">
          <Text size="sm" c="statusError">
            {t('err.ECR-UOM-0409.unitChanged', { code: unit.code })}
          </Text>
          <Group gap="xs">
            <Button variant="default" onClick={() => takeFresh(fresh)} data-take-fresh="">
              {t('units.reloadCurrent')}
            </Button>
          </Group>
        </Stack>
      )}

      {general !== null && <ErrorAlert error={general} />}

      <Group justify="flex-end" gap="xs">
        <Button variant="default" onClick={onDone}>
          {t('common.cancel')}
        </Button>
        <Button
          loading={save.isPending}
          // ⛔ We do not save on top of an unresolved conflict: the same version
          // would give the same `409`.
          disabled={incomplete || fresh !== null}
          onClick={() => save.mutate()}
        >
          {t('common.save')}
        </Button>
      </Group>
    </Stack>
  );
}
