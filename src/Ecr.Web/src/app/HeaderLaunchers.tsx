import type { JSX } from 'react';
import { MyTasksLauncher } from '@/features/jobs/MyTasksLauncher';
import { HelpButton } from './HelpButton';

/**
 * «My tasks» і «Справка» в шапці — ОДИН лінивий компонент (`AppLayout.tsx`).
 *
 * ⛔ Не два окремі `lazy()`: шапка у вхідному чанку кожного маршруту, а `DocumentPage`
 * стоїть рівно на межі `D-132` (250 КБ gzip). Окремий лінивий елемент для кнопки
 * довідки виводив його на ~45 байт понад межу, статична кнопка — на 214.
 *
 * ⚠ Тому довідки, як і «My tasks», немає під примусовою зміною пароля (A2-06): там
 * лише меню профілю з виходом.
 */
export function HeaderLaunchers(): JSX.Element {
  return (
    <>
      <MyTasksLauncher />
      <HelpButton />
    </>
  );
}
