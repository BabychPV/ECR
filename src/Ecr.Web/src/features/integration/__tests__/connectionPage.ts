import { waitFor } from '@testing-library/react';

/**
 * Сторінка з'єднання (ux-sources-panel, 16.12): колишня шухляда `role="dialog"` тепер — повноширинна сторінка за тим
 * самим `?panel=<code>`. Тести шукають її за `data-connection-page`, щоб не сплутати з модальними вікнами поверх неї.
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
