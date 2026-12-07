import type { JSX } from 'react';
import { Button } from '@mantine/core';
import { useLocation } from 'react-router-dom';
import { helpLanguage } from '@/features/help/helpLanguage';
import { language, t } from '@/shared/i18n';

/**
 * Кнопка «Справка» у шапці — між «My tasks» і меню користувача.
 *
 * Відкриває довідку в НОВІЙ вкладці мовою інтерфейсу (`ru`/`en`/`kz`, інакше `en`)
 * на розділі поточного екрана (`helpSections.ts`). Нова вкладка, а не перехід:
 * людина читає довідку поруч із документом і не губить набране.
 *
 * ⛔ Кнопка НЕ знає мапи «маршрут → розділ»: вона дає `/help/<мова>/index?from=<шлях>`,
 * а розділ і права людини розв'язує вже лінива сторінка довідки (`HelpPage`,
 * `helpSections.ts`). Шапка входить у вхідний чанк кожного маршруту, а `DocumentPage`
 * стоїть рівно на межі `D-132` (250 КБ gzip). Сама кнопка — лінива разом із «My tasks»
 * (`HeaderLaunchers.tsx`).
 *
 * ⚠ `Button` + власна SVG, як у сусідів (`SearchLauncher`, `MyTasksLauncher`):
 * `ActionIcon` і `Tooltip` — ще по компоненту. Підказка — `title`, назва — `aria-label`.
 */
export function HelpButton(): JSX.Element {
  const { pathname } = useLocation();
  const label = t('help.title');

  return (
    <Button
      component="a"
      href={`/help/${helpLanguage(language())}/index?from=${encodeURIComponent(pathname)}`}
      target="_blank"
      rel="noopener"
      variant="default"
      aria-label={label}
      title={label}
      px="xs"
    >
      <svg
        width={16}
        height={16}
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        strokeWidth={1.75}
        strokeLinecap="round"
        strokeLinejoin="round"
        aria-hidden="true"
        focusable="false"
      >
        <circle cx="12" cy="12" r="9" />
        <path d="M9.5 9.5a2.5 2.5 0 0 1 4.9.7c0 1.7-2.4 2.2-2.4 3.8M12 17h.01" />
      </svg>
    </Button>
  );
}
