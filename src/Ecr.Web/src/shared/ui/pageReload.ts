/** The reload of the page through an object, so that a test can replace it (in jsdom `window.location.reload` cannot be replaced). */
export const pageReload = { run: (): void => window.location.reload() };
