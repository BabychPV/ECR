import { statusError, statusSuccess, surfaces } from './theme';

/**
 * ✎ policy-calendar (12.12): заливки чотирьох фаз смуги календаря політики («Manage policies») — not open yet → on time →
 * late edits → locked.
 *
 * ⛔ Суцільні заливки, а не 10–15 % відтінки: на знімку чернетки власника в темній темі бліді тони майже зникали на тлі.
 * Кожна заливка має ≥ 3:1 проти кожного тла, на якому лежить календар (`ground`/`surface`/`raised`, сітка `themeSurface`),
 * в обох темах; сусідні фази розведені ще й світлотою (≥ 1.5:1, крім «ще не відкрито» → «вчасно» у темній — там розрізнення
 * несе форма: «ще не відкрито» — порожній контур без заливки, і проміжок між відрізками). Колір — не єдиний носій: легенда, текстові підсумки
 * доріжок і `aria-label` кожної смуги. Гейт — `contrast.test.ts` («календар політики»).
 */
export const policyCalendarPalette = {
  light: {
    notOpen: surfaces.light.borderStrong,
    onTime: statusSuccess[6],
    late: '#c77700',
    locked: statusError[7],
  },
  dark: {
    notOpen: surfaces.dark.muted,
    onTime: '#2b8a3e',
    late: '#fab005',
    locked: '#f03e3e',
  },
} as const;

/** Фази смуги в порядку легенди. */
export type PolicyCalendarPhase = keyof (typeof policyCalendarPalette)['light'];
