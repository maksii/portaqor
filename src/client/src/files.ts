import { PortaqorError } from './errors.ts';
import { isFile, readRecord } from './transport.ts';

/**
 * Saves a downloaded file through the browser, like a click on a download link.
 *
 * Never open the content of a file in the page or in a frame: it would run with the rights of the portal.
 */
export function saveFile(file: File): void {
  const link = document.createElement('a');
  link.href = URL.createObjectURL(file);
  link.download = file.name;
  document.body.append(link);
  link.click();
  link.remove();
  // The browser reads the address after the click, so it cannot be released at once.
  setTimeout(() => URL.revokeObjectURL(link.href), 60_000);
}

/** The file of an answer. Its type is always neutral, so that a browser never shows it as a page. */
export async function readFile(response: Response): Promise<File> {
  if (!isFile(response)) {
    // Fails with `already_done` when an earlier attempt has done the work: a file is not kept for a repeated call.
    await readRecord(response);
    throw new PortaqorError('failed', 'The operation returned no file.', { status: response.status });
  }
  const content = await response.blob();
  const name = fileName(response.headers.get('Content-Disposition') ?? '');
  return new File([content], name, { type: 'application/octet-stream' });
}

export function fileName(disposition: string): string {
  const encoded = /filename\*\s*=\s*utf-8''([^;\s]+)/i.exec(disposition)?.[1];
  const quoted = /filename\s*=\s*"((?:\\.|[^"\\])*)"/i.exec(disposition)?.[1]?.replace(/\\(.)/g, '$1');
  const plain = /filename\s*=\s*([^";\s]+)/i.exec(disposition)?.[1];
  let name = quoted ?? plain ?? '';
  if (encoded !== undefined) {
    try {
      name = decodeURIComponent(encoded);
    } catch {
      // Not valid UTF-8: the plain name is the better one.
    }
  }
  // No folders, no control characters, and nothing that turns the reading direction and hides the real ending.
  const safe = name.replace(/[\p{Cc}\p{Cf}/\\:*?"<>|]/gu, '_').replace(/^[.\s]+/, '');
  return safe.slice(0, 200) || 'download';
}
