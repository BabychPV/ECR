import { describe, expect, it } from 'vitest';
import { render } from '@testing-library/react';
import { navRoutes, routes } from '@/app/routes';
import { NavIcon } from '@/shared/ui/navIcons';

/** ✎ fx-admin-polish-2 AC-4 (C-12): «Mapping preview» і «Report datasets» - різні іконки в бічному меню. */
describe('nav icons', () => {
  it('Mapping preview і Report datasets мають різні ключі й різну розмітку', () => {
    const mapping = routes.adminMapping?.handle.icon;
    const datasets = routes.adminReportDatasets.handle.icon;

    expect(datasets).toBeDefined();
    expect(datasets).not.toBe(mapping);
    const html = (name: string): string => render(<NavIcon name={name} />).container.innerHTML;
    expect(html(datasets as string)).not.toBe(html(mapping as string));
  });

  it('кожен пункт меню має іконку, що існує', () => {
    for (const route of navRoutes) {
      const icon = route.handle.icon;
      if (icon === undefined) continue;
      expect(render(<NavIcon name={icon} />).container.innerHTML, route.id).not.toBe('');
    }
  });
});
