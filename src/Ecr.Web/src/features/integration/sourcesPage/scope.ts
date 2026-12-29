/** What a list on the right side is about: everything, one connection or one item. */
export interface ReadScope {
  readonly connection: { readonly id: number; readonly code: string } | null;
  readonly entityId: number | null;
}

export const Everything: ReadScope = { connection: null, entityId: null };
