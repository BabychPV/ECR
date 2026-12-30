import { useSyncExternalStore } from 'react';

/**
 * ✎ doc-head-a2 (mockup A″, human 16.12): signals between the document header and owners in other chunks — without new requests.
 *
 * - «Document header» (`DocumentHeaderPanel`, its own chunk) publishes how many required header fields are EMPTY by the saved
 *   values, and the «show them» action. The rule is the same as on the server (`RequiredHeaderCheck`: a field `IsRequired`, the value
 *   empty or whitespace only) — the server rejects submission with `ECR-HDR-0422`; the header only warns in advance.
 * - The header asks to open «Compare versions» (`DocumentLogActions`, the lazy host of the «More» menu) — comparison with the submitted one.
 */
export interface RequiredHeaderSignal {
  readonly missing: number;
  readonly reveal: () => void;
}

let required: RequiredHeaderSignal | null = null;
let requiredOwner: object | null = null;
const requiredListeners = new Set<() => void>();

/**
 * `null` — no panel (chunk still loading, document without a header, unmounted). `owner` is the panel that says it: `null` takes back
 * only its own word, not that of the panel that has taken its place (F387).
 */
export function publishRequiredHeader(next: RequiredHeaderSignal | null, owner: object): void {
  if (next === null && requiredOwner !== owner) return;
  requiredOwner = next === null ? null : owner;
  if (required === next) return;
  if (required !== null && next !== null && required.missing === next.missing && required.reveal === next.reveal) return;
  required = next;
  for (const listener of requiredListeners) listener();
}

function subscribeRequired(listener: () => void): () => void {
  requiredListeners.add(listener);
  return () => {
    requiredListeners.delete(listener);
  };
}

export function useRequiredHeader(): RequiredHeaderSignal | null {
  return useSyncExternalStore(
    subscribeRequired,
    () => required,
    () => null,
  );
}

// --- «Compare with submitted» → the «Compare versions» dialog ------------------------------------------------------------

const compareListeners = new Set<() => void>();
let comparePending = false;

/** Open «Compare versions»; no host yet (lazy chunk) — it will open once it mounts. */
export function requestCompareVersions(): void {
  if (compareListeners.size === 0) {
    comparePending = true;
    return;
  }
  for (const listener of compareListeners) listener();
}

/** The log dialog host subscribes; returns an unsubscribe. A request that arrived before mounting is executed immediately. */
export function onCompareVersionsRequest(listener: () => void): () => void {
  compareListeners.add(listener);
  if (comparePending) {
    comparePending = false;
    listener();
  }
  return () => {
    compareListeners.delete(listener);
  };
}
