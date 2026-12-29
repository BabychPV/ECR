import { Suspense, useState, type ComponentType, type JSX } from 'react';
import { DialogNotLoaded, lazyPart } from '@/shared/ui/lazyPart';

/**
 * Confirmation dialogs for the document screen, loaded on the FIRST
 * open rather than together with the page (budget D-132: `DocumentPage` sits
 * right at 250 KB gzip).
 *
 * ⚠ The behaviour is the same: the dialog mounts as soon as `opened` becomes `true`, and
 * stays mounted after closing, so the closing animation and the `Modal` field
 * state work as before. The difference is only on the first open: the chunk (~2 KB)
 * is loaded while the dialog is not yet drawn.
 *
 * ⛔ The wrappers are here, not in `shared/ui/**`: the dialogs themselves are there, and their static
 * import is needed by all the other pages, which pay for it in their own chunk.
 */
/** `true` from the first open and forever (until the owner unmounts). */
function useEverOpened(opened: boolean): boolean {
  const [ever, setEver] = useState(opened);
  if (opened && !ever) setEver(true);

  return ever || opened;
}

/**
 * ⛔ B145: a closed dialog does not confirm. After `opened = false` the `Modal` stays in the DOM for ~200 ms
 * (closing animation), and the confirm button still called `onConfirm`. The owner had by then already
 * finished the action and released the busy state (`useSettledAction`, `isPending`), so a click on a closing dialog
 * started the action a SECOND time: the probe gave 5 `POST …/submit` instead of one. A double click is enough for a person,
 * if it is slower than the server response.
 *
 * ⚠ Here, not in the owners: the dialog itself knows whether it is open, and the condition is the same for everyone who uses it
 * (submission, approval, return, deletion of a document/row/sheet copy).
 */
function ignore(): void {}

interface DialogProps {
  readonly opened: boolean;
  readonly onConfirm: (...args: never[]) => void;
}

/** One wrapper for every dialog here: the first open loads its chunk, a closed one does not confirm. */
function lazyDialog<P extends DialogProps>(load: () => Promise<ComponentType<P>>): (props: P) => JSX.Element | null {
  const Chunk = lazyPart(async () => ({ default: (await load()) as ComponentType<DialogProps> }), DialogNotLoaded);

  return function LazyDialog(props) {
    if (!useEverOpened(props.opened)) return null;

    return (
      <Suspense fallback={null}>
        <Chunk {...props} onConfirm={props.opened ? props.onConfirm : ignore} />
      </Suspense>
    );
  };
}

export const LazyConfirmModal = lazyDialog(async () => (await import('@/shared/ui/ConfirmModal')).ConfirmModal);

export const LazyReasonModal = lazyDialog(async () => (await import('@/shared/ui/ReasonModal')).ReasonModal);

/** The approval dialog with the list of what changed since the submission. */
export const LazyApproveModal = lazyDialog(async () => (await import('./approveModalEntry')).loadApproveModal());

/**
 * ✎ B80 N5 (D-554): the dialog for the impact of an action on a source on dependent documents — a separate chunk (budget `D-132`): needed only
 * when the server says there is an impact. A closed dialog does not confirm (B145), like the rest.
 */
export const LazySourceImpactModal = lazyDialog(async () => (await import('./SourceImpactModal')).SourceImpactModal);
