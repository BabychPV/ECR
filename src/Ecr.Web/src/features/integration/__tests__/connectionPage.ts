import { waitFor } from '@testing-library/react';

/**
 * The connection page (ux-sources-panel, 16.12): the former `role="dialog"` drawer is now a full-width page at the same
 * `?panel=<code>`. Tests look for it by `data-connection-page`, so as not to confuse it with modal windows over it.
 */
export async function findConnectionPage(code?: string): Promise<HTMLElement> {
  return waitFor(
    () => {
      const page = document.querySelector<HTMLElement>(
        code === undefined ? '[data-connection-page]' : `[data-connection-page="${code}"]`,
      );
      if (page === null) throw new Error('connection page is not rendered');

      return page;
    },
    { timeout: 4000 },
  );
}
