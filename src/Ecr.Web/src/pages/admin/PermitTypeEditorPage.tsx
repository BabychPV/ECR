import { Suspense, type JSX } from 'react';
import { Skeleton } from '@mantine/core';
import { useParams, useSearchParams } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';
import { PermitEditorHead } from '@/features/permits/shell/PermitEditorHead';
import { PermitsPaths } from '@/features/permits/shell/permitPaths';
import { readDialog } from '@/features/permits/typeEditor/editorActions';
import { TypeEditorContext, type TypeEditorApi } from '@/features/permits/typeEditor/editorContext';
import { TypeEditorHeader } from '@/features/permits/typeEditor/TypeEditorHeader';
import { TypeEditorTabs } from '@/features/permits/typeEditor/TypeEditorTabs';
import { useTypeEditor } from '@/features/permits/typeEditor/useTypeEditor';
import { lazyPart } from '@/shared/ui/lazyPart';

// Dialogs and wizards are the heavy part of the route, and they are absent on first display (`?dialog=` is empty):
// the chunk loads only when the URL asks for a dialog (route budget, D-132).
const DialogsHost = lazyPart(() =>
  import('@/features/permits/typeEditor/dialogs/DialogsHost').then((module) => ({ default: module.DialogsHost })),
);

/**
 * Permit type builder (`/admin/permits/types/:code`): header, tabs Structure | Checks |
 * Versions. The type is read and saved by `useTypeEditor`; dialogs - `DialogsHost` (PM-08c).
 */
export function PermitTypeEditorPage(): JSX.Element {
  const { code = '' } = useParams();
  const editor = useTypeEditor(code);
  const [params] = useSearchParams();
  const dialogRequested = readDialog(params) !== null;

  return (
    <>
      {/* Until the type exists (loading, 404, 403), this header provides the title and "back"; after that - the type header. */}
      {editor.api === null && (
        <PermitEditorHead
          back={{ label: t('permits.back.types'), href: PermitsPaths.types }}
          title={code}
          mono
        />
      )}
      <AsyncBoundary<TypeEditorApi>
        isPending={editor.query.isPending || (editor.query.isSuccess && editor.api === null)}
        error={editor.query.error}
        data={editor.api ?? undefined}
        skeleton="form"
        onRetry={() => void editor.query.refetch()}
      >
        {(api) => (
          <TypeEditorContext.Provider value={api}>
            <TypeEditorHeader />
            <TypeEditorTabs />
            {dialogRequested && (
              <Suspense fallback={<Skeleton height={160} role="status" aria-label={t('common.loading')} />}>
                <DialogsHost />
              </Suspense>
            )}
          </TypeEditorContext.Provider>
        )}
      </AsyncBoundary>
    </>
  );
}
