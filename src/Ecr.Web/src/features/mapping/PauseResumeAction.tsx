import type { JSX } from 'react';
import { Button, Stack } from '@mantine/core';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import type { MappedFieldPreview } from '@/api/types';
import { pauseEntityFieldMap, resumeEntityFieldMap } from './api';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';
import { showDone } from '@/shared/ui/notify';
import { t } from '@/shared/i18n';

/**
 * Pause/resume of a mapping from the preview row (`BE-27`).
 *
 * ⚠ The mutation is OWN for each row — a component called as `<PauseResumeAction
 * field={field} />`, not an inline function in `.map`, i.e. React keeps a separate
 * hook state for it. Otherwise the "loading" and failure of one row
 * would read for the whole list at once — the same defect class that the audit
 * 2026-09-16 §10.8 found in `SourcesPage.tsx` (there ONE mutation per
 * page was kept and rows are distinguished via `variables`; here there are few rows, and an own
 * mutation for each is simpler and does not need that roundabout comparison).
 *
 * ⛔ The button is ONE: which one it is — `field.isActive` decides, not a separate
 * local flag. A mapping cannot be both "enable" and
 * "disable" for the same row at once.
 *
 * ⚠ No confirmation. In the mockup (`docs/design/hybrid/screens-data.js`) a pause
 * occurs only AUTOMATICALLY due to a source unit mismatch, and resume
 * goes through a separate `unit-changed` dialog with the decision "accept the new unit
 * or keep the pause" — this is a different, more complex scenario under `acceptSourceUnitChange`.
 * There is no manual "Pause"/"Resume" in the mockup at all, so there is nowhere to take a
 * confirmation requirement from. Decision (the human was not asked, because this is not a
 * fact about the customer's world but a judgement about form): both actions are a reversible
 * toggle of the state of the same mapping, of the same class as the "Collect" button
 * in `SourcesPage.tsx`, and neither of them shows a confirmation there.
 */
export function PauseResumeAction({
  field,
}: {
  readonly field: MappedFieldPreview;
}): JSX.Element {
  const queryClient = useQueryClient();

  const toggle = useMutation({
    // ⚠ The failure is shown by `ErrorAlert` in the render — without `handled` the grid would add a toast (L9-01).
    meta: { handled: true },
    mutationFn: () =>
      field.isActive
        ? pauseEntityFieldMap(field.fieldMapId)
        : resumeEntityFieldMap(field.fieldMapId),
    onSuccess: async () => {
      // ⚠ A key prefix, not the full one: the preview page requests it as
      // `['mapping-preview', entityId, window.fromUtc]`
      // (`pages/admin/MappingPreviewPage.tsx`), and `invalidateQueries` by
      // default matches queries BY PREFIX, so exactly this array
      // stales the queries of any entity and window.
      await queryClient.invalidateQueries({ queryKey: ['mapping-preview'] });
      showDone(field.isActive ? t('mapping.pauseDone') : t('mapping.resumeDone'));
    },
  });

  return (
    <Stack gap="xs" miw="fit-content">
      <Button
        size="xs"
        variant="default"
        loading={toggle.isPending}
        onClick={() => toggle.mutate()}
      >
        {field.isActive ? t('mapping.pause') : t('mapping.resume')}
      </Button>

      {/* ⛔ A server failure does NOT block the preview (`ФВ-14.24`): the banner stays
          within the row, the rest of the table — and the rest of the page — stay
          available. `onRetry` is deliberately not passed: "retry" here is
          the same button above, a repeated click. */}
      {toggle.error !== null && <ErrorAlert error={toggle.error} />}
    </Stack>
  );
}
