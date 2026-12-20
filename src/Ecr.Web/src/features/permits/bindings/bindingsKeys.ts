import type { PermitPreviewParams } from '../api/bindingsTypes';

/** Cache keys of binding requests (PM-11). A view belongs to a version binding, so one prefix resets them. */
export const bindingsKey = (templateVersionId: number) => ['permit-bindings', templateVersionId] as const;

export const bindingPreviewKey = (templateVersionId: number, code: string, params: PermitPreviewParams) =>
  ['permit-bindings', templateVersionId, 'preview', code, params] as const;
