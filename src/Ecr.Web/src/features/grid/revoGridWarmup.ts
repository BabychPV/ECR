/**
 * ✎ debts-1216 (#2): прогрів лінивих чанків RevoGrid на відкритті сторінки документа.
 *
 * Stencil вантажить код компонентів сітки (`revo-grid`, `revogr-data` …) лише тоді, коли перший `<revo-grid>` уже
 * змонтовано, тобто ПІСЛЯ зрізу даних, — ще два послідовні запити між «дані прийшли» і першою коміркою (doc96: ~0,5 с).
 * Тут ті самі модулі імпортуються наперед, паралельно із запитами даних: Rollup ріже чанк за модулем, а не за тим, хто
 * його імпортує, тож пізніший `import()` завантажувача Stencil бере вже готовий модуль із кешу браузера.
 *
 * ⚠ Модулі компонентів лише оголошують класи (реєструє їх завантажувач Stencil), тож імпорт наперед поведінки не міняє.
 * Немає файлу (інша версія пакета) — перелік порожній, прогріву немає, сітка вантажиться як раніше.
 */
const chunks = import.meta.glob([
  '/node_modules/@revolist/revogrid/dist/esm/revo-grid.entry.js',
  '/node_modules/@revolist/revogrid/dist/esm/revogr-data_4.entry.js',
  '/node_modules/@revolist/revogrid/dist/esm/revogr-attribution_7.entry.js',
  '/node_modules/@revolist/revogrid/dist/esm/revogr-clipboard_3.entry.js',
]);

let warmed = false;

/** Кількість модулів, які прогріває `warmRevoGridChunks` (для тесту: зміна версії пакета не має мовчки його вимкнути). */
export const revoGridWarmupChunkCount = Object.keys(chunks).length;

/** Запускає завантаження чанків сітки один раз за життя сторінки; помилка мережі тут не важлива — сітка спробує сама. */
export function warmRevoGridChunks(): void {
  if (warmed) return;
  warmed = true;
  for (const load of Object.values(chunks)) {
    void load().catch(() => undefined);
  }
}
