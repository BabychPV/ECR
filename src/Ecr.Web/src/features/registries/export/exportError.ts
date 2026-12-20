import { EcrApiError } from '@/api/client';
import { t } from '@/shared/i18n';
import { problemText } from '@/shared/ui/problemText';

/** The export refusal in words: a name and a hint on what to do next. */
export interface RegistryExportErrorText {
  readonly title: string;
  readonly detail: string | null;
  readonly hint: string | null;
}

/** The catalog key of the refusal "entries exceed the ceiling" (`ExportRegistryHandler`). */
export const ExportTooLargeMessageKey = 'err.ECR-REQ-0422.registryExportTooLarge';

/**
 * The registry export refusal (RT-16) — as text for a person.
 *
 * ⛔ `403` — with its own sentence, not `err.http.forbidden`: the general "access denied" does not say
 * WHAT is missing. Exactly one thing is missing here — the right to read the registry (`Registry.View` or a
 * `Read` grant), and that is what must be requested.
 *
 * ⚠ The `422` ceiling (`Registries:ExportMaxRows`) — with the server text: it is already localized
 * (`messageKey`) and contains both numbers. The hint next to it — what to do about it, because the server deliberately
 * does not return a truncated file.
 */
export function registryExportErrorText(error: unknown): RegistryExportErrorText {
  const shown = problemText(error);
  const status = error instanceof EcrApiError ? error.problem.status : null;

  if (status === 403) {
    return { title: t('registries.export.failed'), detail: t('registries.export.forbidden'), hint: null };
  }

  const messageKey = error instanceof EcrApiError ? error.problem.extensions2?.['messageKey'] : undefined;
  if (status === 422 && messageKey === ExportTooLargeMessageKey) {
    return {
      title: t('registries.export.failed'),
      detail: shown.detail ?? t('registries.export.tooLarge'),
      hint: t('registries.export.tooLargeHint'),
    };
  }

  return { title: t('registries.export.failed'), detail: shown.detail ?? shown.title, hint: null };
}
