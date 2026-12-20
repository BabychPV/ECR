/** Cache keys of the "Lists" screen (PM-08d, PM-08e). Their own, so as not to touch the shared `queryKeys.ts`. */
export const listsKeys = {
  all: ['permits', 'lists'] as const,
  /** The list of all lists (`GET /permit-lists`). */
  index: ['permits', 'lists', 'index'] as const,
  /** A list with values by key (`GET /permit-lists/{key}`). */
  detail: (key: string) => ['permits', 'lists', 'detail', key] as const,
};
