# Check JavaScript and TypeScript before a push

From the repository root, install the client's locked dependencies with `npm ci --prefix src/client` for type information.
Run `node eng/sonar-js.mjs "$(git merge-base HEAD origin/main)"`. Supply a second commit to replay a different revision.
The check reads source blobs from Git on both sides. TypeScript configuration and dependencies come from the current checkout.

The first run downloads the public [SonarJS plugin](https://repo.maven.apache.org/maven2/org/sonarsource/javascript/sonar-javascript-plugin/).
The launcher checks the cached jar's SHA-256 on every run. It installs the locked gRPC tools in a disposable directory with npm scripts disabled,
then starts the plugin's own Node bridge on loopback. Nothing is submitted to SonarQube. The bridge and its protocol come from the same
plugin version. When the version in the server job changes, update the version and checksum together and replay a known failing change.

The check combines the published Sonar way and Sonar agentic AI defaults. It compares findings by file, rule, message and reported source line.
This catches changes to function complexity even if the declaration hasn't moved. A new finding blocks the push, except for S9382
(`await` inside a loop), which the local profiles also report for deliberately ordered work. The check lists those locations for review.
Server-specific rules, custom settings and issue history can still produce different results. As on the server, minified CDN copies
can be skipped by the analyzer.

Run `node --test eng/sonar-js/changes.test.mjs` to check profile selection and issue comparison.
