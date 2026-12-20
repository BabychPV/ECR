import { RouteHeadingClass } from '@/shared/theme/routeHeading';

export interface HeadingFocusOptions {
  /** The page heading BEFORE the navigation: the new `h1` must be a different element (another page) or contain `expectText`. */
  readonly previous: Element | null;
  /** Text that appears in the heading only on the destination page (the number of the new draft); the same screen is remounted without a new `h1`. */
  readonly expectText?: string;
}

/** How many frames to wait for the destination page (~2 s) before putting focus on what is there. */
const MaxFrames = 120;

export function pageHeading(): HTMLElement | null {
  return document.querySelector<HTMLElement>(`.${RouteHeadingClass}`);
}

function isSettled(heading: HTMLElement, options: HeadingFocusOptions): boolean {
  if (heading !== options.previous) return true;

  return options.expectText !== undefined && (heading.textContent ?? '').includes(options.expectText);
}

/**
 * Focus after a dialog that closes TOGETHER with navigation to another page (Renew -> new draft, Delete draft ->
 * list). The `useRestoreFocus` hook manages to return focus to the "More" button, but the page changes a moment later - and focus
 * fell on `BODY`. Here focus moves to `h1.ecr-route-heading` (`tabIndex=-1`) of the DESTINATION: we wait
 * (rAF) until the heading is the new one, not the one from before the navigation. If the user moved focus elsewhere themselves - we do not touch it.
 */
export function focusHeadingAfterNavigation(options: HeadingFocusOptions): void {
  let frames = 0;

  const step = (): void => {
    frames += 1;
    const active = document.activeElement;
    const userMoved =
      active instanceof HTMLElement &&
      active !== document.body &&
      !active.hasAttribute('data-permit-more') &&
      active !== options.previous;
    if (userMoved) return;

    const heading = pageHeading();
    if (heading !== null && (isSettled(heading, options) || frames >= MaxFrames)) {
      heading.focus({ preventScroll: true });
      return;
    }
    if (frames < MaxFrames) requestAnimationFrame(step);
  };

  requestAnimationFrame(step);
}
