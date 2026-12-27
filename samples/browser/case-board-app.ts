import type { Client } from '@portaqor/client';
import './case-board.js';

type Board = HTMLElement & { connect(client: Client): void };

/**
 * Mount in the browser. The app supplies its shared client, created with jobStorage: () => sessionStorage
 * to resume checks on reload. Call the returned function on unmount or a change of records.
 */
export function mountBoard(parent: HTMLElement, client: Client, records: { caseId: string; orderId: string }) {
  const board = document.createElement('portaqor-case-board') as Board;
  board.dataset['caseId'] = records.caseId;
  board.dataset['orderId'] = records.orderId;
  parent.append(board);
  board.connect(client);
  return () => board.remove();
}
