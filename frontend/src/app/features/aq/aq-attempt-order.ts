export type SurveyShuffleGroupKind = 'questions' | 'choices';

export interface SurveyShuffleSlot {
  readonly key: string;
  readonly isFixed?: boolean;
}

export const currentSurveyOrderAlgorithmVersion = 1;
const encoder = new TextEncoder();
const decoder = new TextDecoder('utf-8', { ignoreBOM: true });

/** Orders movable slots within one published group. Fixed slots keep their canonical indices. */
export async function orderSurveyShuffleGroup<T extends SurveyShuffleSlot>(
  algorithmVersion: number,
  seed: string,
  kind: SurveyShuffleGroupKind,
  groupKey: string,
  canonicalSlots: readonly T[],
): Promise<readonly T[]> {
  if (algorithmVersion !== currentSurveyOrderAlgorithmVersion) {
    throw new Error('Unsupported survey order algorithm version.');
  }
  if (kind !== 'questions' && kind !== 'choices') {
    throw new Error('Unsupported survey shuffle group kind.');
  }
  validatePart(seed);
  validatePart(groupKey);

  const keys = new Set<string>();
  for (const slot of canonicalSlots) {
    validatePart(slot.key);
    if (keys.has(slot.key)) {
      throw new Error('Shuffle slots must have distinct keys.');
    }
    keys.add(slot.key);
  }

  const prefix = [String(algorithmVersion), seed, kind, groupKey];
  const movable = await Promise.all(canonicalSlots.filter(slot => !slot.isFixed).map(async slot => {
    const subtle = globalThis.crypto?.subtle;
    if (!subtle) throw new Error('Survey shuffling requires Web Crypto in a secure context.');
    const hash = await subtle.digest('SHA-256', encodeFramed([...prefix, slot.key]));
    const digest = Array.from(new Uint8Array(hash), byte => byte.toString(16).padStart(2, '0')).join('');
    return { slot, digest };
  }));
  movable.sort((left, right) => ordinal(left.digest, right.digest) || ordinal(left.slot.key, right.slot.key));

  let next = 0;
  return canonicalSlots.map(slot => slot.isFixed ? slot : movable[next++].slot);
}

function encodeFramed(parts: readonly string[]): Uint8Array<ArrayBuffer> {
  const encoded = parts.map(part => encoder.encode(part));
  const input = new ArrayBuffer(encoded.reduce((size, part) => size + 8 + part.byteLength, 0));
  const bytes = new Uint8Array(input);
  const lengths = new DataView(input);
  let offset = 0;
  for (const part of encoded) {
    lengths.setBigUint64(offset, BigInt(part.byteLength), false);
    offset += 8;
    bytes.set(part, offset);
    offset += part.byteLength;
  }
  return bytes;
}

function validatePart(part: string): void {
  if (!part || decoder.decode(encoder.encode(part)) !== part) {
    throw new Error('Shuffle inputs require nonempty Unicode text.');
  }
}

function ordinal(left: string, right: string): number {
  if (left === right) return 0;
  return left < right ? -1 : 1;
}
