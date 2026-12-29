/** Run inside the test page. Fix only the retry sampler, leaving portal nonces and state alone. */
export function shortReconnectDelays(): void {
  const random = crypto.getRandomValues.bind(crypto);
  crypto.getRandomValues = words => {
    if (words instanceof Uint32Array && words.length === 64) {
      words.fill(50);
      return words;
    }
    return random(words);
  };
}

/** Leave the test page and shut down both local servers. */
export async function leavePage(navigate: () => Promise<unknown>, portal: { stop(): Promise<void> }): Promise<void> {
  try {
    await navigate();
  } finally {
    await portal.stop();
  }
}
