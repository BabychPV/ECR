import { existsSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { notifications } from '@mantine/notifications';

/**
 * Бюджет D-132: вхідний чанк (оболонка) — спільний для КОЖНОГО маршруту, тож те, що оболонці не потрібне для першої
 * відмальовки, туди не їде. Виміряно (main→гілка): кожен маршрут −4,4…−4,8 КБ gzip, TemplateVersionPage 250,0 → 245,2.
 *
 *  - `<Notifications />` (контейнер тостів із `react-transition-group`) — ледачим чанком через alias
 *    `@ecr/notifications-container` (`vite.config.ts`): пакет експортує лише `index`, який статично бере
 *    `notifications.show`, тож `import('@mantine/notifications')` лишив би контейнер у вхідному чанку;
 *  - F389: the menu has no number beside "Documents", so the shell does not load the summary of the list;
 *  - `app/queryClient` бере `./sliceCachePolicy`, а не весь `features/grid/sliceCache`.
 *
 * Мутаційний доказ (не в коміті): повернути статичний `import { Notifications } from '@mantine/notifications'` в
 * `App.tsx` → червоний перший тест; `npm run budget` — +3,4…3,5 КБ на кожному маршруті.
 */

const Src = path.resolve(process.cwd(), 'src');
const read = (file: string): string => readFileSync(path.join(Src, file), 'utf8');

/** What a file loads with it: its imports that are not `import()` and not types only, and theirs. */
function loadedWith(file: string): ReadonlySet<string> {
  const seen = new Set([file]);
  for (const from of seen) {
    const code = read(from).replace(/\/\*[\s\S]*?\*\//g, '');
    for (const [, what = '', target = ''] of code.matchAll(/^\s*(?:import|export)\s+(?:([^;'"]*?)\s*from\s+)?'(\.{1,2}\/[^']+|@\/[^']+)'/gm)) {
      const named = /^\{([^}]*)\}$/.exec(what)?.[1]?.split(',').map((name) => name.trim()).filter((name) => name !== '');
      if (/^type\s/.test(what) || (named !== undefined && named.every((name) => name.startsWith('type ')))) continue;
      const base = target.startsWith('@/') ? target.slice(2) : path.posix.join(path.posix.dirname(from), target);
      const found = ['.ts', '.tsx', '/index.ts', '/index.tsx'].map((end) => base + end).find((name) => existsSync(path.join(Src, name)));
      if (found !== undefined) seen.add(found);
    }
  }

  return seen;
}

const under = (files: ReadonlySet<string>, folder: string): string[] => [...files].filter((file) => file.startsWith(folder));

describe('D-132: what is loaded at opening', () => {
  it('the shell loads no unit names: they came to every page through the crumb of a permit', () => {
    const shell = loadedWith('main.tsx');
    expect(shell).toContain('app/breadcrumbResolvers.ts');
    expect(under(shell, 'features/units/')).toEqual([]);
  });

  it('the page of registry entries loads nothing of the document grid: a paste there needs only the texts of units', () => {
    const page = loadedWith('features/registries/rc812/RegistryDataPage.tsx');
    expect(page).toContain('features/units/unitTexts.ts');
    expect(under(page, 'features/grid/')).toEqual([]);
  });
});

describe('D-132: вхідний чанк не тягне того, що оболонці не треба для першої відмальовки', () => {
  it('контейнер тостів — ледачим імпортом через alias, не статичним з пакета', () => {
    const app = read('app/App.tsx');
    expect(app).not.toMatch(/import\s*\{[^}]*\bNotifications\b[^}]*\}\s*from\s*'@mantine\/notifications'/);
    expect(app).toContain("import('@ecr/notifications-container')");
  });

  it('F389: the menu asks for no summary of the list, and the cache policy of slices comes from a light module', () => {
    for (const file of ['app/NavRouteLink.tsx', 'app/AppLayout.tsx']) expect(read(file)).not.toMatch(/listSummary|CountBadge/);
    expect(read('app/queryClient.ts')).toContain("from '@/features/grid/sliceCachePolicy'");
  });

  it('тост, показаний ДО того, як ледачий контейнер змонтувався, з\'являється з ним (сховище спільне)', async () => {
    notifications.show({ id: 'before-mount', message: 'toast-before-mount' });

    const { Notifications } = await import('@ecr/notifications-container');
    render(
      <MantineProvider>
        <Notifications />
      </MantineProvider>,
    );

    expect(await screen.findByText('toast-before-mount')).toBeTruthy();
    notifications.clean();
  });
});
