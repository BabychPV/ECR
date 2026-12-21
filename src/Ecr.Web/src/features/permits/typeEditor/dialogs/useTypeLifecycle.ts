import { useMutation, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { EcrApiError } from '@/api/client';
import {
  deletePermitType,
  openPermitTypeVersion,
  publishPermitType,
} from '@/features/permits/api/typesApi';
import type { PermitType } from '@/features/permits/api/types';
import { t } from '@/shared/i18n';
import { showApiError, showDone } from '@/shared/ui/notify';
import { pickName } from './names';

/**
 * Permit type lifecycle actions: publish, new version, delete (Permits, PM-08c).
 *
 * ⚠ Mutation keys — `['permits','types',code,…]`; after success the WHOLE domain
 * `['permits','types']` is reset: the type list and the type card must not stay on the old version.
 * ⛔ Server refusals are shown by `showApiError` — the detail is taken from the catalog by `messageKey` in the
 * user's language (`ECR-PRM-0422` with a separate text for each case, `4094` "published/has permits").
 * `ECR-PRM-4093` — the token is stale (someone changed or published the type): besides the toast the host gets
 * `onConflict` to re-read the definition; rather than retry with the same token.
 */
export interface TypeLifecycleHandlers {
  readonly onPublished: (next: PermitType) => void;
  readonly onVersionOpened: (next: PermitType) => void;
  readonly onDeleted: () => void;

  /** `409 ECR-PRM-4093`: the definition was changed — re-read. */
  readonly onConflict: () => void;
}

/** Refusal code "the draft token is foreign / there is no draft / a draft already exists". */
export const PermitTypeConflictCode = 'ECR-PRM-4093';

export interface PublishVariables {
  readonly reason: string;
  readonly rowVersion: string;
}

export interface TypeLifecycle {
  readonly publish: UseMutationResult<PermitType, Error, PublishVariables>;
  readonly openVersion: UseMutationResult<PermitType, Error, void>;
  readonly remove: UseMutationResult<void, Error, void>;
}

export function useTypeLifecycle(type: PermitType, handlers: TypeLifecycleHandlers): TypeLifecycle {
  const queryClient = useQueryClient();
  const code = type.code;
  const name = pickName(type.nameL10n);

  function invalidate(): void {
    void queryClient.invalidateQueries({ queryKey: ['permits', 'types'] });
  }

  function fail(error: unknown): void {
    showApiError(error);
    if (error instanceof EcrApiError && error.problem.errorCode === PermitTypeConflictCode) {
      handlers.onConflict();
    }
  }

  const publish = useMutation<PermitType, Error, PublishVariables>({
    mutationKey: ['permits', 'types', code, 'publish'],
    mutationFn: (variables) => publishPermitType(code, variables),
    onSuccess: (next) => {
      invalidate();
      showDone(t('permits.editor.dialogs.done.published', { name, version: next.version }));
      handlers.onPublished(next);
    },
    onError: fail,
  });

  const openVersion = useMutation<PermitType, Error, void>({
    mutationKey: ['permits', 'types', code, 'new-version'],
    mutationFn: () => openPermitTypeVersion(code),
    onSuccess: (next) => {
      invalidate();
      showDone(
        t('permits.editor.dialogs.done.newVersion', { name, version: next.draftVersion ?? next.version }),
      );
      handlers.onVersionOpened(next);
    },
    onError: fail,
  });

  const remove = useMutation<void, Error, void>({
    mutationKey: ['permits', 'types', code, 'delete'],
    mutationFn: () => deletePermitType(code),
    onSuccess: () => {
      invalidate();
      showDone(t('permits.editor.dialogs.done.deleted', { name }));
      handlers.onDeleted();
    },
    onError: fail,
  });

  return { publish, openVersion, remove };
}
