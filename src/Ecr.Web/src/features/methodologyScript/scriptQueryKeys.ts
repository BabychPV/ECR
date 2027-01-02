/**
 * Cache keys of the script editor.
 *
 * ⚠ Here rather than in `api/queryKeys.ts`: that file lies in the shared entry chunk, and every new key would inflate
 * the budget of EVERY route (`D-132`); the editor keys are needed only by its page. The `methodologies` prefix is
 * the same as in `queryKeys.methodologies`: resetting the domain touches them too.
 */
export const scriptKeys = {
  /** `GET /api/v1/methodologies/{methodologyId}/versions/{versionId}/script`: version script text and structure. */
  script: (versionId: number) => ['methodologies', 'script', versionId] as const,

  /** `GET /api/v1/expressions/metadata?dialect=Methodology` for the script editor (functions, header fields). */
  metadata: (versionId: number) => ['methodologies', 'scriptMetadata', versionId] as const,

  /** `GET /api/v1/methodologies/script/tables?codes=`: table columns for completion (key is codes joined by commas). */
  tables: (codes: string) => ['methodologies', 'scriptTables', codes] as const,

  /** `GET /api/v1/catalogue`: what the system has, all pages (F400). */
  catalogue: () => ['methodologies', 'scriptCatalogue'] as const,

  /** `POST /api/v1/catalogue/describe`: fields of things (key is addresses joined by spaces). */
  catalogueThings: (addresses: string) => ['methodologies', 'scriptCatalogue', 'things', addresses] as const,

  /** `GET /api/v1/methodologies/{methodologyId}/versions/{versionId}/substances`. */
  substances: (versionId: number) => ['methodologies', 'substances', versionId] as const,

  /** Documents for script preview (`GET /api/v1/documents?templateCode&q`). */
  documents: (templateCode: string | null, q: string) =>
    ['methodologies', 'scriptDocuments', templateCode, q] as const,

  /** Document summary in a period (label of a script test's source). */
  document: (documentId: number, periodKey: number) =>
    ['methodologies', 'scriptDocument', documentId, periodKey] as const,

  /** Document table instances in a period for script preview. */
  documentTables: (documentId: number, periodKey: number) =>
    ['methodologies', 'scriptDocumentTables', documentId, periodKey] as const,

  /** Result of validating script text without saving (`POST …/script/validate`). */
  validation: (versionId: number, text: string) =>
    ['methodologies', 'scriptValidation', versionId, text] as const,

  /** Version coverage "outputs → columns" (the "Inputs and outputs" tab of the script editor). */
  coverage: (methodologyId: number, versionId: number) =>
    ['methodologies', 'coverage', methodologyId, versionId] as const,
};
