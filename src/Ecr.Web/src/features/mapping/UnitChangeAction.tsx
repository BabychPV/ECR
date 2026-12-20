import type { JSX } from 'react';
import { Alert, Anchor, Button, Group, Stack, Text } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { MappedFieldPreview } from '@/api/types';
import {
  acceptSourceUnitChange,
  isMappingUnitChangeNotPending,
  isPendingUnitNotInCatalog,
} from './api';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { Timestamp } from '@/shared/ui/Timestamp';
import { t } from '@/shared/i18n';

/**
 * The banner "the source changed the unit" in the mapping preview row (`ФВ-16.9`).
 *
 * ⛔ Replaces the ordinary "paused" row ENTIRELY while the `pendingSourceUnitChange` mark
 * is not null: the pause here is not a human decision (like a manual pause, `BE-27`), but
 * an automatic stop of collection awaiting a decision exactly here, not elsewhere.
 *
 * ⚠ Two actions, not the select from the mockup (`docs/design/hybrid/screens-data.js`,
 * the `unit-changed` dialog): the decision is put to the person verbatim by the text of
 * the task - two buttons, not a drop-down list. The form is a judgement, not a quote from
 * the mockup.
 *
 * ⛔ "No, this is a source error" does NOT call the API: the server knows nothing about
 * this answer and stores nothing (by the task condition). The banner hides only in
 * THIS render session - `onDismiss` controls the state in the parent
 * `MappingRows`, and reopening the row (a remount) will show the banner
 * again, if the mark on the server is still there.
 *
 * ⚠ `onDismiss` is the same mechanism for the 409 too (`mappingUnitChangeNotPending`):
 * the mark is already gone, someone else decided before this click. The difference is only in
 * WHAT caused the hiding - a person's click or a server response.
 */

/**
 * The route of the unit directory is a LITERAL, not `routes.adminUnits.path`.
 *
 * ⛔ `features` may not import `app` (`ClientLayerRulesTests`,
 * the dependency direction is only downward: `app → pages → features → shared`).
 * `RegistryUsage.tsx` (a neighbouring feature) for the same reason takes the address from
 * server DATA (`item.route`), not from the route registry; here the server does not
 * return the data, so the only way out is a string here, synchronised with
 * `app/routes.ts:adminUnits.path` manually.
 */
const AdminUnitsPath = '/admin/units';

export function UnitChangeAction({
  field,
  allowed,
  onDismiss,
}: {
  readonly field: MappedFieldPreview;

  /** The `Integration.Manage` permission - the same one that hides the Pause/Resume buttons. */
  readonly allowed: boolean;

  /** Hides the banner IN THE PARENT row: a click on "No" or a 409 response. */
  readonly onDismiss: () => void;
}): JSX.Element | null {
  const pending = field.pendingSourceUnitChange;
  const queryClient = useQueryClient();

  const accept = useMutation({
    mutationFn: () => acceptSourceUnitChange(field.fieldMapId),
    onSuccess: async () => {
      onDismiss();

      // ⚠ The same key prefix as in `PauseResumeAction`: the preview
      // page requests it as `['mapping-preview', entityId, fromUtc]`,
      // and `invalidateQueries` matches BY PREFIX.
      await queryClient.invalidateQueries({ queryKey: ['mapping-preview'] });
      showDone(t('mapping.unitChangeAccepted'));
    },
    onError: (error) => {
      // ⛔ The mark is gone (someone else decided) - the banner disappears by itself, and
      // the list is reread so that the row shows the actual state.
      if (isMappingUnitChangeNotPending(error)) {
        onDismiss();
        void queryClient.invalidateQueries({ queryKey: ['mapping-preview'] });
      }
    },
  });

  if (pending === null) return null;

  const catalogMissing = isPendingUnitNotInCatalog(accept.error);

  return (
    <Alert
      color="statusWarning"
      title={t('mapping.unitChangeTitle')}
      role="alert"
      data-mapping-state="pending-unit-change"
    >
      <Stack gap="xs">
        <Text size="sm">
          {t('mapping.unitChangeBanner', {
            actualUnitCode: pending.actualUnitCode,
            expectedUnitCode: field.targetUnitCode ?? field.sourceUnitCode ?? '—',
          })}
        </Text>

        <Text size="sm" c="dimmed">
          {t('mapping.unitChangeDetected')} <Timestamp value={pending.detectedAt} precise />
        </Text>

        {allowed && (
          <Group gap="xs">
            <Button
              size="xs"
              variant="filled"
              loading={accept.isPending}
              onClick={() => accept.mutate()}
            >
              {t('mapping.unitChangeAccept', { actualUnitCode: pending.actualUnitCode })}
            </Button>

            <Button size="xs" variant="default" onClick={onDismiss}>
              {t('mapping.unitChangeDecline')}
            </Button>
          </Group>
        )}

        {accept.error !== null && <ErrorAlert error={accept.error} />}

        {/*
          ⛔ Only for THIS refusal (422, the unit is not in the catalog): a person
          can create a unit in another tab and come back to repeat the click
          - the accept buttons stay shown above, the link only
          adds a path to the directory.
        */}
        {catalogMissing && (
          <Text size="sm">
            <Anchor component={Link} to={AdminUnitsPath}>
              {t('mapping.unitChangeGoToUnits')}
            </Anchor>
          </Text>
        )}
      </Stack>
    </Alert>
  );
}
