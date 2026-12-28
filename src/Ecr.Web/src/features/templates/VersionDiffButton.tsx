import { Suspense, useState, type JSX } from 'react';
import { Button } from '@mantine/core';
import type { TemplateVersionPage } from '@/api/types';
import { t } from '@/shared/i18n';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';
import { claimPartFailure } from '@/shared/ui/partFailures';

type VersionSummary = TemplateVersionPage['items'][number];

const loadDialog = () => import('./VersionDiff');

const VersionDiffDialog = lazyPart(async () => ({ default: (await loadDialog()).VersionDiffDialog }), DialogNotLoaded);

/**
 * The "Compare" button of the version constructor header — the same as in `VersionDiff`, but the dialog is behind `import()`.
 *
 * ⛔ The reason is the route budget (`D-132`): the dialog pulled `Select` (Combobox, options, `CheckIcon` — ~6 KB gzip),
 * and only a few of those who open a version open it. The behaviour is the same as in `VersionDiff`:
 *
 * - the `mounted` flag is one-way — until opened, the dialog is not in the tree (a closed `Modal` draws
 *   nothing anyway); once opened — it stays, as before: the closing animation is intact, the chosen second version
 *   survives closing;
 * - `fallback={null}`: the chunk from the same origin arrives in tens of milliseconds, and a placeholder copy of
 *   the dialog would remount it in the middle of input;
 * - the chunk is loaded in advance, as soon as the cursor or focus is on the button — by the press it is already in the cache.
 */
export function VersionDiffButton({
  templateVersionId,
  versions,
}: {
  templateVersionId: number;
  versions: readonly VersionSummary[] | undefined;
}): JSX.Element {
  const [opened, setOpened] = useState(false);
  const [mounted, setMounted] = useState(false);
  // ⚠ A failed preload stays silent: `lazy` will try itself on opening and show the boundary error.
  const preload = (): void => void loadDialog().catch(claimPartFailure);

  return (
    <>
      <Button
        variant="default"
        onPointerEnter={preload}
        onFocus={preload}
        onClick={() => {
          setMounted(true);
          setOpened(true);
        }}
      >
        {t('version.diff')}
      </Button>

      {mounted && (
        <Suspense fallback={null}>
          <VersionDiffDialog
            templateVersionId={templateVersionId}
            versions={versions}
            opened={opened}
            onClose={() => setOpened(false)}
          />
        </Suspense>
      )}
    </>
  );
}
