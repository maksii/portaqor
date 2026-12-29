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
  #data: string | undefined;

  /** Takes the next piece, cut anywhere, and returns the events it completes. */
  push(text: string): StreamEvent[] {
    const events: StreamEvent[] = [];
    if (!text) return events;
    // A bare CR ends a line immediately. Swallow the LF if the next piece completes a CRLF.
    if (this.#endedWithCR && text.startsWith('\n')) text = text.slice(1);
    this.#endedWithCR = text.endsWith('\r');
    // Split only the new text. A long line may arrive in hundreds of pieces.
    const lines = text.split(/\r\n|\n|\r/);
    if (this.#rest) lines[0] = this.#rest + lines[0];
    this.#rest = lines.pop() ?? '';
    for (const line of lines) {
      if (line !== '') {
        this.#field(line);
      } else {
        if (this.#data !== undefined) {
          events.push({ id: this.#id, event: this.#event, data: this.#data });
        }
        this.#id = undefined;
        this.#event = '';
        this.#data = undefined;
      }
    }
    return events;
  }

  #field(line: string): void {
    const colon = line.indexOf(':');
    const name = colon < 0 ? line : line.slice(0, colon);
    const offset = line[colon + 1] === ' ' ? 2 : 1;
    const value = colon < 0 ? '' : line.slice(colon + offset);
    if (name === 'id') {
      this.#id = value;
    } else if (name === 'event') {
      this.#event = value;
    } else if (name === 'data') {
      this.#data = this.#data === undefined ? value : this.#data + '\n' + value;
    }
  }
}
