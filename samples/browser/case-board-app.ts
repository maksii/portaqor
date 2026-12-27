import type { Client } from '@portaqor/client';
import './case-board.js';

type Alerts = typeof import('@portaqor/client/browser');
type Board = HTMLElement & { connect(client: Client, alerts?: Alerts): void };

/**
 * Mount in the browser. The app supplies its shared client, created with jobStorage: () => sessionStorage
 * to resume checks on reload. Call the returned function on unmount or a change of records.
 */
export function mountBoard(parent: HTMLElement, client: Client, records: { caseId: string; orderId: string }, alerts?: Alerts) {
  const board = document.createElement('portaqor-case-board') as Board;
  board.dataset['caseId'] = records.caseId;
  board.dataset['orderId'] = records.orderId;
  parent.append(board);
  board.connect(client, alerts);
  return () => board.remove();
}
