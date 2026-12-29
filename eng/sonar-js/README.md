# Check JavaScript and TypeScript before a push

From the repository root, install the client's locked dependencies with `npm ci --prefix src/client` for type information.
Run `node eng/sonar-js.mjs "$(git merge-base HEAD origin/main)"`. Supply a second commit to replay a different revision.
The check reads source blobs from Git on both sides. TypeScript configuration and dependencies come from the current checkout.

The launcher uses Node with its bundled npm, Git, curl and the system tar. Linux also needs unzip. The push check passes the absolute Git path
through `PORTAQOR_GIT` for installations outside the standard location. The first run downloads the public [SonarJS plugin](https://repo.maven.apache.org/maven2/org/sonarsource/javascript/sonar-javascript-plugin/).
The launcher checks the SHA-256 of a private copy before extraction on every run. Only a verified download can fill the cache. It installs the locked gRPC tools in a disposable directory with npm scripts disabled,
then starts the plugin's own Node bridge on loopback. Nothing is submitted to SonarQube. The bridge and its protocol come from the same
plugin version. When the version in the server job changes, update the version and checksum together and replay a known failing change.

The pinned plugin publishes Sonar way and Sonar agentic AI. It has no separate Sonar way extended profile.
The launcher combines the published defaults for each language and respects source and test rule scopes.
Configuration discovery uses tracked `tsconfig.json` files and skips ignored build products and nested worktrees.
The check compares findings by file, rule, message and every line in the reported range.
This catches changes inside a call even if the first line stays the same. A new finding blocks the push, except for S9382
(`await` inside a loop), which the local profiles also report for deliberately ordered work. The check lists those locations for review.
Server-specific rules, custom settings and issue history can still produce different results. As on the server, minified CDN copies
can be skipped by the analyzer.

Run `node --test 'eng/sonar-js/*.test.mjs'` to check profile selection and issue comparison.
