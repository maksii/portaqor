import { expect, test } from './playwright.mjs';
import { prefix } from './ports.mjs';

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
