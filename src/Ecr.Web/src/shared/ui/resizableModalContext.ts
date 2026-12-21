import { createContext, useContext } from 'react';

/**
 * Whether the component sits inside a `ResizableModal` (P44).
 *
 * ⚠ A separate tiny module, not an export of the window itself: it is read by `ExpressionEditor`, and
 * importing the window would pull into the editor chunk markup that the editor does not draw.
 *
 * Inside such a window the editor grows with it (`data-rm-grow`, `FormModal.css`);
 * outside it — stays at the set height, as before.
 */
export const ResizableModalContext = createContext(false);

/** `true` — the component is in a window that can be expanded or dragged by a corner. */
export function useInResizableModal(): boolean {
  return useContext(ResizableModalContext);
}
