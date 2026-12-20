import type { JSX } from 'react';
import { Alert, Anchor, Badge, Button, Group, Stack, Text } from '@mantine/core';
import { useMutation } from '@tanstack/react-query';
import { t } from '@/shared/i18n';
import { can, useSession } from '@/shared/session/useSession';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { problemText } from '@/shared/ui/problemText';
import { Timestamp } from '@/shared/ui/Timestamp';
import { CatalogPermission, isSourceOutage } from './piafCatalogApi';
import {
  isProbePathNotFound,
  probeSourcePath,
  probeSuggestions,
  type SourcePathProbeResult,
} from './piafProbeApi';

/**
 * The "Check" button next to the mapping path field (`ФВ-13.17`): a trial read
 * of ONE value in the REAL source, with the same adapter that will later be used for
 * collection, and it saves nothing.
 *
 * ⛔ Before this button a typo in the mapping path was discovered only a month later: collection
 * "successfully" finished with zero points, and the mapping preview could not tell such a
 * mapping from a healthy one (`MappingGaps.brokenHint`, `NoData`). "Check"
 * goes to the source before the mapping is created at all.
 *
 * ⛔ The button is absent WITHOUT the `Integration.Manage` right — the same right the
 * server requires, and the same one that hides the catalogue button (`PiAfCatalogButton`). It does not replace
 * the server check — that remains the only decision.
 *
 * ⚠ The `CatalogPermission` right (`Integration.Manage`) is deliberately the same as for
 * the catalogue (`ФВ-13.13`): the probe and the catalogue are two actions on the same resource
 * (the connection), and different rights for them would mean that a person sees a button
 * whose click the server will refuse.
 */
export function PiAfProbeAction({
  dataSourceId,
  path,
  onPickSuggestion,
}: {
  readonly dataSourceId: number;

  /** The current (possibly not yet saved) path from the form field. */
  readonly path: string;

  /** Substitutes a hint into the mapping path field — the same field that `path` reads. */
  readonly onPickSuggestion: (value: string) => void;
}): JSX.Element | null {
  const session = useSession();

  const probe = useMutation({
    // ⚠ The failure is shown by `ErrorAlert` in the render — without `handled` the grid would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: (value: string) => probeSourcePath(dataSourceId, value),
  });

  if (!can(session.data, CatalogPermission)) return null;

  const trimmed = path.trim();
  const failure = probe.error;
  const outage = failure !== null && isSourceOutage(failure);
  const notFound = failure !== null && isProbePathNotFound(failure);
  const otherFailure = failure !== null && !outage && !notFound;

  const run = (): void => {
    if (trimmed.length === 0) return;
    probe.mutate(trimmed);
  };

  return (
    <Stack gap="xs" align="flex-start">
      <Button variant="default" disabled={trimmed.length === 0} loading={probe.isPending} onClick={run}>
        {t('mapping.probeAction')}
      </Button>

      {/*
        ⛔ The "source does not respond" state is THE SAME as in the catalogue
        (`isSourceOutage`, `503`/`502`), and is presented the same way: a separate block with
        the reason and "retry", not an error under the field. The silence of
        a foreign system cannot be fixed in the path field, and showing such a failure there would read
        as "you entered the wrong thing".
      */}
      {outage && (
        <Alert color="statusWarning" title={t('mapping.catalogUnavailable')} data-probe-state="unavailable">
          <Stack gap="xs" align="flex-start">
            <Text size="sm">{t('mapping.probeUnavailableHint')}</Text>

            {problemText(failure).detail !== null && <Text size="sm">{problemText(failure).detail}</Text>}

            <Button variant="default" onClick={run}>
              {t('common.retry')}
            </Button>
          </Stack>
        </Alert>
      )}

      {/*
        ⛔ `404` with hints is a separate state, not an ordinary `ErrorAlert`: the event
        itself ("there is no such path") is predictable, and the nearest candidates of THE SAME
        level are exactly what helps fix a typo on the spot, without
        another trip to the catalogue.
      */}
      {notFound && (
        <Alert color="statusError" title={problemText(failure).title} role="alert" data-probe-state="not-found">
          <Stack gap="xs" align="flex-start">
            {problemText(failure).detail !== null && <Text size="sm">{problemText(failure).detail}</Text>}

            {/* `L10`: an empty hint list — the block is not drawn at all. */}
            {probeSuggestions(failure).length > 0 && (
              <Stack gap="xs" align="flex-start" data-probe-suggestions>
                <Text size="xs" c="dimmed">
                  {t('mapping.probeSuggestionsHint')}
                </Text>

                <Group gap="xs">
                  {probeSuggestions(failure).map((suggestion) => (
                    <Anchor
                      key={suggestion}
                      component="button"
                      type="button"
                      size="sm"
                      onClick={() => onPickSuggestion(suggestion)}
                    >
                      {suggestion}
                    </Anchor>
                  ))}
                </Group>
              </Stack>
            )}
          </Stack>
        </Alert>
      )}

      {/* The remaining failures (403, 422, network failure) — an ordinary request failure with a code
          and correlation, shown right under the path field and the button. */}
      {otherFailure && <ErrorAlert error={failure} />}

      {probe.data !== undefined && <ProbeResult result={probe.data} />}
    </Stack>
  );
}

/**
 * The outcome of a successful probe: the value and context, or an explanation of why there is
 * no value.
 */
function ProbeResult({ result }: { readonly result: SourcePathProbeResult }): JSX.Element {
  /*
   * ⛔ `hasValue: false` is NOT an error and NOT emptiness without explanation (`L10`):
   * the path is confirmed by the catalogue, there is simply no point at all for it in the probe
   * window (30 days). Showing it as "nothing there" without this sentence would read
   * as "the path is wrong" — and it is right.
   */
  if (!result.hasValue) {
    return (
      <Text size="sm" c="dimmed" data-probe-state="no-data">
        {t('mapping.probeNoData')}
      </Text>
    );
  }

  const value = result.valueNumeric ?? result.valueString ?? '—';
  const unit = result.unitSymbol !== null && result.unitSymbol.length > 0 ? ` ${result.unitSymbol}` : '';

  return (
    <Stack gap="xs" align="flex-start" data-probe-state="value">
      <Badge variant="light" color="gray">
        {t('mapping.value')}: {value}
        {unit}
      </Badge>

      <Text size="xs" c="dimmed">
        {t('mapping.timestamp')}: <Timestamp value={result.timestamp} precise />
      </Text>

      {result.quality !== null && result.quality.length > 0 && (
        <Text size="xs" c="dimmed">
          {t('mapping.quality')}: {result.quality}
        </Text>
      )}
    </Stack>
  );
}
