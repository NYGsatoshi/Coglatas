export type DescriptionInline =
  | { readonly kind: 'text' | 'emphasis' | 'strong'; readonly text: string }
  | { readonly kind: 'link'; readonly text: string; readonly href: string };

export interface DescriptionBlock {
  readonly kind: 'paragraph' | 'list';
  readonly lines: readonly (readonly DescriptionInline[])[];
}

export const maximumAqDescriptionLength = 4_000;

/** Renders a bounded Markdown subset into text and explicitly supported elements. */
export function parseAqDescription(source: string): readonly DescriptionBlock[] {
  if (source.length > maximumAqDescriptionLength) return [];
  const blocks: DescriptionBlock[] = [];
  let kind: DescriptionBlock['kind'] | undefined;
  let lines: (readonly DescriptionInline[])[] = [];
  let fence: string | undefined;

  const flush = () => {
    if (kind) blocks.push({ kind, lines });
    kind = undefined;
    lines = [];
  };

  for (const line of source.split(/\r\n|\n|\r/u)) {
    const marker = /^\s*(`{3,}|~{3,})/u.exec(line)?.[1];
    if (fence || marker) {
      if (!fence) fence = marker;
      else if (marker && marker[0] === fence[0] && marker.length >= fence.length) fence = undefined;
      if (kind !== 'paragraph') flush();
      kind = 'paragraph';
      lines.push([{ kind: 'text', text: line }]);
      continue;
    }
    if (!line.trim()) {
      flush();
      continue;
    }

    const item = /^[-*+] (.+)$/u.exec(line);
    const nextKind = item ? 'list' : 'paragraph';
    if (kind !== nextKind) flush();
    kind = nextKind;
    lines.push(parseInline(item?.[1] ?? line));
  }

  flush();
  return blocks;
}

function parseInline(line: string): readonly DescriptionInline[] {
  const tokens: DescriptionInline[] = [];
  // Unsupported embedded markup stays inert, including links inside it.
  if (line.includes('<') || line.includes('![') || line.includes('`') || line.includes('\\')) {
    return [{ kind: 'text', text: line }];
  }

  const pattern = /\*\*([^*]+)\*\*|\*([^*]+)\*|\[([^\[\]]+)\]\(([^()\s]+)\)/gu;
  let offset = 0;
  for (const match of line.matchAll(pattern)) {
    const index = match.index;
    if (index > offset) tokens.push({ kind: 'text', text: line.slice(offset, index) });
    const [literal, strong, emphasis, label, destination] = match;
    if (strong) tokens.push({ kind: 'strong', text: strong });
    else if (emphasis) tokens.push({ kind: 'emphasis', text: emphasis });
    else {
      const href = allowedLink(destination);
      tokens.push(href ? { kind: 'link', text: label, href } : { kind: 'text', text: literal });
    }
    offset = index + literal.length;
  }
  if (offset < line.length) tokens.push({ kind: 'text', text: line.slice(offset) });
  return tokens;
}

function allowedLink(destination: string): string | undefined {
  if (!/^https:\/\/[^/]/u.test(destination) || /[\u0000-\u001f\u007f]/u.test(destination)) return undefined;
  try {
    const url = new URL(destination);
    return url.protocol === 'https:' && url.hostname && !url.username && !url.password ? url.href : undefined;
  } catch {
    return undefined;
  }
}
