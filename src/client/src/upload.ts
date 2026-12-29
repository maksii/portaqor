import { report } from './errors.ts';

/** Bytes of the file that have left, and its size. */
export type UploadProgress = (sent: number, total: number) => void;

/**
 * Sends a file and tells how much of it has left. `fetch` cannot tell, so this uses the older API of the browser with the same rules:
 * no cookies and no redirects.
 */
export function sendFile(url: string, init: RequestInit, file: Blob, progress: UploadProgress): Promise<Response> {
  const tell = (part: number) => {
    // An error in this function of the page must not stop the upload.
    try { progress(Math.round(part * file.size), file.size); }
    catch (error) { report(error); }
  };
  // The older API always sends cookies to the page's own origin, and Node does not have it. Then only the end is known.
  if (typeof XMLHttpRequest !== 'function' || new URL(url).origin === location.origin) {
    return fetch(url, init).then(response => {
      tell(1);
      return response;
    });
  }
  return new Promise((resolve, reject) => {
    const signal = init.signal!;
    const request = new XMLHttpRequest();
    const abort = () => request.abort();
    request.open(init.method!, url);
    request.responseType = 'blob';
    new Headers(init.headers).forEach((value, name) => request.setRequestHeader(name, value));
    request.upload.onprogress = ({ loaded, total }) => tell(total ? loaded / total : 0);
    request.upload.onload = () => tell(1);
    request.onloadend = () => {
      signal.removeEventListener('abort', abort);
      const { status, response, responseURL } = request;
      // Status 0 is a lost connection or an abort. The server never redirects, so another address is not its answer.
      if (!status || responseURL !== url) return reject(new TypeError('Upload failed.'));
      const headers = new Headers();
      for (const line of request.getAllResponseHeaders().trim().split('\r\n')) {
        const colon = line.indexOf(':');
        if (colon > 0) headers.append(line.slice(0, colon), line.slice(colon + 1).trim());
      }
      // A 204 must not have a body, not even an empty one.
      resolve(new Response((response as Blob).size ? response : null, { status, headers }));
    };
    signal.addEventListener('abort', abort);
    request.send(init.body as FormData);
  });
}
