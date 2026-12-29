import net from 'node:net';

/** The offsets of samples/environment and of tests/browser/compose.yml. */
const PORTS = [0, 1, 2, 3, 5, 10, 11, 21, 30, 40, 41, 88];
const isFree = (port) => new Promise((resolve) => {
  const server = net.createServer().once('error', () => resolve(false)).listen(port, '127.0.0.1', () => server.close(() => resolve(true)));
});

// Browsers use 3000 and 3001, and the two sample hosts use 9001 and 9002. They share the portals' network namespace.
const reserved = new Set([30, 90]);

export async function prefix(env, available = isFree) {
  if (env.SAMPLE_PORTS) {
    if (reserved.has(Number(env.SAMPLE_PORTS))) throw new Error(`SAMPLE_PORTS=${env.SAMPLE_PORTS} overlaps ports inside the browser network.`);
    return env.SAMPLE_PORTS;
  }
  for (let candidate = Number(env.PORTAQOR_TESTS_FIRST_PORTS ?? 86); candidate < 100; candidate++) {
    if (reserved.has(candidate)) continue;
    if ((await Promise.all(PORTS.map((offset) => available(candidate * 100 + offset)))).every(Boolean)) return String(candidate);
  }
  throw new Error('No free ports up to 9999.');
}

// Credentials and health probes stay on this runner's proxy even if the simulator description changes.
export function proxyFor(ports, configured) {
  const range = Number(ports);
  const proxy = `http://127.0.0.1:${range * 100}`;
  if (!Number.isInteger(range) || String(range) !== ports || range < 1 || range * 100 > 65535 || proxy !== configured)
    throw new Error('The sample backend must match the Compose proxy.');
  return proxy;
}
