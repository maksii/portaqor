import { expect, test } from './playwright.mjs';
import { prefix, proxyFor } from './ports.mjs';

test('the browser runner skips ports already in use inside the shared Compose network', async () => {
  const free = async () => true;
  for (const reserved of [90, 30]) {
    await expect(prefix({ PORTAQOR_TESTS_FIRST_PORTS: reserved }, free)).resolves.toBe(String(reserved + 1));
    await expect(prefix({ SAMPLE_PORTS: String(reserved) }, free)).rejects.toThrow(/SAMPLE_PORTS/);
  }
  // A busy port on the host and an internal collision can occur in consecutive ranges.
  await expect(prefix({ PORTAQOR_TESTS_FIRST_PORTS: 89 }, async port => port !== 8940)).resolves.toBe('91');
  await expect(prefix({ SAMPLE_PORTS: '93' }, free)).resolves.toBe('93');
});

test('test credentials can only go to the proxy for this Compose run', () => {
  const local = 'http://127.0.0.1:9300';
  expect(proxyFor('93', local)).toBe(local);
  for (const address of ['https://example.test', local + '@example.test', local + '/other', 'http://127.0.0.1:9400']) {
    expect(() => proxyFor('93', address)).toThrow(/proxy/);
  }
  expect(() => proxyFor('0.81', 'http://127.0.0.1:81')).toThrow(/proxy/);
  expect(() => proxyFor('93@elsewhere:', 'http://127.0.0.1:93@elsewhere:00')).toThrow(/proxy/);
});
