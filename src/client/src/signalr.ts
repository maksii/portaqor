import type { StreamTransport } from './types.ts';

/** Only the APIs of @microsoft/signalr the adapter needs. Supply the module or the classic signalR global. */
export interface SignalRClient {
  HubConnectionBuilder: new () => Builder;
  HttpTransportType: { WebSockets: number };
  LogLevel: { None: number };
}

interface Builder {
  withUrl(url: string, options: { transport: number; skipNegotiation: boolean; withCredentials: boolean }): Builder;
  configureLogging(level: number): Builder;
  build(): {
    start(): Promise<void>;
    stop(): Promise<void>;
    stream<T>(method: string, input: unknown): {
      subscribe(observer: { next(value: T): void; error(): void; complete(): void }): void;
    };
  };
}

interface Chunk {
  status: number;
  data: string;
  retryAfter?: string | null;
}

/**
 * Select SignalR over a direct WebSocket to the Portaqor host.
 * Only the Follow invocation carries the portal identity or visitor key.
 */
export function signalR(client: SignalRClient): StreamTransport {
  const transport = client?.HttpTransportType?.WebSockets;
  if (typeof client?.HubConnectionBuilder !== 'function' ||
      !transport || typeof client.LogLevel?.None !== 'number') throw new TypeError('Invalid SignalR options.');
  return (base, headers, body, signal) => new Promise<Response>((resolve, reject) => {
    signal.throwIfAborted();
    const split = base.lastIndexOf('/');
    const hub = new client.HubConnectionBuilder()
      .withUrl(base.slice(0, split) + '/signalr', { transport, skipNegotiation: true, withCredentials: false })
      .configureLogging(client.LogLevel.None)
      .build();

    // Resolve only at the first item. A refusal before the stream opens follows the ordinary token renewal and error path.
    let closed = false;
    let output: ReadableStreamDefaultController<Uint8Array> | undefined;
    const encoder = new TextEncoder();
    function close(): void {
      if (closed) return;
      closed = true;
      signal.removeEventListener('abort', close);
      // Stop the entire connection. A new attempt gets a fresh identity check and the last delivered position.
      void hub.stop().catch(() => undefined);
      if (!output) reject(new Error('SignalR closed before the first response.'));
    }
    function failed(): void {
      if (closed) return;
      close();
      output?.error();
    }
    function next(item: Chunk): void {
      if (closed) return;
      if (typeof item?.data !== 'string') return failed();
      const { status, data, retryAfter } = item;
      if (status !== 200) {
        if (output || !Number.isInteger(status) || status < 400 || status > 599) return failed();
        const problem = new Headers({ 'Content-Type': 'application/problem+json' });
        if (retryAfter) problem.set('Retry-After', retryAfter);
        resolve(new Response(data, { status, headers: problem }));
        close();
        return;
      }
      if (!output) {
        const stream = new ReadableStream<Uint8Array>({
          start(controller) { output = controller; },
          cancel: close,
        }, new ByteLengthQueuingStrategy({ highWaterMark: 1024 * 1024 }));
        resolve(new Response(stream, { headers: { 'Content-Type': 'text/event-stream' } }));
      }
      // The SDK pushes items without waiting for the page. Bound the queue and resume from the last event on overflow.
      if (output!.desiredSize! <= 0) return failed();
      output!.enqueue(encoder.encode(data));
    }

    signal.addEventListener('abort', close, { once: true });
    void hub.start().then(() => {
      if (closed) return;
      hub.stream<Chunk>('Follow', {
        site: base.slice(split + 1),
        client: headers.get('Portaqor-Client'),
        authorization: headers.get('Authorization'),
        jobKey: headers.get('Portaqor-Job-Key'),
        information: headers.get('Portaqor-Info'),
        body,
      }).subscribe({
        next,
        error: failed,
        complete() {
          if (closed) return;
          output?.close();
          close();
        },
      });
    }).catch(failed);
  });
}
