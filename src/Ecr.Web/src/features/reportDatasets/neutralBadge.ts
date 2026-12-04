import { toneFills } from '@/shared/ui/StatusBadge';

/**
 * Нейтральний бейдж екранів звітних наборів.
 *
 * ⛔ Не `variant="light" color="gray"`: у світлій темі це `gray[6]` на 10 %-заливці
 * того ж кольору (≈2.9:1, провал AA) — виміряно в `StatusBadge.toneFills` і знайдено
 * наскрізним тестом `reportDatasetsLive.spec.ts`. Пара береться з тієї самої таблиці.
 */
export const neutralBadgeProps = {
  variant: 'default',
  bg: toneFills.neutral.bg,
  c: toneFills.neutral.text,
} as const;

/** Властивості бейджа стану: статусний колір — `light`, `null` — нейтральна пара. */
export function stateBadgeProps(color: string | null): typeof neutralBadgeProps | { variant: 'light'; color: string } {
  return color === null ? neutralBadgeProps : { variant: 'light', color };
}
