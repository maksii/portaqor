/** One event of a stream, with its data still as text. */
export interface StreamEvent {
  id: string | undefined;
  event: string;
  data: string;
}

/** Splits a stream of text into events, as the HTML standard defines them. Comments and unknown fields are skipped. */
export class EventParser {
  #rest = '';
  #endedWithCR = false;
  #id: string | undefined;
  #event = '';
  #data: string[] = [];

  /** Takes the next piece, cut anywhere, and returns the events it completes. */
  push(text: string): StreamEvent[] {
    const events: StreamEvent[] = [];
    if (!text) return events;
    // A bare CR ends a line immediately. Swallow the LF if the next piece completes a CRLF.
    const buffered = this.#rest + (this.#endedWithCR && text.startsWith('\n') ? text.slice(1) : text);
    this.#endedWithCR = text.endsWith('\r');
    const lines = buffered.split(/\r\n|\n|\r/);
    this.#rest = lines.pop() ?? '';
    for (const line of lines) {
      if (line !== '') {
        this.#field(line);
      } else if (this.#data.length > 0) {
        events.push({ id: this.#id, event: this.#event, data: this.#data.join('\n') });
        this.#clear();
      } else {
        this.#clear();
      }
    }
    return events;
  }

  #field(line: string): void {
    const colon = line.indexOf(':');
    const name = colon < 0 ? line : line.slice(0, colon);
    const value = colon < 0 ? '' : line.slice(colon + 1).replace(/^ /, '');
    if (name === 'id') {
      this.#id = value;
    } else if (name === 'event') {
      this.#event = value;
    } else if (name === 'data') {
      this.#data.push(value);
    }
  }

  #clear(): void {
    this.#id = undefined;
    this.#event = '';
    this.#data = [];
  }
}
