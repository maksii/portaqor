// The little that the build needs to know of Markdown as GitHub reads it: fenced blocks, code spans, headings and their anchors, and links.

/** Lines of a file, each marked whether it belongs to a fenced block, the fence lines included. */
export function lines(text) {
  let fence = null;
  return text.replaceAll('\r\n', '\n').split('\n').map(line => {
    const mark = /^\s*(`{3,}|~{3,})/.exec(line)?.[1];
    if (fence) {
      if (mark && mark[0] === fence[0] && mark.length >= fence.length && line.trim() === mark) fence = null;
      return { line, code: true };
    }
    if (mark) fence = mark;
    return { line, code: Boolean(mark) };
  });
}

/** The anchor that GitHub makes of a heading, before it numbers repeated ones. */
export const slug = heading => heading
  .replace(/!?\[([^\]]*)\]\([^)]*\)/g, '$1')
  .trim()
  .toLowerCase()
  .replace(/[^\p{L}\p{N} _-]/gu, '')
  .replaceAll(' ', '-');

/** The headings of a file with their anchors, in order. */
export function headings(text) {
  const seen = new Set();
  return lines(text).flatMap(({ line, code }, index) => {
    const match = !code && /^(#{1,6}) +(.+?) *$/.exec(line);
    if (!match) return [];
    const plain = slug(match[2]);
    let anchor = plain;
    for (let number = 1; seen.has(anchor); number++) anchor = `${plain}-${number}`;
    seen.add(anchor);
    return [{ index, level: match[1].length, text: match[2], anchor }];
  });
}

/** Calls change(target, isImage) for every link outside code, and puts what it returns in place of the target. */
export function links(text, change) {
  const code = [];
  const keep = found => `\u0000${code.push(found) - 1}\u0000`;
  const open = lines(text);
  const blocks = [];
  let plain = [];
  const flush = () => {
    if (!plain.length) return;
    // A code span may hold brackets, and may also be the text of a link.
    const masked = plain.join('\n').replace(/(`+)(?:(?!\n\n)[^])*?[^`]\1(?!`)/g, keep);
    blocks.push(masked.replace(/(!?)(\[(?:[^[\]]|\[[^\]]*\])*\])\(([^()\s]+)\)/g,
      (_, image, label, target) => `${image}${label}(${change(target, image === '!')})`));
    plain = [];
  };
  for (const { line, code: isCode } of open) {
    if (isCode) { flush(); blocks.push(line); } else plain.push(line);
  }
  flush();
  // A label that held code spans was masked before the link was matched, so put them back last.
  return blocks.join('\n').replace(/\u0000(\d+)\u0000/g, (_, number) => code[number]);
}
