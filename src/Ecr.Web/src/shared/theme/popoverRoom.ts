import type { PopoverProps } from '@mantine/core';

/** Less than this is no list any more: where the button has no place on either side, the dropdown goes over the edge as before. */
const LeastRoom = 120;
const Tall = 'data-ecr-tall';

/** Escape with the focus on the dropdown itself: Mantine closes it, and the focus goes back to where it was taken from. */
const returning = new WeakSet<HTMLElement>();

/**
 * F323: a dropdown is never taller than the free place beside its button; the rest scrolls inside it (`[data-ecr-tall]` in `controls.css`).
 *
 * ⛔ Not "the page can be scrolled to its end": with a button that stands still (the table at full screen, the header, a dialog) the dropdown
 * goes along with the page, and its last lines could not be reached at all.
 * ⚠ Only a dropdown that does not fit is limited. The others keep their natural height, so that `flip` sees it and takes the side with
 * more place when a list that is loaded late comes in.
 */
export function limitToRoom(dropdown: HTMLElement, button: unknown, available: number): void {
  const room = Math.max(Math.floor(available), LeastRoom);
  const wasTall = dropdown.hasAttribute(Tall);
  const whole = wasTall ? dropdown.scrollHeight + dropdown.offsetHeight - dropdown.clientHeight : dropdown.offsetHeight;
  const tall = whole > room;
  dropdown.style.setProperty('--ecr-room', `${String(room)}px`);
  if (tall === wasTall) return;

  dropdown.toggleAttribute(Tall, tall);
  // A menu, a list of options and a tooltip have a keyboard of their own.
  if (dropdown.getAttribute('role') !== 'dialog') return;
  // The arrows, Page Down and End scroll what has the focus, and Tab goes on from there to the links inside.
  dropdown.tabIndex = tall ? 0 : -1;
  if (!tall || !(button instanceof HTMLElement) || document.activeElement !== button) return;

  dropdown.focus({ preventScroll: true });
  if (returning.has(dropdown)) return;
  returning.add(dropdown);
  dropdown.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && dropdown.contains(document.activeElement)) button.focus({ preventScroll: true });
  });
}

/** Mantine's own defaults (`flip`, `shift`) and the limit of the height; 5 px is the distance `shift` keeps from the edge. */
export const popoverRoom: NonNullable<PopoverProps['middlewares']> = {
  flip: true,
  shift: true,
  inline: false,
  size: {
    padding: 5,
    apply: ({ availableHeight, elements }) => limitToRoom(elements.floating, elements.reference, availableHeight),
  },
};
