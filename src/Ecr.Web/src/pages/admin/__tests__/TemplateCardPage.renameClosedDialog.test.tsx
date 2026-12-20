import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { Route, Routes } from 'react-router-dom';
import { TemplateCardPage } from '@/pages/admin/TemplateCardPage';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';

/**
 * B145b: the rename dialog of a template that has already closed does not rename a second time.
 *
 * ⛔ Hole (probe on base 812a049c9, the real page): after the server response the page resets the draft and closes
 * the dialog (`?dialog=` removed), its own `Modal` stays in the DOM for ~200 ms. The form value falls back to the card name, so «Save»
 * is active — a second click sent a second `PUT /api/v1/templates/7` with the current name.
 *
 * Protection — in the button handler: it acts only while the dialog is open (`dialog === 'rename'`) and not during a request.
 *
 * Mutation proof: remove `dialog !== 'rename' ||` in `TemplateCardPage.tsx` → red
 * (`expected [ …(2) ] to deeply equal [ 'PUT /api/v1/templates/7' ]`).
 */

const Card = {
  code: 'TPL-EMIS',
  createdAt: '2026-01-01T00:00:00Z',
  dependents: { documents: 5, projects: 2, publishedVersions: 1, versions: 3 },
  id: 7,
  isActive: true,
  nameL10n: { values: { en: 'Stationary sources' } },
};

const Me = {
  denies: [],
  grants: {},
  isSimulation: false,
  language: 'en',
  mustChangePassword: false,
  permissions: ['Template.Edit'],
  simulatedForUserId: null,
  userId: 1,
  userName: 'tester',
};

function read(url: string): unknown {
  if (url.includes('/api/v1/me')) return Me;
  if (url.includes('/languages')) return [{ code: 'en', nameNative: 'English', isDefault: true }];
  if (url.endsWith('/versions')) return { items: [], nextCursor: null };
  if (/\/api\/v1\/templates\/\d+$/.test(url)) return Card;

  return [];
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('B145b: Rename шаблону, що закрився (ще в DOM), не перейменовує вдруге', () => {
  it('один PUT; клік по «Save» закритого діалогу нічого не шле', async () => {
    const server = holdWrites({ read, write: () => ({ body: Card }) });
    renderKeepMounted(
      <Routes>
        <Route path="/admin/templates/:id" element={<TemplateCardPage />} />
      </Routes>,
      '/admin/templates/7?dialog=rename',
    );

    const save = await screen.findByRole('button', { name: '⟦common.save⟧' });
    await waitFor(() => {
      expect(save).toHaveProperty('disabled', false);
    });
    fireEvent.click(save);
    await waitFor(() => {
      expect(server.sent).toEqual(['PUT /api/v1/templates/7']);
    });

    server.release();
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
      expect(save).toHaveProperty('disabled', false);
    });

    // A click on the button of a closed dialog: it is still in the DOM and not disabled.
    expect(save.isConnected).toBe(true);
    fireEvent.click(save);
    await settle();
    expect(server.sent).toEqual(['PUT /api/v1/templates/7']);
    expect(server.bodies).toEqual([{ nameL10n: { en: 'Stationary sources' } }]);
  });
});
