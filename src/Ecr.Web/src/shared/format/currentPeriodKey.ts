/**
 * Поточний період як `Year*100 + Sequence` (R-A6) за UTC-календарем — початкове значення поля періоду.
 *
 * ⚠ Лише **початкове значення поля**, а не бізнес-правило: справжній поточний період задає календар проєкту, і в
 * квартальному проєкті номер місяця йому не дорівнює. Людина бачить число й може його змінити.
 *
 * ⚠ Місяць — за UTC (так було в усіх трьох копіях, які цей модуль замінив: `DocumentPage`, `CampaignOverviewPage`,
 * `MethodologiesPage`). Варіанти за ЛОКАЛЬНИМ часом (`CurrentPeriodSetting`, `calcSubjects/api.ts`) — окреме рішення
 * про пояс, сюди не зведені.
 */
export function currentPeriodKey(): number {
  const now = new Date();

  return now.getUTCFullYear() * 100 + (now.getUTCMonth() + 1);
}
